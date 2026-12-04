# Dependencies and licensing

Ignite is released under the MIT license. Every dependency must be compatible with
distributing Ignite under MIT; this file records each one and why it is acceptable.

## Relationship with other open source clients

Open source projects like Chiaki are licensed under copyleft licenses (AGPL-3.0). Ignite does
**not** contain their code: the protocol was documented in `docs/protocol/` from studying
them, and Ignite is implemented from that documentation with its own design. Copying or
translating their source code into Ignite would make Ignite a derivative work, so it is not
allowed (see `AGENTS.md`).

The protocol constant tables (see `docs/protocol/03-rpcrypt.md`) are data required for
interoperability with the console. They are embedded in `Ignite.Protocol` as a binary
resource (`Crypto/rpcrypt-tables.bin`).

The public OAuth client id/secret of the official Remote Play app are built in
(`PsnOAuthOptions.RemotePlayApp`) so PSN sign-in works without configuration.

## Dependencies

| Dependency | Version | Use | License | Notes |
|---|---|---|---|---|
| .NET 10 BCL | 10.0 | Runtime, sockets, crypto | MIT | |
| Google.Protobuf | 3.36.2 | Protobuf runtime | BSD-3-Clause | |
| Grpc.Tools (build only) | 2.85.0 | `.proto` code generation | Apache-2.0 | Not redistributed |
| FFmpeg.AutoGen | 9.0.1.1 | FFmpeg bindings | MIT | The package's own LICENSE.txt is MIT since version 7 |
| FFmpeg shared libraries (native) | 9.0.2 (avcodec-63), BtbN `lgpl-shared` build | Video decoding | LGPL-2.1+ | Downloaded by `build/Ffmpeg.targets` from a pinned BtbN/FFmpeg-Builds release, verified by SHA-256 and copied next to the executable with `ffmpeg-LICENSE.txt`. The libraries stay dynamically linked and replaceable. When updating, change the release, build name and both hashes together; the libavcodec major version must match FFmpeg.AutoGen. |
| Concentus | 2.2.3 | Opus decoding (managed) | BSD-3-Clause | |
| Microsoft.Extensions.Logging.Abstractions | 10.0.0 | `ILogger` and the `[LoggerMessage]` source generator for the log | MIT | Interfaces only; the file logger is Ignite's own (`FileLog`) |
| xUnit, Microsoft.NET.Test.Sdk, coverlet | see `Directory.Packages.props` | Tests | Apache-2.0 / MIT | Test only |
| Hexa.NET.SDL3 | 1.2.17 | SDL3 bindings and native SDL3 binaries | MIT (bindings), zlib (SDL3) | |
| Hexa.NET.ImGui | 2.2.9 | Dear ImGui bindings and native cimgui | MIT | |
| Hexa.NET.ImGui.Backends, .Backends.SDL3 | 1.0.18 | ImGui SDL3 platform and SDL_Renderer backends | MIT | |
| Vortice.Direct3D11 (with Vortice.DXGI, Vortice.DirectX, Vortice.Mathematics) | 3.8.3 | Direct3D 11 interop on Windows: sharing SDL's device with the decoder, GPU copies, smooth motion | MIT | |
| Vortice.D3DCompiler | 3.8.3 | Compiles the smooth motion shaders at run time | MIT | Calls `d3dcompiler_47.dll`, which is part of Windows; nothing native is shipped. Keep it on the same version as Vortice.Direct3D11. |
| System.Security.Cryptography.ProtectedData | 10.0.0 | DPAPI for stored secrets on Windows | MIT | |
| Velopack | 1.2.161 | Installed-version detection, update download and install | MIT | No dependencies on .NET 10. `vpk` adds its native updater executable to the packages. |
| vpk (build only) | 1.2.161 | Packages releases and uploads them to GitHub (`dotnet tool restore`) | MIT | Local tool in `dotnet-tools.json`; keep it on the same version as Velopack |
| Inter (font) | 4.1, `Inter-Regular.ttf` and `Inter-SemiBold.ttf` from the release archive | UI text | SIL OFL 1.1 | Embedded in `Ignite.App` (`Assets/Fonts`), unmodified. The license is shipped next to the executable as `licenses/Inter-LICENSE.txt`, as the OFL requires. |
| Lucide (icon font) | 0.554.0, `lucide.ttf` from the `lucide-static` package | UI icons | ISC (parts from Feather: MIT) | Embedded in `Ignite.App` as `Assets/Fonts/Lucide.ttf`; license shipped as `licenses/Lucide-LICENSE.txt`. Codepoints are listed in `Ui/Icons.cs`; take new ones from the same version's `lucide.css`. |

## Using a system FFmpeg

Building with `-p:IgniteBundleFfmpeg=false` skips the bundled FFmpeg. The FFmpeg folder set in
Settings > Advanced is used when given; otherwise Ignite searches `IGNITE_FFMPEG_PATH`, the
application directory, the usual install locations (winget, scoop, chocolatey, MSYS2,
`/usr/lib`...) and the `PATH`. Only libavcodec 63 (FFmpeg 9) is accepted. Media tests are
skipped when no FFmpeg is found.

## Linux system video libraries

The bundled FFmpeg uses system video-loader libraries on Linux, even when a test decodes in
software. Ubuntu CI and release runners install `libva-drm2`, `libva-x11-2` (libva, MIT),
`libvdpau1` (libvdpau, MIT), `libvulkan1` (Vulkan loader, Apache-2.0) and
`ocl-icd-libopencl1` (OpenCL ICD loader, BSD-2-Clause). The VA libraries pull in `libva2` and
the DRM loader. These remain system dependencies; the packages are not copied into Ignite's
release. The loaders provide API entry points, not a GPU or hardware codec support.

## Rules

- Prefer MIT, BSD, Apache-2.0, zlib or MPL-2.0 dependencies. Fonts may also use the SIL Open
  Font License 1.1, which allows bundling with any software as long as the license is shipped.
- LGPL is acceptable only for native libraries linked dynamically and replaceable by the user.
- GPL and AGPL dependencies are not allowed.
- Add a row here in the same change that adds a dependency, and a row (with its copyright line)
  to `THIRD-PARTY-NOTICES.md` when the dependency is redistributed. The app copies that file and
  `LICENSE` next to the executable.
