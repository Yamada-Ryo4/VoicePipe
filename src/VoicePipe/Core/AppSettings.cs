using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace VoicePipe.Core;

public class AppSettings
{
    // ── existing ──
    public string LastAppProcessName { get; set; } = "";
    public int    LastAppPid         { get; set; } = 0;
    public string LastMicDeviceId    { get; set; } = "";
    public float  AppGain            { get; set; } = 0.30f;
    public float  MicGain            { get; set; } = 1.0f;
    public bool   MinimizeToTray     { get; set; } = true;
    public bool   AutoStartPipeline  { get; set; } = false;
    public string Language           { get; set; } = "zh-CN";
    public bool   IsDarkTheme        { get; set; } = true;

    // ── new ──
    internal const int CurrentDenoiseEngineVersion = 2;

    public bool   AutoStartBoot      { get; set; } = false; // Req 5 (registry Run entry mirror)
    public bool   NoiseGateEnabled   { get; set; } = false; // Req 4.5/4.8 default OFF
    public float  NoiseGateThreshold { get; set; } = 0.02f; // Req 4.7 linear amplitude (~ -34 dBFS)
    public float  DenoiseStrength      { get; set; } = 0.75f; // DeepFilterNet3 原生衰减上限强度 0~1（映射 0~24 dB，默认 0.75 ≈ 18 dB 兼顾防吞字与压噪）
    public int    DenoiseEngineVersion { get; set; } = 0;     // 反序列化缺失字段时落为 0 以便识别旧配置；新建/加载后规范化为 CurrentDenoiseEngineVersion (2)
    public bool   EchoCancellationEnabled { get; set; } = false; // 自动捕获真实播放端点，仅对选中麦克风做 AEC
    public string AecReferenceDeviceId { get; set; } = ""; // 空=系统默认播放端点
    public bool   AllowAggregateAecReference { get; set; } = false; // 聚合系统参考会包含无关播放，仅显式选择时启用

    // 本地监听（耳机回放）：主开关 + 两个子开关。默认全关。
    public bool   MonitorEnabled     { get; set; } = false; // 监听主开关
    public bool   MonitorApp         { get; set; } = false; // 子开关：单独监听 App
    public bool   MonitorMic         { get; set; } = false; // 子开关：单独监听麦克风（两子开关都关+主开关开=监听整个输出）
    public string MonitorDeviceId    { get; set; } = "";    // 监听输出目标设备 ID（空=系统默认播放设备）
    public float  MonitorGain        { get; set; } = 1.0f;  // 监听音量 0~2（独立于 VB-Cable 输出音量）

    // 开机自启时静默最小化到托盘（不弹主窗口）
    public bool   StartMinimized     { get; set; } = false;

    // 可视化模式：true=频谱图，false=波形图（默认波形）
    public bool   ShowSpectrum       { get; set; } = false;

    // 首次使用引导：首次启动显示一次上手说明，看过后置 true 不再显示
    public bool   FirstRunDone       { get; set; } = false;

    // 启动时自动检查更新（默认开启）
    public bool   AutoCheckUpdate    { get; set; } = true;

    // 卡片折叠状态（纯 UI，与功能开关无关）。默认折叠，用户展开后持久化。
    public bool   MonitorExpanded    { get; set; } = false;
    public bool   NoiseGateExpanded  { get; set; } = false;

    // 停止后保留麦克风直通：勾选时点"停止"只断 App 音频，麦克风继续直通到 VB-Cable
    public bool   MicPassthrough     { get; set; } = false;

    // 上次退出时管线是否在跑：用于"自动启动管线"开关下，决定本次启动是否真的恢复混音。
    // 这样用户上次手动按了"停止"再退出，下次启动就不会被自动启动覆盖到运行状态。
    public bool   LastWasRunning     { get; set; } = false;

    // 上次结束于"麦克风直通"状态（按了"停止"但勾了 MicPassthrough）。
    // 启动时如果 LastWasMicPassthrough=true，自动进入直通；否则按 LastWasRunning 决定是否完整恢复。
    public bool   LastWasMicPassthrough { get; set; } = false;

    public HotkeyBinding MuteHotkey     { get; set; } = HotkeyBinding.None; // Req 2.3
    public HotkeyBinding PipelineHotkey { get; set; } = HotkeyBinding.None; // Req 2.3
    // MicMuted is intentionally NOT persisted (session-only). App starts unmuted.

    // 下载代理：ProxyMode = "none" | "http" | "socks5" | "urlprefix"
    // 每种模式独立存地址，切换模式时互不干扰
    public string ProxyMode      { get; set; } = "none";
    public string ProxyHttpAddr  { get; set; } = "";  // 如 127.0.0.1:7890
    public string ProxySocksAddr { get; set; } = "";  // 如 127.0.0.1:1080
    public string ProxyUrlPrefix { get; set; } = "";  // 如 https://ghproxy.com

    internal static readonly string[] SupportedLanguages = { "zh-CN", "zh-TW", "en-US", "ja-JP", "ko-KR" };
    private static readonly Dictionary<string, string> CanonicalLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-CN"] = "zh-CN",
        ["zh-TW"] = "zh-TW",
        ["en-US"] = "en-US",
        ["ja-JP"] = "ja-JP",
        ["ko-KR"] = "ko-KR",
    };
    private static readonly HashSet<string> SupportedProxyModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "http", "socks5", "urlprefix"
    };
    private static readonly object _saveLock = new();
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    [JsonIgnore]
    internal string? StoragePath { get; init; }

    private static string GetFilePath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoicePipe");
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        return Path.Combine(dir, "appsettings.json");
    }

    private static readonly string FilePath = GetFilePath();

    // ★ 共享单例（线程安全 Lazy）：ViewModel 和 MainWindow 必须用同一个实例，
    // 否则各自 Load 出独立实例后分别 Save 会互相覆盖字段（如改语言丢增益，改增益丢语言）。
    private static readonly Lazy<AppSettings> _current = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    public static AppSettings Current => _current.Value;

    public static AppSettings Load() => Load(FilePath);

    public void Save() => Save(StoragePath ?? FilePath);

    private static string BackupPath(string path) => path + ".bak";

    /// <summary>
    /// Path-based load overload (testable). If the primary file is unreadable, restores the
    /// last known-good backup rather than silently discarding the user's settings.
    /// </summary>
    internal static AppSettings Load(string path)
    {
        lock (_saveLock)
        {
            if (TryLoad(path, out var settings)) return settings;

            string backup = BackupPath(path);
            if (TryLoad(backup, out settings))
            {
                Serilog.Log.Warning("Settings file {Path} was invalid; recovered from backup {Backup}", path, backup);
                return settings;
            }

            return new AppSettings { DenoiseEngineVersion = CurrentDenoiseEngineVersion };
        }
    }

    private static bool TryLoad(string path, out AppSettings settings)
    {
        settings = new AppSettings { DenoiseEngineVersion = CurrentDenoiseEngineVersion };
        try
        {
            if (!File.Exists(path)) return false;
            string json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var deserialized = JsonSerializer.Deserialize<AppSettings>(json);
            if (deserialized == null) return false;
            settings = deserialized;
            NormalizeAndMigrate(settings);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to load settings from {Path}", path);
            return false;
        }
    }

    // 与 TryLoad 共享同一合法性判据（字段类型错误或损坏均不得覆写最后一个好 .bak）。
    private static bool IsValidSettingsObjectFile(string path) => TryLoad(path, out _);

    private static void NormalizeAndMigrate(AppSettings settings)
    {
        settings.LastAppProcessName ??= "";
        settings.LastMicDeviceId ??= "";
        settings.AecReferenceDeviceId ??= "";
        settings.MonitorDeviceId ??= "";
        settings.ProxyHttpAddr ??= "";
        settings.ProxySocksAddr ??= "";
        settings.ProxyUrlPrefix ??= "";

        settings.Language = !string.IsNullOrWhiteSpace(settings.Language) &&
                            CanonicalLanguages.TryGetValue(settings.Language.Trim(), out string? canonicalLang)
            ? canonicalLang
            : "zh-CN";

        settings.ProxyMode = !string.IsNullOrWhiteSpace(settings.ProxyMode) &&
                             SupportedProxyModes.Contains(settings.ProxyMode.Trim())
            ? settings.ProxyMode.Trim().ToLowerInvariant()
            : "none";

        settings.NoiseGateThreshold = float.IsFinite(settings.NoiseGateThreshold) && settings.NoiseGateThreshold >= 0f
            ? settings.NoiseGateThreshold
            : 0.02f;
        settings.DenoiseStrength = float.IsFinite(settings.DenoiseStrength)
            ? Math.Clamp(settings.DenoiseStrength, 0f, 1f)
            : 0.75f;
        settings.AppGain = float.IsFinite(settings.AppGain) && settings.AppGain >= 0f ? settings.AppGain : 0.30f;
        settings.MicGain = float.IsFinite(settings.MicGain) && settings.MicGain >= 0f ? settings.MicGain : 1.0f;
        settings.MonitorGain = float.IsFinite(settings.MonitorGain) && settings.MonitorGain >= 0f ? settings.MonitorGain : 1.0f;

        // 按源引擎版本精确迁移旧默认值，绝不把另一版本的用户自定义值误改：
        // - v0 (RNNoise): 旧默认 0.85 → 0.75（保留用户手调的 1.0 等自定义值）
        // - v1 (1.2.56 DF3): 旧默认 1.0 → 0.75（保留用户手调的 0.85 等自定义值）
        if (settings.DenoiseEngineVersion <= 0)
        {
            if (MathF.Abs(settings.DenoiseStrength - 0.85f) < 0.001f)
                settings.DenoiseStrength = 0.75f;
            settings.DenoiseEngineVersion = CurrentDenoiseEngineVersion;
        }
        else if (settings.DenoiseEngineVersion == 1)
        {
            if (MathF.Abs(settings.DenoiseStrength - 1.0f) < 0.001f)
                settings.DenoiseStrength = 0.75f;
            settings.DenoiseEngineVersion = CurrentDenoiseEngineVersion;
        }
    }

    /// <summary>
    /// Path-based save overload (testable). Serialized under _saveLock; writes a sibling temporary
    /// file, then atomically replaces the primary file while retaining a last-known-good backup.
    /// </summary>
    internal void Save(string path)
    {
        lock (_saveLock)
        {
            if (DenoiseEngineVersion < CurrentDenoiseEngineVersion)
                DenoiseEngineVersion = CurrentDenoiseEngineVersion;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                File.WriteAllText(temp, JsonSerializer.Serialize(this, WriteOptions));

                if (File.Exists(path))
                {
                    if (IsValidSettingsObjectFile(path))
                        File.Replace(temp, path, BackupPath(path), ignoreMetadataErrors: true);
                    else
                        File.Move(temp, path, overwrite: true);
                }
                else
                {
                    File.Move(temp, path, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Failed to save settings to {Path}; keeping in-memory values", path);
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }
}
