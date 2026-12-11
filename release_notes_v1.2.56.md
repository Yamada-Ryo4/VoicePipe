# VoicePipe v1.2.56

## 中文

本次正式版重点修复 **AEC 防回音参考链路反复重置/失锁** 与 **降噪偶发失效** 问题，并将麦克风降噪引擎升级为 **DeepFilterNet3**。

### 核心更新

- **升级降噪引擎为 DeepFilterNet3（48 kHz）**：
  - 替换原 RNNoise，显著提升对风扇底噪、宽带底噪和环境杂音的压制能力，同时大幅提升人声自然度与清晰度。
  - 默认降噪强度提升至 **100%**（从 `1.2.55` 及更早版本升级时，原默认 `85%` 会一次性自动迁移至 `100%`，自定义数值保持不变），干湿混合按精确 1440 样本（30 ms）算法延迟对齐，消除梳状滤波失真。
  - 后台异步预热加载模型，避免冷启动阻塞界面；内置 `vcruntime140.dll`，确保未安装 VC++ 运行库的纯净 Windows 系统开箱即用。
- **修复 AEC 回声消除稳定性与暂停过渡问题**：
  - **渲染回环静音保活流**：渲染端点回环伴随零音量静音保活流，避免视频暂停或播放静默超过 310 ms 后回环停包导致撤掉高通滤波、回退干声或恢复播放时冷重启 WebRTC AEC3。
  - **修复参考重置风暴与误判**：QPC 时间戳抖动不再清空参考队列或重建 AEC3；`RenderPacketContinuity` 恢复 ±2 样本位置舍入容差并防护恒为 0 的 `DevicePosition` 驱动；新增 `AecReferenceRecoveryGate` 防止异常驱动触发无限重置循环。
  - **修复参考回调抖动与备用缓冲积压**：允许 20 ms 级回调调度抖动而不向 AEC3 硬插假静音帧，避免长时运行后延迟偏移失锁；后台备用参考通道自动裁剪，切换参考源时不再灌入 500 ms 陈旧音频。
  - **修复麦克风断包连环重置**：单次麦克风 `DataDiscontinuity` 不再连环销毁重建降噪器，保护已收敛的噪声状态。
  - **新增 `AEC reference health` 诊断日志**：分离周期统计与重置代次，便于排查驱动断点与重置原因。
- **管线与交互修复**：
  - 修复直通模式下连续切麦或无音频源时切麦异常，补齐直通启动的回调租约撤销与 `PlaybackStopped` 监听。
  - 修复已选 AEC 参考设备/监听设备短暂离线或开机延迟就绪时被重置为系统默认的问题，上线后自动恢复。
  - 修复非 48 kHz 麦克风切麦时重采样时间戳 epoch 未复位及降噪器异常不可用时 UI 状态未同步的问题。

### 安装提示

安装前请先从托盘彻底退出旧版，再运行 `VoicePipeSetup.exe`。安装包包含 .NET 8 运行时、DeepFilterNet3 模型与 VB-Cable 文件，覆盖安装时会自动清理旧版残留的 `rnnoise.dll`。

校验值（`VoicePipeSetup.exe`）：
- `SHA-256`: `6B7AEFD26A26624311B36CF4373EE179C4CEC84BF979EE9C623CBDC36CA277EF`

*(安装包未进行 Authenticode 签名，Windows SmartScreen 可能提示“未知发布者”。)*

---

## English

This release fixes recurring **AEC reference reset/unlock issues** and **sudden noise-suppression dropouts**, and upgrades microphone denoising from RNNoise to **DeepFilterNet3**.

### Highlights

- **Upgraded Microphone Denoiser to DeepFilterNet3 (48 kHz)**:
  - Replaces RNNoise with DeepFilterNet3 for substantially stronger background noise suppression and higher speech fidelity.
  - Default strength is now **100%** (existing `0.85` defaults from `<=1.2.55` migrate once to `1.0`, while custom values are preserved) with exact 1440-sample (30 ms) latency-aligned dry/wet blending.
  - Asynchronous background model warmup prevents UI startup stalls, and `vcruntime140.dll` is bundled for clean Windows installations.
- **AEC Reference Stability & Pause-Transition Fixes**:
  - **Silent Render Loopback Keepalive**: Keeps the WASAPI render loopback graph ticking across pauses/silence so AEC3 does not bypass after 310 ms or cold-reset on playback resume.
  - **Eliminated Reference Reset Storms**: QPC timestamp jitter no longer flushes the reference queue or resets AEC3; `RenderPacketContinuity` tolerates ±2-sample rounding jitter and stuck-zero `DevicePosition` drivers; `AecReferenceRecoveryGate` bounds continuous discontinuity bursts.
  - **Jitter & Standby Buffer Protection**: Brief 1–2 frame callback jitter no longer injects synthetic silence into AEC3's render timeline; standby aggregate/app-fallback buffers are trimmed to prevent 500 ms stale bursts on source switch.
  - **Mic Discontinuity & Diagnostics**: Mic `DataDiscontinuity` flags no longer repeatedly destroy/recreate the denoiser; added `AEC reference health` reporting-interval diagnostics.
- **Pipeline & UI Fixes**:
  - Serialized passthrough microphone switching without transiently enabling app mixing, added missing callback ownership revocation and `PlaybackStopped` wiring in `StartMicPassthroughAsync`.
  - Preserved saved AEC reference and monitor devices across temporary disconnects with automatic restoration when reconnected.
  - Reset non-48 kHz mic resampler epoch on mic reset and synced UI toggle when denoiser becomes unavailable.

### Installation

Quit the previous instance from the system tray before running `VoicePipeSetup.exe`. The self-contained Windows x64 installer includes the .NET 8 runtime, DeepFilterNet3 assets, and VB-Cable files, and removes obsolete `rnnoise.dll` on upgrade.

Checksum (`VoicePipeSetup.exe`):
- `SHA-256`: `6B7AEFD26A26624311B36CF4373EE179C4CEC84BF979EE9C623CBDC36CA277EF`

*(The installer is unsigned; Windows SmartScreen may display an unknown publisher warning.)*
