# Architecture

## Goals

- Sign in with a PSN account and play the account's consoles, or pair a PS5 on the local
  network, then stream and play.
- Play from another network without opening router ports: PSN introduces the client and the
  console, and both punch through their NATs ([internet connection](#internet-connection)).
- Low latency, correct rendering, configurable quality (resolution, fps, codec, HDR, bitrate).
- Windows and Linux as first-class platforms. macOS should not be blocked by design choices.

## Non-goals (for now)

PS4 consoles. Besides the internet connection, playing from another network is also possible
through [console sharing](#console-sharing), where a computer on the console's network relays
the traffic; it still works where hole punching cannot (both sides behind symmetric NATs).

## Technology choices

| Concern | Choice | Reason |
|---|---|---|
| Runtime | .NET 10 (LTS) | Current LTS, good `Span`/SIMD support, AOT possible later. |
| Window, input, audio output | SDL3 (Hexa.NET.SDL3) | One cross-platform layer for windowing, gamepads (DualSense included), audio. Native SDL3 ships with the package for Windows, Linux and macOS. |
| UI | Dear ImGui (Hexa.NET.ImGui) with the SDL3 platform and SDL_Renderer backends, own theme and widgets, Inter and Lucide fonts embedded | The UI is a small launcher (setup, console cards, settings, PIN/passcode prompts). One window and one render loop for both UI and video. See [User interface](#user-interface). |
| Video decoding | FFmpeg through FFmpeg.AutoGen, D3D11VA on Windows / VAAPI on Linux with software fallback | Only realistic option for H.264/HEVC with hardware decoding on both platforms. H.264 is always decoded in software on Windows: FFmpeg's DXVA H.264 decoder drops slices past the 32nd and PS5 key frames have more (docs/protocol/11-video.md#decoder-input). Software decoding of a 1080p PS5 H.264 stream takes about 1 ms per frame. Software-decoded 10-bit pictures are repacked to P010. The build bundles an LGPL FFmpeg 9 (`build/Ffmpeg.targets`); `FfmpegLibrary` falls back to searching the usual install locations and accepts only libavcodec 63. |
| Video presentation | SDL_Renderer textures (NV12, IYUV, P010) | Textures are created with the picture's colorspace (BT.709 limited, or BT.2020 PQ limited for HDR): SDL would otherwise assume BT.601 for YUV and refuse P010. On an SDR output SDL tone maps HDR pictures. Windows: the decoder shares SDL's D3D11 device and each picture is copied GPU-to-GPU into the SDL texture (no system-memory round trip). SDL creates that device single-threaded, so in this mode decoding runs on the render thread. Elsewhere pictures are copied back to system memory and uploaded. The newest picture always wins. |
| Frame interpolation and picture enhancement | Direct3D 11 compute shaders on SDL's device (Vortice.Direct3D11), HLSL compiled at run time with Windows' `d3dcompiler_47.dll` (Vortice.D3DCompiler) | Optional [smooth motion](#smooth-motion), sharpening and saturation ([picture enhancement](#picture-enhancement)) work on the decoded pictures where they already are, on the GPU, without touching SDL's graphics pipeline state. Windows only for now. |
| Audio decoding | Concentus (managed Opus) | No native dependency; the console sends Opus. |
| Crypto | `System.Security.Cryptography` (AES, HMAC-SHA256, SHA-256, secp256k1 ECDH) plus an own GHASH for the 16-byte-IV GMAC | Avoid native crypto dependencies. |
| Protobuf | Google.Protobuf with an own `takion.proto` subset | Stream connection messages are protobuf (proto2). |
| Installers and updates | Velopack, releases published on GitHub | One tool for a per-user Windows installer, a Linux AppImage and delta updates read straight from GitHub releases, so no update server is needed. See [Releases and updates](#releases-and-updates). |

## Projects

```
src/
  Ignite.Protocol     Pure protocol: discovery, registration, session request, ctrl channel,
                      Takion transport, stream crypto, stream connection, senkusha,
                      AV packet reassembly and FEC, controller feedback encoding,
                      SCE RUDP, hole punching (STUN, connectivity checks, punch messages),
                      RemotePlaySession (the whole connection sequence, LAN or internet).
                      Depends on the BCL, Google.Protobuf and the logging abstractions only.
  Ignite.Psn          PSN OAuth sign-in and account id retrieval, the Remote Play session API
                      and push notification channel (HTTP and WebSocket only).
  Ignite.Media        Video decoding (FFmpeg) and audio decoding (Opus). No windowing.
  Ignite.Relay        Console relay: listens on the Remote Play ports and forwards them to
                      a console, so clients on other networks can reach it.
                      Depends on the BCL and Ignite.Protocol (ports, subnet helpers) only.
  Ignite.Core         Settings and quality presets, registered consoles, PSN account,
                      console browser (continuous discovery), console sharing, internet
                      connections, updates, the log file.
  Ignite.App          Executable "Ignite": SDL3 window, ImGui UI, video presentation, audio
                      output, gamepad/keyboard input, stream controller.
tests/
  Ignite.Protocol.Tests, Ignite.Psn.Tests, Ignite.Media.Tests, Ignite.Relay.Tests,
  Ignite.Core.Tests, Ignite.App.Tests
```

Dependency direction: `App -> (Core, Media)`, `Core -> (Protocol, Psn, Relay)`, and
`Relay -> Protocol`.
`Protocol`, `Psn` and `Media` do not reference each other. Interfaces that cross boundaries
(`IStreamSink`, `IVideoReceiverSink`, `IFeedbackTransport`, `ITakionHandler`, `IConsoleRelay`,
`IPunchSignaling`, `IPsnPushChannel`) are defined by the lower layer.

## Threading model

- Takion: one dedicated receive thread per UDP socket with blocking receives. Packets are
  verified, decrypted in place in the receive buffer and reassembled on that thread. The frame
  assembler reuses its unit buffers from frame to frame, so the only allocation per video
  frame is the rebuilt access unit, which the decoder queue then owns without another copy.
- Video: reassembled frames go through a bounded channel (drop oldest) to a decoder thread
  (`Streaming/VideoPipeline`); decoded pictures are handed to the render thread, which always
  presents the newest one. `Streaming/StreamHost` owns the current `StreamController` and does
  the stream's share of each frame on the render thread: decoding when the decoder shares the
  renderer's device, presenting, applying gamepad feedback and sending input.
- Audio: decoded on the receive thread and pushed into an SDL audio stream; when more than
  80 ms are queued the queue is cleared to keep latency bounded.
- Frame pacing: the render loop presents with VSync when enabled, and `FrameLimiter` caps it
  at 1.05 × the display refresh rate (2 × without VSync). The cap matters because some drivers
  ignore VSync for Direct3D and Vulkan: on a PC with an NVIDIA GTX 1660 and a 144 Hz monitor
  even a bare SDL window presented about 5000 frames per second through Direct3D 11 (OpenGL
  was capped at 144), and Ignite burned well over one CPU core. When VSync works, each frame
  already takes a refresh interval and the limiter never waits.
- Input: the gamepad used is the one connected last (or the first one left when it goes
  away). The render loop samples SDL input once per frame and pushes state to the feedback
  sender, which sends at most every 8 ms and at least every 200 ms. While the stream settings
  panel has keyboard or gamepad focus the console gets an idle controller, so nothing stays
  held. The toolbar's PS button holds the PS button for 150 ms (`ButtonPulse`).
- Gamepad feedback from the console (rumble, lightbar, adaptive triggers) is queued and
  applied on the render thread. Ending a stream discards pending feedback and resets the
  triggers on that thread; closing a gamepad also resets any active effects.
- DualSense haptics bypass Opus. A dedicated SDL stream expands 3 kHz stereo PCM to four
  channels (silent channels 1/2, actuators on 3/4) and resamples to 48 kHz. The render thread
  opens/closes the named USB audio device as the selected gamepad and stream change;
  a lock serializes these operations with PCM submission on the network thread. The input
  queue has the same 80 ms bound as game audio. Legacy rumble is suppressed while this
  output is available, because it disables the DualSense's audio haptic mode.

## User interface

The UI targets people who just want to play, so every page has one obvious action and
technical options stay behind "Custom" and the Advanced settings. Text is short, and what only
helps when something goes wrong (addresses, decoder names, packet counts) stays out of the way.

Shared surfaces use a dark navy palette matching the launcher: settings groups, fields,
secondary buttons, menus and their hover/pressed states use progressively lighter blue tones.
Borders and secondary text follow the same cool palette. Primary actions remain white, and
status and destructive-action colors retain their meaning. Stream overlays and the stream
settings panel use translucent navy backgrounds for consistent controls over the video.

- `Ui/Shell` draws the background and switches between pages. After setup, a left sidebar
  contains the Ignite logo, Home, Consoles and Settings. The account at the bottom opens
  Account settings. The sidebar is 272 design units wide with 50-unit navigation rows and
  a subtle rounded gradient for the selection. Below 1100 design units of window width it
  collapses to an 80-unit icon rail with tooltips, leaving room for content at higher DPI scales.
  Its footer shows the installed version (`vX.Y.Z`), or `dev` for a build that was not
  installed, on every launcher page that uses the sidebar. The compact rail keeps this label,
  truncating long versions with the full value in its tooltip.
  - **Setup** (first run) has three steps (`SetupFlow`). The welcome has one main button, "Sign
    in with PlayStation", which opens PlayStation's sign-in page in the browser. The next step
    explains how to finish there and moves on by itself as soon as the account is signed in.
    The last one says which consoles PSN lists for the account ("Found PS5-838 on your
    PlayStation account.") and starts playing. Pairing and the quality are not part of the
    setup: PSN lists the consoles of the account, pairing only makes connections at home faster
    ([one list of consoles](#one-list-of-consoles)) and the default quality suits most networks,
    so both stay on the home screen and in Settings. The setup is shown until `settings.json`
    records `SetupCompleted`; installations that are signed in and have a paired console or a
    refresh token skip it. "Set up later" skips it; Settings > Advanced can run it again.
  - **Home**: a welcome using the stored PSN online name when available, a diffuse blue curve
    and a PS5 illustration, then "Consoles" with "Pair a console". Content follows the sidebar
    with 32-unit side margins (24 beside the collapsed rail), using the available width instead
    of a centered column. The full-window background grades continuously from dark navy at
    the top to near-black at the bottom. The welcome title is 46 units (38 without the art),
    its subtitle 20, and the section title 28; its height adapts to the window height.
    The Consoles navigation item opens the same list without the welcome. Cards use one to
    three columns, with a 300-unit target minimum and a 440-unit maximum per card, keeping a
    single console in a regular left-aligned grid cell. Cards are 240 units tall with 24-unit
    padding, 20-unit gaps, a subtle internal gradient and 52-unit main buttons, matching the
    height of "Pair a console". Each card shows 112-unit PS5 artwork, the name, model and a
    colored status, with extra status details in a tooltip. Hover or keyboard/gamepad focus on
    its action draws a blue border. The PS5 illustration is an embedded transparent PNG,
    prefiltered at load time into half-size SDL textures shared by the welcome and cards.
    `ConsoleArt` picks the closest level at least as large as the physical display size,
    including framebuffer scale, and uses linear filtering; alpha-weighted averaging keeps
    transparent edges clean. This avoids aliasing when shrinking the original PNG; see
    [home artwork](home-artwork.md) for its origin and generation prompt.
    Each console has a single main
    button: *Play* when the console is ready, *Turn on and play* for a paired console in rest
    mode (`WakeAndPlay` sends wake-up packets every 10 s and launches as soon as discovery
    reports the console ready, giving up after 60 s), *Play* through PSN for any other console
    PSN lists, or a disabled button when it cannot be played. Status colors are green for ready,
    amber for rest mode, white over the internet and grey when not found. The card's menu
    shares a paired console with a friend, stops sharing it or forgets it, and offers pairing
    for an unpaired console seen on the network. Quiet notices (an icon in the status color,
    the message and one action or a close button) report start-up problems, why the last
    stream ended, unpaired consoles found on the network that PSN does not list, a PSN sign-in
    that must be renewed or a failed PSN list, updates, and, while a console is shared, the
    addresses to give the friend and how many computers are connected. Without consoles the
    page offers to sign in and to pair one. `HomeScreen.Update` runs on every launcher page, so
    turning a console on goes on while Settings is open.
  - **Pair**: sign in when needed, pick a discovered console, type the PIN. "Can't find your
    console?" searches a typed address and says what happened: still looking, found, already
    paired, or nothing answered within 6 s (with hints about the address, the VPN and sharing).
  - **Settings** shows one section at a time, picked from a list on the left, as rows with the
    label and a short description on the left and the control on the right:
    - Stream: the quality presets as a list (Performance 720p/H.264/10 Mbps, Balanced
      1080p/HEVC/15 Mbps, Quality 1080p/HEVC/30 Mbps, all 60 fps) and Custom, which shows
      resolution (360p to 1080p, since the console rejects higher resolutions), frame rate,
      video format and bitrate; hardware decoding.
    - Display: fullscreen while playing, VSync and, on Windows, an Image adjustments toggle
      with smooth motion, sharpness and color saturation below it.
    - Account (PSN sign-in and sign-out), Consoles (paired consoles, forget, pair), Controls
      (the shortcuts and the keyboard layout drawn as keycaps), Advanced (highest reported
      packet loss, FFmpeg folder, the log, the data folder, running the setup again) and About
      (version, not affiliated with Sony).

    Settings saved by versions that offered 1440p/2160p load as 1080p. Disconnects caused by
    rejected video settings and "in use" errors are explained in plain words
    (`StreamEndMessages`).
- `Ui/StreamOverlay` draws over the video: the connecting screen (the console's name, the step
  under way and Cancel), the stream controls, the stream settings and the console passcode
  prompt.
  - `StreamToolbar` is a dark pill floating at the bottom center of the window, or of the space
    left of the stream settings while they are open. From left to right: mute and a volume
    slider, the PS button (white, with "PS"; hidden while watching), the connection, settings,
    fullscreen and disconnect. The connection shows three bars in the color of
    `StreamStatistics.Quality` (good: latency up to 40 ms and less than 2 % loss over the last
    second; fair: up to 100 ms and less than 10 %; poor otherwise; only the loss while watching)
    and the latency, or the frame rate when the latency is unknown; its tooltip sums up the
    stream and a click opens the Details tab. Disconnect asks whether to put the PS5 in rest
    mode too (the ctrl channel's rest mode message, [ctrl](protocol/06-ctrl.md), sent before
    the session closes); a watched stream stops at once. The toolbar appears when the stream
    starts and whenever the mouse moves, and fades out 3 s after the mouse rests
    (`OverlayVisibility`); it stays while the mouse is on it, a control is held, its menu or the
    stream settings are open. The mouse cursor hides with it. Its window never takes keyboard
    or gamepad focus, so clicking it leaves the controller with the game, and its tooltips sit
    above the bar instead of under the mouse. Tooltip text (including each line of the connection
    summary) is unwrapped so the auto-sized window follows the text's natural width; wrapped
    text would collapse it to one character per line.
  - Volume: the slider sets the game audio from 0 to 100 (dragging, or the mouse wheel in steps
    of 5, with the value shown above it while it changes) and the speaker button mutes; unmuting
    at 0 goes back to 50. `AudioOutput` scales the PCM with `SDL_SetAudioStreamGain`, using the
    square of the volume, because loudness follows the square of the amplitude more closely
    than the amplitude itself (half way sounds about half as loud). The haptics output is not
    affected. `AppSettings.Volume` and `Muted` are saved when a change ends (slider released,
    wheel turned, mute toggled) and apply to every stream.
  - `StreamPanel` (settings button or F1, closed with F1, Escape or its close button) is a
    380 dp sheet along the right edge, the window's height less 12 dp margins, that slides and
    fades in over 180 ms. It shows the console's name and the connection's quality, four
    figures (resolution, frame rate, bitrate, latency), and three tabs as a segmented control:
    Picture (VSync, Image adjustments, smooth motion, sharpness, color saturation; these apply at once), Quality
    (the presets, Custom and hardware decoding; hidden while watching a friend's stream) and
    Details (picture size, frame rate and frames shown, bandwidth, latency, packet loss over
    the last second, decoder, smooth motion, frames recovered with FEC, frames lost, requested
    quality). Only the tab scrolls, so the header, the tabs and the buttons stay in view.
    Disconnect sits at the bottom. Resolution, frame rate, video format, bitrate and hardware
    decoding are fixed for a session
    ([changing the quality](protocol/09-stream-connection.md#changing-the-quality)), so
    "Restart to apply", next to Disconnect on the Quality tab, saves them and starts a new
    session to the same console. The console reports "in use" for a few seconds after a
    session ends, so every stream start retries the session request once per second for up to
    20 s (`ConnectRetry`); a restart takes about 10 s. `QualityPicker`, `QualityEditor` and
    `PictureEditor` draw the same controls here and in Settings; the narrow sheet puts each row
    of choices under its label.
- Every way a stream ends leads back to the launcher: closing the window while connecting or
  streaming ends the stream instead of quitting (SDL's quit-on-last-window-close is turned
  off; closing the window from the launcher quits), and a stream that ends by itself (console
  disconnect, 5 s of silence, see [stream connection](protocol/09-stream-connection.md#detecting-a-lost-connection))
  releases its session immediately. The home screen then explains why, except when the user
  ended the stream. A stream that ended in silence is connected again once by `StreamHost`
  ("The connection was lost. Reconnecting..."); a second loss before the new stream plays
  ends on the launcher.
- While the console reports that it cannot display the picture (the ctrl
  [display state](protocol/06-ctrl.md#display-state) messages), a notice at the top of the stream says that the PS5 hides this
  screen, since the picture is then the console's blocked screen. Its width is set before it is
  drawn (the text's width, at most 640 dp and the window minus 16 dp margins, rounded to an even
  number of pixels so it centers on a whole pixel) and only its height follows the text, which
  wraps between words beside the icon; an auto-sized window would shrink to one character per
  line. It stays above the toolbar in a portrait window too.
- `Ui/Widgets` builds the controls (buttons, rows, toggles, segmented controls, radio rows,
  sliders, notices, menus, keycaps) on top of Dear ImGui items, so keyboard and gamepad
  navigation keep working; custom-drawn items draw their own focus ring. Sliders run a Dear
  ImGui slider with its drawing hidden, for its mouse, keyboard and gamepad handling, and draw
  a thin track and a round knob where its grab is. Escape or the gamepad's Circle button goes
  back from secondary pages.
- `Ui/Theme` holds colors, the type scale and the ImGui style. The look is minimal: dark navy
  backgrounds, blue-tinted surfaces with subtle borders, and white as the accent for primary
  buttons, selected options and switches (with dark text and marks on top). Brighter semantic
  colors identify status (ready, resting, warnings, errors). What floats over the video uses
  dark navy at 90 % opacity, readable over a white picture. Sizes are in design
  units scaled by the window's content scale (`SdlHost.ContentScale`: display scale divided by
  pixel density) and updated when the window moves to a display with another scale. Text uses
  Inter with Lucide icons merged into each weight; Inter's own private-use glyphs are excluded
  so they do not hide the icons. Dear ImGui 1.92 rasterizes glyphs on demand at any size.
- Icons: `assets/logo.png` is the source artwork. `src/Ignite.App/Assets/Icons` holds a square,
  rounded crop of it (tighter at 16-32 px so the mark stays legible): `ignite.ico` is the
  executable icon on Windows (`ApplicationIcon`), and the embedded `ignite-*.png` images become the
  window icon through `SDL_SetWindowIcon` on every platform (32 px base with 48-256 px
  alternates for high-DPI). Inside the app (top bar, welcome screen) `Ui/Logo` draws the
  transparent logo from `Assets/Images/logo-{64,128,256,512}.png`, picking the smallest texture
  at least as tall as the target because SDL_Renderer textures have no mipmaps. The README
  shows `assets/logo-no-bg.png`, the transparent source those images are made from (trimmed,
  without the faint haze left by its background removal).
- PSN sign-in ends on a redirect page the app cannot intercept: the user copies its address
  and the app picks it up from the clipboard (or a "Paste address" button).

## Smooth motion

A console streams only the pictures the game renders: a game that runs at 30 fps sends 30
different pictures per second even when the stream was requested at 60 fps. Smooth motion
(Windows only, experimental) offers **Off**, **2×** and **4×** in Settings and in
the stream's Picture tab. Off is the default. The enabled modes insert one or three computed
pictures between every two decoded ones. Request 30 fps in Quality; interpolation changes
local presentation, not the stream requested from the console or the game's input rate.
The multipliers describe the output relative to the source rate: a 30 fps source becomes
60 fps at 2× or 120 fps at 4× when the display supports it.
The `smoothMotion` setting keeps its stored names `Off`, `Fps60` (2×) and `Fps120` (4×); earlier boolean values
still load (`true` selects `Fps60`, `false` selects `Off`). Unknown values fall back to Off
without discarding the other settings. Changing the mode resets the stored pair and timing.

- `Video/MotionInterpolator` runs Direct3D 11 compute shaders (`Video/Shaders/MotionInterpolation.hlsl`,
  compiled on first use in about 0.4 s) on the renderer's device. Every picture is stored as
  NV12 or P010 in one of two slots: decoder pictures are copied from their slice of the
  decoder's texture array, and pictures in system memory are first uploaded by
  `Video/PictureUploader` (planar 4:2:0 is interleaved into NV12). With sharpening or
  saturation on, the interpolator receives the enhanced picture. Each picture gets a luma pyramid at 1/2, 1/4,
  1/8 and 1/16 of its size.
- Motion is estimated from the coarsest level down, one vector per 4x4 level pixels (8x8
  full-resolution pixels at the finest level): an exhaustive search of ±8 level pixels at 1/16
  (±128 full-resolution pixels between pictures), then on each finer level the parent cell's
  vector and its neighbours' are tried and the best one is refined by one level pixel and by
  half of one. A small cost for straying from the parent's vector keeps flat areas still, and
  a 3x3 median after each level removes single wrong vectors.
- Matching is bilateral: a vector is judged at the midpoint by sampling the previous picture
  half a vector back and the next picture half a vector forward. This midpoint field is
  estimated only once per pair and reused for the requested times (`t = 0.5` for 2x;
  `t = 0.25, 0.5, 0.75` for 4x). To consult it at another time, first read a vector `v` at
  the output position `p`, then read the field at `p + (0.5 - t) * v`. Composition samples
  the previous picture at `p - t * v` and the next at `p + (1 - t) * v`, weighted by `1 - t`
  and `t`. Every output pixel has a source in both pictures; there are no holes to fill.
- Each intermediate picture is built per 2x2 luma block. A block that did not change between the pictures
  (mean luma difference under about 3 of 255 levels) stands still: bilateral matching alone
  can see through a static overlay to the moving background behind it, and a game's HUD would
  vanish from the interpolated picture. Other blocks pick the best match among the smooth
  field, the field one cell away in each direction and standing still. Luma and chroma are
  written straight into the NV12/P010 planes through typed unordered access views, and the
  result is copied into SDL's texture like a decoded picture.
- `Video/FramePacer` shows the first intermediate picture as soon as a picture arrives,
  followed by the remaining steps at equal intervals, ending with the real picture. The
  source interval is the median of the last 9 arrival intervals (at least 3 samples). Gaps
  over 100 ms are stalls: they do not affect the estimate or pair an old picture with the
  resumed stream. Source rates above 40 fps pass through, including 60 fps in either mode.
  Four steps need at least 3.8 display refreshes per source picture; otherwise the 4×
  mode falls back to two steps if at least 1.8 refreshes fit. Without room for two steps,
  pictures pass through and the status says "Standing by". Thus a 60 Hz display uses 2x
  even in 4× mode. Missed steps are skipped and new arrivals replace pending steps,
  avoiding a growing presentation queue. `VideoPresenter` accepts a `TimeProvider` for
  deterministic presentation tests; production uses the system clock.
- At 30 fps, 2x adds half a source interval (16.7 ms), while 4x adds three quarters
  (25 ms), plus GPU work and presentation scheduling. Output intervals are 16.7 and 8.3 ms
  respectively. The existing two source textures, one output texture and one motion field
  are reused; each intermediate is composed when due and copied to SDL before reuse.
- Historical measurements of the original midpoint implementation on an NVIDIA GTX 1660
  at 1080p: 0.4 to 0.6 ms for the copy and pyramid, 2.0 to 2.5 ms for motion estimation and
  one composition. These are not measurements of the new 4x mode.
- Limits: the game's own motion vectors and depth are not available, so things that appear
  from behind others ghost, motion of more than about 140 pixels between pictures is not
  found, content entering at the picture's edges smears, and a scene cut gives blended
  intermediate pictures. Four times the output rate does not add source information and
  may make these artifacts more apparent. Linux needs another implementation, since its
  SDL renderer is not Direct3D 11.

Verified with synthetic pictures (known motion, a static overlay, NV12, P010 and planar input)
and with decoded clips (HEVC decoded on the GPU without copies, 10-bit HEVC, H.264 decoded in
software) presented through a hidden SDL Direct3D 11 window. The 4x extension was verified
on 2026-12-04 with quarter-time synthetic luma/chroma/HUD checks, changing motion between
pairs, and the three decoded clips switched through Off, 4x, 2x and Off using a simulated
120 Hz clock on the real SDL Direct3D 11 renderer. A live PS5 session, physical 120 Hz
pacing and full-resolution 4x GPU timings have not yet been verified. The original 2x mode
was tried on a console stream at 30 fps (GTA 6 on a PS5, 2026-12-03): the user reported that
it works.

## Picture enhancement

A 1080p stream looks softer than the console's own output: the encoder drops fine detail to
fit the bitrate, and the picture is scaled to the window. Sharpness (Off, Low, Medium, High)
makes it crisper, and color saturation (Normal, +15 %, +30 %, +50 %) makes colors more vivid.
Both are off by default, in Settings and in the stream settings, Windows only, and work on
the GPU before the picture is shown or interpolated.

**Image adjustments** is the shared master toggle for smooth motion, sharpness and color
saturation, available above those controls in Settings > Display and in the stream's Picture
tab. `AppSettings.ImageAdjustmentsEnabled` is saved with the other preferences and defaults
to true, including when loading older settings, so existing filter choices keep working.
Turning it off disables the three controls and bypasses their GPU processing while retaining
their selected values. VSync remains independently configurable. Turning it back on restores
the saved choices without restarting the stream.

**F2** toggles Image adjustments while playing or watching on Windows; it is listed in
Settings > Controls and on the toggle itself. The shortcut handles only an initial key-down
event, ignoring key repeats, releases and events outside an active stream. `StreamHost`
passes the current toggle to `VideoPresenter` every render frame. The presenter skips both
enhancement and interpolation when disabled, reports smooth motion as Off, and clears the
stored pair and pending interpolation steps on a toggle change. The unfiltered picture is
shown from the next decoded picture; reenabling starts with a fresh pair and cadence.

- `Video/PictureEnhancer` copies each picture (from the decoder's texture array or from
  `PictureUploader`) into an NV12 or P010 texture and runs one compute shader
  (`Video/Shaders/Enhance.hlsl`) that writes the result through typed unordered access views.
  It runs while either setting changes the picture.
- Only luma is sharpened, with an unsharp mask: the pixel moves away from a 5x5 binomial blur
  of itself by 0.5, 1 or 2 times the difference. Chroma is not sharpened, since it has a
  quarter of the resolution and the eye sees detail mostly in luma.
- Saturation multiplies chroma's distance from neutral grey (128 in 8 bits, 512 in 10 bits)
  and keeps the result in the limited range (16 to 240, or 64 to 960). Luma is untouched, so
  brightness stays the same. On an HDR stream the change happens before SDL's tone mapping;
  colors that tone mapping already pushes to the edge of the SDR range barely change.
- The result is limited to the range of the pixel's 3x3 neighbourhood plus a small overshoot:
  a quarter of that range, at most 0.02 (about 5 of 255 levels). A strict clamp to the range
  leaves fine texture untouched, since its peaks are the neighbourhood's extremes, and lets a
  4-pixel soft edge get only slightly steeper. Unlimited overshoot draws bright and dark halos
  along strong edges. With the limit, fine texture gains about 25 % contrast at Medium and a
  soft edge's steepest step grows by about half at High, while halos stay within 5 levels.
- Measured on an NVIDIA GTX 1660 at 1080p: 0.7 ms per picture for the copy and the shader
  with sharpening. No delay is added beyond that.

Verified with synthetic pictures (a soft edge, fine texture and chroma near grey and near the
range's ends, in NV12, P010 and planar input), with a photo of a landscape blurred like a
stream, and with decoded clips (HEVC decoded on the GPU without copies, 10-bit HEVC, H.264
decoded in software, each with and without smooth motion) presented through a hidden SDL
Direct3D 11 window. Not yet verified on a console stream.
The master toggle was verified on the same three clip formats by comparing disabled output
pixel for pixel with a separate unfiltered presenter, checking that pending intermediate
pictures are canceled, and reenabling all saved filters during playback. Live console
validation of the toggle remains pending.

## Internet connection

Lets a PSN account that is a user on the console play on it from any network, with no VPN and
no opened ports. PSN servers only introduce the two sides: the client asks PSN to start a
Remote Play session, the console joins it, and both exchange their address candidates through
PSN messages. Each side then sends UDP probes to the other's candidates until a pair answers
(UDP hole punching). Two UDP paths are punched, one that carries registration, the session
request and the ctrl channel over the console's reliable UDP protocol (SCE RUDP), and one that
carries senkusha and the Takion stream. The stream never passes through PSN.

The protocol is described in [PSN Remote Play session](protocol/15-psn-session.md),
[hole punching](protocol/16-hole-punching.md) and [SCE RUDP](protocol/17-rudp.md).

- `Ignite.Psn/RemotePlay`: `PsnRemotePlayApi` (console list, session, start command, session
  messages), `PsnPushChannel` (the notification WebSocket, pinged every 5 s) and
  `PsnRemotePlaySession`, which opens a session, starts it for a console duid and returns
  data1, data2 and customData1. Sign-in sends a client duid so the token can open the push
  channel; installations signed in before that must sign in again. The push channel answers
  their token with HTTP 403, and a refresh token PSN refuses gets 400 or 401: both raise a
  `PsnException` with `NeedsSignIn`, which the app turns into "sign in again in Settings"
  instead of the raw error.
- `Ignite.Protocol/Punch`: `PunchSession` keeps the client sid and hashed id, numbers the
  requests and answers every console OFFER as soon as it arrives, handing each one out once. It speaks through
  `IPunchSignaling`, so the protocol does not depend on PSN. `PathPuncher` negotiates one path:
  candidates (LAN address, STUN from two servers with port prediction for NATs that step their
  ports), OFFER, connectivity checks, ACCEPT, and answering the console's checks until both
  sides accepted.
- `Ignite.Protocol/Rudp`: `RudpChannel` owns the ctrl path socket: handshakes, HTTP-like
  exchanges, resends until acknowledged, and it drops data frames the console repeats within
  one exchange (the console starts a new counter on every handshake) so the ctrl cipher
  counter cannot drift. `CtrlChannel` runs on a TCP or an RUDP transport.
- `RemotePlaySession.ConnectOverInternetAsync` runs the sequence of
  [SCE RUDP](protocol/17-rudp.md#order-of-the-internet-connection). Takion can borrow the
  data path socket: senkusha leaves it open (its receive loop polls instead of closing the
  socket) and the stream connection then takes it.
- `Ignite.Core/Internet/InternetConnector` keeps a PSN access token until 5 minutes before it
  expires and refreshes one at a time (keeping a new refresh token when PSN rotates it, so a
  second refresh with the old one cannot fail); the PSN session asks it for a valid token for
  each request, so leaving a session that outlived its first token still works. The connector
  opens the PSN session, punches the ctrl path and hands the data path puncher to the session. The PSN session lives as long as the stream and is left
  when the stream ends.
- In the app, every console PSN lists gets a card on the home screen
  ([one list of consoles](#one-list-of-consoles)) and is played with
  `StreamController.StartOverInternet`. A spectator link is not offered over the internet, and
  the "Remote Play in use" retry of LAN sessions is not used.

Not implemented yet: UPnP mappings, IPv6 candidates, and the many-socket port guessing for
NATs with random port allocation (such NATs on both sides need console sharing).

Verified on 2026-11-29 against a PS5 from a client on the console's own network: the PSN
session (with a token from a sign-in that sent the client duid; an older token gets HTTP 403 on
the push channel), both punched paths (selected through the LAN candidate), registration,
session request and ctrl over RUDP, senkusha, and a 60 fps H.264 stream with audio. Not yet
verified: a connection through real NATs (client on another network), the login passcode
over RUDP, and senkusha's MTU tests ([senkusha](protocol/10-senkusha.md#mtu-tests)).

## One list of consoles

The internet connection works on the console's own network too (the punched paths then select
LAN candidates) and registers at every connection, so a signed-in user can play without
pairing, as with the official app. The home screen therefore shows one list:

- `Ignite.Core/Internet/OnlineConsoles` keeps PSN's list of the account's consoles. It fetches
  when a sign-in with a refresh token appears (or changes) and then every 5 minutes, retrying
  a failure after 1 minute. The list is logged.
- `Ignite.Core/Consoles/PlayableConsoles.Merge` joins it with the consoles of the network.
  PSN's console duid and discovery's host id have nothing in common, so a PSN console is matched
  by name, a paired console first. Paired consoles are always listed; an unpaired console of the
  network is listed only when PSN lists it, since it cannot be played otherwise; a PSN console
  that is not on the network is listed on its own.
- `Ui/ConsoleStatus` picks the way to play: a paired console found on the network (ready or
  in rest mode) is played directly, which connects faster and can wake it without the
  internet; every other console PSN lists with Remote Play on is played through PSN, which
  also wakes it from rest mode.
- Pairing stays available, and is the only way without a PSN refresh token.

Verified on 2026-12-04 with a real account: PSN listed `PS5-838`, the name of the paired
console, so both became one card. Not yet verified, because the console was off: starting a
stream from a card PSN alone lists, and the features that came with this list (rest mode on
disconnect, the blocked-screen notice, reconnecting after a lost connection).

## Console sharing

Lets a friend on another network play on this user's console without opening router ports.
Both computers join the same VPN (Radmin VPN, Tailscale, ZeroTier...), and the sharing
computer, which is on the console's network, relays the Remote Play ports. The friend's
Ignite adds the sharing computer's VPN address with "Can't find your console?" and from then
on treats it as the console: pairing, wake-up and streaming all go through it. Nothing is
decoded or re-encoded; the stream stays encrypted end to end between the friend's Ignite and
the console.

- `Ignite.Relay/ConsoleRelay` listens on all Remote Play ports (see the
  [port table](protocol/README.md#connection-overview)) and forwards each to the same port of
  the console. Every exchange is started by the client and the console answers the address it
  came from, so no protocol message has to be rewritten.
- `UdpRelay` gives every client address its own upstream socket, so the console's replies go
  back to the client that caused them, and drops replies that do not come from the console.
  A client that sent or received nothing for 30 s is forgotten. On port 9295 every datagram
  is also sent to the console subnet's broadcast address, because a console in pairing mode
  answers only broadcast `SRC3` searches ([registration](protocol/04-registration.md)).
- `TcpRelay` opens one console connection per accepted client and copies bytes both ways,
  passing half-closes on, until both sides have closed.
- `RelayClientFilter` serves only clients outside the console's network that are not this
  computer, so sharing cannot be tried with a second Ignite on the sharing computer (it would
  also share the same data folder and see the console as already paired). Relaying discovery broadcasts from the home network, or this computer's own
  searches on its VPN interface, would make the console appear at two addresses. The
  addresses shown to the user are this computer's IPv4 addresses outside the console's
  network, without link-local and host-only adapters (Hyper-V/WSL, Docker), which another
  computer can never reach.
- `Ignite.Core/ConsoleSharing` shares one console at a time (the ports are fixed), restarts
  the relay when the console's address changes and stops it when the console is forgotten.
  Sharing is not saved: it ends when Ignite closes.
- The console sends its large video packets only to the relay, over the home network; the
  relay sends them on through ordinary sockets, which the operating system can fragment if
  the VPN's MTU is smaller. For the same reason senkusha's MTU tests
  ([senkusha](protocol/10-senkusha.md#mtu-tests)) pass through the relay at full size: only
  the client's own hop keeps the "don't fragment" flag.
- Windows Defender Firewall may ask whether Ignite can accept connections. VPN adapters are
  often classified as public networks, so access must be allowed there too.

Verified against a PS5 through the relay, from a client on another subnet: discovery is
answered with the console's normal status, and a TCP 9295 session request gets the same
answer as when sent directly. Pairing and a full stream from a friend's computer on another
network, over a VPN, were confirmed on 2026-11-26, so the console accepts the relay's address
in the `Host` header of authenticated requests. Not yet verified: waking the console through
the relay.

### Watching a shared console

The sharing computer can show the friend's stream in its own Ignite, without input, for the
console's owner to watch. The console takes only one Remote Play session at a time, so the
picture can only come from the friend's session, and nothing on the relay can decrypt it on
its own.

- The console's control messages, STREAMINFO included, are authenticated but not encrypted
  ([Takion](protocol/07-takion.md#authentication-of-control-packets)), so the relay reads the
  stream's resolutions, codec headers and audio format as they pass.
- Video and audio need the console's GKCrypt instance (index 3). The friend's Ignite gives
  the relay only that instance's key material, which cannot be used to send as the client
  ([one direction only](protocol/08-stream-crypto.md#one-direction-only)).
- `Ignite.Protocol/StreamObserver` follows one stream connection from the console's side of
  the path: it caches STREAMINFO, ends on DISCONNECT and, with the key and an attached sink,
  verifies, decrypts in place and reassembles AV packets with the same receivers as the
  client. While nobody watches it only tracks key positions, because the 32 bits on the
  wire cannot be resolved after a gap of 2 GiB or more. A sink that joins a running stream,
  or loses frames, needs a key frame, which the observer reports.
- The spectator channel is Ignite's own, on TCP port 9320 of the relay (`SpectatorLink.Port`,
  not a Remote Play port). After BANG the playing client connects to the console's address on
  that port. A real console refuses the connection, which costs one refused connection per
  session and nothing else; a relay accepts it only from the clients it serves. The client
  sends one 38-byte offer: `IGNW`, version `1`, the stream's codec as an `RP-StreamingType`
  value, and the 32-byte key material. The relay answers with one-byte signals: `1` someone
  started watching, `2` stopped watching, `3` key frame needed. The client asks the console
  for a key frame (`IDRREQUEST`) at most once per second, because key frames cost the player
  bandwidth. It closes the link when its stream ends.
- `UdpRelay` on port 9296 gives every client a tap that sees each console datagram right after
  it was passed on, so watching adds no delay for the player, and nothing a tap throws reaches
  the relay. `RelayedSessions` hands an offer's key to that client's sessions that have none.
  A session is watchable once its key verified a packet and STREAMINFO was seen, and ends on
  DISCONNECT, when the link closes or when the relay forgets the client.
- The key travels over the VPN in the clear; it decrypts only that one session's video and
  audio. If another program holds port 9320, sharing works without watching.
- In the app, the home screen of the sharing computer shows "Your friend is playing" with a
  Watch button while such a session exists. `StreamController.Watch` attaches to the session
  instead of connecting: the decoder follows the codec from the offer, input, gamepad feedback
  and haptics are left out, and the connecting screen stays until the first frame arrives.
  The toolbar has no PS button, its disconnect button stops watching at once, and the stream
  settings show the Picture and Details tabs only, with "Stop watching". The view ends with the friend's stream. The player's stream settings say
  when the sharing computer is watching.
- Both computers need an Ignite with this feature: an older client never offers the key, so
  Watch never appears.

## Releases and updates

Releases are built by `.github/workflows/release.yml` when a version tag (`v1.2.3`) is pushed.
The version comes from the tag. For each platform the workflow runs the tests, publishes a
self-contained build, downloads the previous release with `vpk download github` (so `vpk pack` can add a
delta package) and packages it with Velopack. A last job uploads both platforms to one GitHub
release. `vpk` is pinned as a local tool in `dotnet-tools.json`; keep it on the same version as
the `Velopack` package.

- Windows: `Ignite-win-x64-Setup.exe` installs per user into `%LOCALAPPDATA%\Ignite` (no
  administrator rights) with Desktop and Start menu shortcuts. A portable zip is published too.
- Linux: an AppImage, which updates itself in place. Like any AppImage it needs FUSE to run.
- The Velopack channel is the runtime id (`win-x64`, `linux-x64`). Channel names that are not
  the platform default become part of every file name, so both platforms fit in one release
  without clashing, and an installed copy follows the channel it was packaged with.
- The packages are not code-signed yet, so Windows SmartScreen warns when the installer runs.

In the app (`Ignite.Core/Updates`):

- `VelopackApp.Build().Run()` is the first call in `Main`: the installer and the updater start
  the app with their own arguments, and an update downloaded during an earlier run is applied
  there before the window opens. `vpk pack` refuses an executable whose `Main` lacks the call.
- `AppUpdater` checks the latest non-prerelease GitHub release once at start-up, through
  `IUpdateFeed` (`VelopackUpdateFeed` in the app, fakes in tests). Failures are ignored: being
  offline is normal and the next start checks again. Builds that were not installed (for
  example `dotnet run`) never check.
- The sidebar footer shows the installed version ("dev" for a build that was not installed).
  Settings > About repeats it and explains that development builds do not check for updates.
- Nothing is downloaded until the user agrees. The home screen shows "Ignite x.y.z is
  available" with a Download button, then the progress, then "Restart now". Restart now leaves
  the main loop, disposes the services and hands over to Velopack, which installs the update
  once the process has exited and starts Ignite again. Closing Ignite instead installs the
  update on the next start. The banner lives on the launcher, so a stream is never interrupted.
- `IGNITE_UPDATE_SOURCE` replaces GitHub with a local folder or URL of `vpk pack` output, to try
  an update before publishing it.

Verified on Windows on 2026-11-26 with locally packed versions and `IGNITE_UPDATE_SOURCE`: an
installed 0.0.1 offered 0.0.2, downloaded it (as a 220 KB delta) only after Download was
pressed, and restarted into 0.0.2; 0.0.2 then downloaded 0.0.3, was closed without
restarting, and came back as 0.0.3 on the next start. The workflow published v0.1.0 on
2026-11-26 (`Ignite-win-x64-Setup.exe`, `Ignite-win-x64-Portable.zip`,
`Ignite-linux-x64.AppImage`, the full packages and `releases.<channel>.json`). Not yet
verified: running the AppImage on Linux, and an update between two GitHub releases.

## Website

`site/` is a single static page (HTML and CSS, no build step) published to GitHub Pages at
https://lucasdcampos.github.io/ignite/ by `.github/workflows/pages.yml` whenever it changes on
`main`. Only that folder is deployed; `docs/` is not a Pages source because Jekyll would turn
the protocol documents into public pages. The repository's Pages source must be set to
"GitHub Actions".

- The page is served under `/ignite/`, so every link to its own files is relative.
- The presentation uses the app's dark palette with orange accents, system fonts and inline
  SVG icons. It remains one `index.html` and one `style.css`, with no JavaScript, external
  fonts, packages or build step. The responsive layout keeps navigation visible on small
  screens and stacks feature and download cards. Native `details` elements expose platform
  installation help; keyboard focus, a skip link and reduced-motion preferences are supported.
  When changing the page, check desktop and mobile layouts, anchor navigation and installation
  disclosures in a browser, including horizontal overflow and keyboard access.
- Images are copies (the 256 px app icon, the 32 px icon as favicon, `docs/images/home.png`),
  because Pages only serves what is inside `site/`.
  The README and website hero share the same 1600 × 900 launcher showcase, rendered with
  isolated demo data: Bedroom in rest mode, Living Room ready to play and Office PS5 offline.
  Use demo fixtures rather than a personal installation or live discovery when refreshing it.
  Refresh `docs/images/home.png` and `site/images/home.png` together, keeping the alternative
  text aligned with the image. Leave dimensions off the README image so narrow Markdown
  previews preserve its aspect ratio. The website declares matching intrinsic HTML dimensions
  and uses `height: auto` when scaling the image.
- The download buttons point at `releases/latest/download/<file>`, which relies on the release
  file names staying free of the version (see the channel note above). Renaming a release file
  breaks those links.

## Testing approach

`.github/workflows/ci.yml` builds with warnings as errors and runs every test on Windows and
Linux for each push to `main` and each pull request. SDL uses its dummy video and audio drivers
there, since the runners have neither.

The Linux CI and release jobs install FFmpeg's system video-loader libraries before running
tests (see [dependencies](dependencies.md#linux-system-video-libraries)). GPU filter array-slice
tests require a hardware device with video decoder profiles, since WARP cannot create decoder
texture arrays; the remaining GPU filter tests can still run on WARP. Zero-copy tests first
query the HEVC Main/Main10 decoder profile and output
format; they report when that hardware path is unavailable rather than treating any D3D11
device as a decoder. The log-open failure test uses a directory at the log path, since Unix
permits rotating files even when another handle has them open. Feedback timing tests advance
an injected clock and wait for observed packets with a bounded timeout, avoiding packet-count
assertions tied to the runner's scheduling speed.
The fake senkusha console delays echoes by 20 ms so its measured RTT produces a realistic
MTU-probe timeout instead of making the loopback test depend on the 5 ms minimum under load.
Stream statistics also accept a `TimeProvider` (the system clock by default), letting their
tests check the one-second sampling boundary and exact bandwidth without wall-clock sleeps.

- Protocol code is tested with known-answer vectors produced by a reference implementation
  (inputs chosen by us, only the outputs are kept) and with in-process fake consoles that
  play the console side of each exchange over loopback sockets.
- Media tests decode small H.264/HEVC clips generated with FFmpeg (`tests/Ignite.Media.Tests/Fixtures`).
  `testsrc-320x240-pq.hevc` is 10-bit HEVC tagged BT.2020/PQ, like the PS5's HDR stream
  (encoded with `hevc_nvenc -profile:v main10` and the `hevc_metadata` bitstream filter).
- Relay tests forward real datagrams and TCP connections between loopback sockets that play
  the client and the console. Spectator tests run a link and a listener over loopback and
  feed console packets encrypted with a known key to a relayed session.
- Smooth motion tests move a synthetic picture by known amounts and check luma and chroma
  at each quarter with a static overlay left in place, including repeated compositions and
  new pairs with different motion (they need a Direct3D 11 device, hardware or WARP, and do
  nothing without one). Frame pacing tests cover both modes, display fallback, missed steps,
  jitter, stalls and pass-through of 60 fps streams. Presentation tests decode the media
  fixtures through a hidden SDL Direct3D 11 window, switching all modes with a controlled
  120 Hz clock; they report that presentation was not exercised outside Windows or with
  SDL's dummy video driver, which CI uses because it has no display. UI tests activate all three choices in the full and compact picture editor
  and check their persistence; settings tests also load the earlier boolean values. Master
  toggle tests check preservation of the three filter values, disabled controls, independent
  VSync, persistence and older settings. F2 tests cover single presses, repeats, releases,
  unrelated keys and inactive streams. Native presentation tests compare bypassed output
  pixel for pixel with unfiltered output and check that all saved filters resume.
  Picture enhancement tests check that a soft edge gets steeper and fine texture gains
  contrast while every pixel stays near the range of its neighbourhood, flat areas and chroma
  stay unchanged, stronger settings sharpen more, and saturation scales chroma around grey
  within the limited range without touching luma.
- App tests check DualSense effects against byte vectors, capture SDL effect submission and
  resets with a virtual gamepad, and exercise native SDL resampling to verify channel
  routing, sample counts, continuity and the haptics queue's latency bound without hardware.
- The update flow (check, download on request, failures, install on restart) is tested with a
  fake `IUpdateFeed`. UI tests assert the rendered update notices and click Download, Try again
  and Restart now through the full flow, without downloading or installing a release. The
  version/dev footer is checked on Home and Settings with expanded and compact sidebars.
- Launcher logic (wake-and-play timing, console status, setup gating) has unit tests, and
  every page is drawn for a few frames with a headless Dear ImGui context to catch layout and
  id-stack errors.
- Image reduction tests verify area averaging, alpha-weighted colors, fully transparent
  pixels and odd dimensions. The TCP ctrl test peer reads the complete feature-enable
  exchange before closing, so client writes cannot race its shutdown.
- The app has a smoke-test mode: `IGNITE_SCREENSHOT=<file.bmp>` renders 90 frames, saves a
  screenshot and exits. Combined with `IGNITE_DATA_DIR` pointing at an empty directory it
  captures the first-run setup.

## Diagnostics

Connections fail in ways that only show on the user's network (NATs, firewalls, PSN errors),
so Ignite keeps a log that can be attached to a bug report.

- `Ignite.Core/Diagnostics/FileLog` writes `ignite.log` in the data directory and keeps the
  previous run's as `ignite.previous.log`. Lines carry the time, level, the logging class and
  the message. Debug and higher are written; past 4 MB only warnings and errors are. If the
  file cannot be opened (another Ignite holds it) the app runs without a log.
- The lower projects log through `Microsoft.Extensions.Logging.Abstractions` (`ILogger`, with
  `[LoggerMessage]` source-generated methods) and default to `NullLogger`, so they stay free of
  any logging backend. What is logged: start-up (version, OS, FFmpeg, renderer, refresh rate),
  each connection step with its elapsed time, senkusha's results or why its defaults were used,
  the hole punching candidates of both sides and the selected one, punch and PSN notification
  types (debug), stream info, how the stream ended, failures with their exception, and
  unhandled exceptions (`AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`).
- Never logged: tokens, keys, PINs, passcodes or the account id.
- Settings > Advanced copies the log (the last 256 KB to the clipboard) and opens the data
  folder that holds it.

## Configuration and storage

Per-user application data directory (`%APPDATA%/Ignite` on Windows,
`$XDG_CONFIG_HOME/ignite` on Linux), or the directory named by the `IGNITE_DATA_DIR`
environment variable (handy to try the first-run setup without touching real data). JSON files:

- `settings.json`: stream quality (one of the Performance / Balanced / Quality presets or
  custom values), display options, the volume and whether it is muted, whether the first-run
  setup was completed, and the window's
  position and size when Ignite last closed (ignored when no display shows its top edge, for
  example after a monitor was unplugged).
- `consoles.json`: registered consoles (nickname, MAC, host id, regist key, RP key).
- `ignite.log`, `ignite.previous.log`: the [diagnostics](#diagnostics) log of this run and the
  previous one.
- `account.json`: PSN account id and refresh token. Secrets are stored with the platform
  protection API where available (DPAPI on Windows; on Linux the files are readable only by the user).
