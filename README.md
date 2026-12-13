<div align="center">
  <img src="logo.png" alt="VoicePipe" width="96" height="96" />
  <h1>VoicePipe</h1>
  <p>Windows 轻量级应用音频路由与麦克风混音工具 — 把指定应用的声音和你的麦克风一起送进语音软件。</p>

  <p>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/releases"><img src="https://img.shields.io/github/v/release/Yamada-Ryo4/VoicePipe?style=flat-square&color=2ea44f" alt="Release"></a>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/stargazers"><img src="https://img.shields.io/github/stars/Yamada-Ryo4/VoicePipe?style=flat-square&color=e3b341" alt="Stars"></a>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/blob/main/LICENSE"><img src="https://img.shields.io/github/license/Yamada-Ryo4/VoicePipe?style=flat-square&color=007ec6" alt="License"></a>
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=flat-square" alt="Windows 10/11">
    <a href="https://support.yamadaryo.me/"><img src="https://img.shields.io/badge/Support-Buy%20me%20a%20coffee-10B981?style=flat-square" alt="Support"></a>
  </p>

  <p>
    <a href="https://github.com/Yamada-Ryo4/VoicePipe/releases/latest/download/VoicePipeSetup.exe"><b>下载安装包 (VoicePipeSetup.exe)</b></a>
    &nbsp;·&nbsp;
    <b>中文</b> / <a href="README_EN.md">English</a>
  </p>
</div>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/preview-dark.png" />
    <source media="(prefers-color-scheme: light)" srcset="docs/preview-light.png" />
    <img src="docs/preview-dark.png" alt="VoicePipe Interface Preview" width="820" />
  </picture>
</p>

## 快速开始

1. 下载并运行 [**VoicePipeSetup.exe**](https://github.com/Yamada-Ryo4/VoicePipe/releases/latest/download/VoicePipeSetup.exe)（已内置 .NET 运行时与 VB-Cable 虚拟声卡驱动，需 Windows 10 2004+ 或 Windows 11）。
2. 打开 VoicePipe，选择 **App 音频源** 与你的 **麦克风**，点击 **开始混音**。
3. 在 Discord、QQ、KOOK 或游戏语音设置中，将麦克风设备设为 **`CABLE Output (VB-Audio Virtual Cable)`**。

## 核心特性

- **单应用音频隔离**：基于 WASAPI 进程树捕获，只抓取所选应用的声音（自动合并浏览器多进程），不会串入系统提示音或其他软件声音。
- **AI 降噪与回声消除**：内置 **DeepFilterNet3** 实时神经降噪与 **WebRTC AEC3** 扬声器回声消除，仅作用于麦克风，不损耗应用音质。
- **本地监听与直通**：支持在耳机里实时监听混音效果；可开启「停止后保留麦克风直通」，断开应用音频后仍能继续正常通话。
- **低延迟与 60fps 可视化**：全链路 48kHz / 10ms 低延迟输出，提供实时波形与频谱预览、削波变红提示及独立增益控制。
- **全局热键与托盘常驻**：支持自定义静音与启停全局热键、关闭最小化到托盘以及开机自动恢复上次配置。
- **现代轻量界面**：无边框深/浅色双主题、内嵌实时日志视图，支持简中 / 繁中 / English / 日本語 / 한국어。

## 开发与构建

<details>
<summary>展开查看源码构建、安装包打包与架构文档</summary>

### 从源码构建

需要 [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
# 编译 Release
dotnet build src/VoicePipe/VoicePipe.csproj -c Release

# 发布自包含版本（win-x64）
dotnet publish src/VoicePipe/VoicePipe.csproj -c Release -r win-x64 --self-contained true

# 运行单元测试
dotnet test tests/VoicePipe.Tests/VoicePipe.Tests.csproj -c Release
```

### 打包安装程序

使用 [Inno Setup 6](https://jrsoftware.org/isinfo.php) 打开根目录下的 `VoicePipe.iss` 并编译，生成的单文件安装包位于 `Output\VoicePipeSetup.exe`（自动打包主程序与 VB-Cable 驱动）。

### 架构说明

音频管线（WASAPI Per-Process Loopback、48kHz Pull 混音引擎、WebRTC AEC3 + DeepFilterNet3 处理链与会话缓存）详见 [ARCHITECTURE.md](ARCHITECTURE.md)。

</details>

## 开源协议

本项目基于 [GNU AGPL v3.0](LICENSE) 协议开源。附带的 VB-Cable 驱动安装器（`deps/vbcable_extracted`）受 VB-Audio 官方授权条款约束。
