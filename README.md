<p align="center">
  <img src="assets/logo-no-bg.png" alt="Ignite logo: a flame over a game controller" width="180">
</p>

<h1 align="center">Ignite</h1>

<p align="center">
  <a href="#features">Features</a> ·
  <a href="#download">Download</a> ·
  <a href="#building">Building</a> ·
  <a href="#documentation">Documentation</a> ·
  <a href="#license">License</a>
</p>

An open source PlayStation 5 Remote Play client for Windows and Linux, written in C# / .NET.
As simple as the official app (sign in, play), with real control over stream quality.

<p align="center">
  <img src="docs/images/home.png" alt="Ignite Home demo with three PS5 consoles: in rest mode, ready to play, and offline">
</p>

## Features

- Sign in with PlayStation Network and play: the consoles of your account show up by
  themselves, at home or from any other network, with no VPN or open router ports
- Optional pairing with a PIN for faster connections on your home network, discovery of
  consoles on the network, wake from rest mode
- 360p to 1080p, 30/60 fps, H.264, HEVC or HEVC HDR, bitrate up to 100 Mbps
- Hardware video decoding (D3D11VA on Windows, VAAPI on Linux) with software fallback; H.264 on
  Windows is decoded in software, since D3D11VA cannot handle the PS5's H.264 slices
- On Windows: optional smooth motion (2× or 4×, up to 120 fps from a 30 fps stream), sharpening
  and color saturation, computed on the GPU; toggle all image adjustments with F2 while streaming
- Stream controls that show when the mouse moves: volume, the PS button, connection quality,
  settings and fullscreen
- DualSense haptics and adaptive triggers, other SDL gamepads, keyboard fallback
- Console sharing: let a friend play your console through your computer over a VPN, and watch
  their stream
- A log of each connection (Settings > Advanced > Log) to attach to bug reports

## Download

Get the latest version from [Releases](https://github.com/lucasdcampos/ignite/releases/latest):

- Windows: `Ignite-win-x64-Setup.exe` installs Ignite for your user, no administrator rights
  needed. Windows may warn that the publisher is unknown; choose "More info", then "Run anyway".
- Linux: download the `.AppImage`, make it executable and run it.

Ignite checks for new versions when it starts and asks before downloading one.

## Building

Requires the .NET 10 SDK. The first build downloads a pinned LGPL build of FFmpeg 9; build
with `-p:IgniteBundleFfmpeg=false` to use one installed on the system instead.

```
dotnet build
dotnet test
dotnet run --project src/Ignite.App
```

## Documentation

[Architecture](docs/architecture.md) · [Remote Play protocol](docs/protocol/README.md) ·
[Dependencies and licensing](docs/dependencies.md) · [Contributor guidelines](AGENTS.md)

## License

[MIT](LICENSE). Ignite is not affiliated with or endorsed by Sony Interactive Entertainment.
"PlayStation", "PS5" and "DualSense" are trademarks of Sony Interactive Entertainment Inc.
