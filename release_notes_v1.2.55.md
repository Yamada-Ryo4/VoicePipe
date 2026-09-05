# VoicePipe v1.2.55

## 中文

本次正式版以 **1.2.54 最终版**为基础，恢复该版本的音频处理实现。

- 恢复 1.2.54 的 WebRTC AEC、RNNoise、参考捕获及运行行为，不包含此前本地测试版新增的双路匹配 DSP 和后台性能优化。
- 版本号统一为 **1.2.55**。
- “消除扬声器回声”设置独立支持折叠，左侧三角形随展开/收起旋转，样式参考“降噪”。折叠只影响设置显示，不改变 AEC 开关或音频状态。
- 同步发布对应开源代码及 Windows x64 自包含安装包。

### 安装提示

安装前请先从托盘彻底退出旧版，再运行 `VoicePipeSetup.exe`。安装包包含 .NET 运行时与 VB-Cable 文件。

如果之前安装过同名的本地 1.2.55 测试版，请以本次 GitHub Release 的安装包及 `SHA256.txt` 为准。程序显示版本号相同不代表二进制内容相同。

### 已知边界

本版选择回到用户反馈相对更好的 1.2.54 音频基线，不宣称所有设备上的暂停杂音、残余回声或驱动问题均已解决。请按实际播放设备选择 AEC 参考源。安装包未进行 Authenticode 签名，Windows 可能显示“未知发布者”。

## English

This official release restores the final **1.2.54** implementation and publishes it as **1.2.55**.

- Restores the 1.2.54 audio pipeline; the later local experimental dual-DSP matching and background-performance changes are not included.
- Adds an independently collapsible speaker echo-cancellation settings panel with a rotating triangle. Collapsing the panel does not toggle AEC or change audio processing.
- Publishes matching open-source code and a self-contained Windows x64 installer.

Quit the previous instance from the system tray before installing. If a local experimental build also identified itself as 1.2.55, use this GitHub Release's installer and checksum to identify the official build.

This is a return to the user-preferred baseline, not a claim that pause noise or every device-specific acoustic issue has been eliminated. The installer is unsigned.
