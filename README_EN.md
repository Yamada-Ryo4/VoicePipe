<div align="center">
  <img src="logo.png" alt="VoicePipe" width="96" height="96" />
  <h1>VoicePipe</h1>
  <p>Lightweight Windows per-app audio router and mic mixer — send a single app's audio together with your microphone to any voice chat.</p>

  <p>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/releases"><img src="https://img.shields.io/github/v/release/Yamada-Ryo4/VoicePipe?style=flat-square&color=2ea44f" alt="Release"></a>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/stargazers"><img src="https://img.shields.io/github/stars/Yamada-Ryo4/VoicePipe?style=flat-square&color=e3b341" alt="Stars"></a>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/blob/main/LICENSE"><img src="https://img.shields.io/github/license/Yamada-Ryo4/VoicePipe?style=flat-square&color=007ec6" alt="License"></a>
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=flat-square" alt="Windows 10/11">
    <a href="https://support.yamadaryo.me/"><img src="https://img.shields.io/badge/Support-Buy%20me%20a%20coffee-10B981?style=flat-square" alt="Support"></a>
  </p>

  <p>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/releases/latest/download/VoicePipeSetup.exe"><b>Download Installer (VoicePipeSetup.exe)</b></a>
    &nbsp;·&nbsp;
    <a href="README.md">中文</a> / <b>English</b>
  </p>
</div>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/preview-en-dark.png" />
    <source media="(prefers-color-scheme: light)" srcset="docs/preview-en-light.png" />
    <img src="docs/preview-en-dark.png" alt="VoicePipe Interface Preview" width="820" />
  </picture>
</p>

## Quick Start

1. Download and run [**VoicePipeSetup.exe**](https://github.com/Yamada-Ryo4/VoicePipe/releases/latest/download/VoicePipeSetup.exe) (self-contained .NET runtime + VB-Cable driver included; requires Windows 10 2004+ or Windows 11).
2. Launch VoicePipe, choose your **App Audio Source** and **Microphone**, then click **Start Mixing**.
3. In Discord, Zoom, Teams, or your game voice settings, set the input microphone to **`CABLE Output (VB-Audio Virtual Cable)`**.

## Features

- **Per-App Audio Isolation**: Captures only the selected application's process tree via WASAPI Per-Process Loopback (automatically grouping multi-process browsers), keeping system pings and background apps out of your voice chat.
- **AI Denoise & Echo Cancellation**: Built-in **DeepFilterNet3** real-time neural noise suppression and **WebRTC AEC3** speaker echo cancellation on the microphone path only — app audio stays untouched.
- **Local Monitoring & Mic Passthrough**: Preview the mix in your headphones in real time, and optionally keep your microphone passing through after stopping app audio.
- **Low-Latency 48kHz Pipeline**: End-to-end 48kHz / 10ms pull-based mixing with 60fps waveform/spectrum visualization, clipping warnings, and independent gain controls.
- **Global Hotkeys & System Tray**: Bind hotkeys for mic mute and start/stop mixing, minimize to tray, and optionally restore your previous setup at startup.
- **Clean Modern UI**: Borderless dark & light themes, embedded live logs, and 5 languages (Simplified/Traditional Chinese, English, Japanese, Korean).

## Build & Architecture

<details>
<summary>Expand for build commands, installer packaging, and architecture docs</summary>

### Build from Source

Requires [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
# Build Release
dotnet build src/VoicePipe/VoicePipe.csproj -c Release

# Publish self-contained (win-x64)
dotnet publish src/VoicePipe/VoicePipe.csproj -c Release -r win-x64 --self-contained true

# Run unit tests
dotnet test tests/VoicePipe.Tests/VoicePipe.Tests.csproj -c Release
```

### Package Installer

Open `VoicePipe.iss` in [Inno Setup 6](https://jrsoftware.org/isinfo.php) and compile to generate `Output\VoicePipeSetup.exe` (bundles both the app and VB-Cable driver).

### Architecture

See [ARCHITECTURE.md](ARCHITECTURE.md) for details on the WASAPI Per-Process Loopback cache pool, 48kHz pull-based mix engine, and WebRTC AEC3 + DeepFilterNet3 processing chain.

</details>

## License

Licensed under [GNU AGPL v3.0](LICENSE). The bundled VB-Cable driver installer (`deps/vbcable_extracted`) is subject to VB-Audio's licensing terms.
