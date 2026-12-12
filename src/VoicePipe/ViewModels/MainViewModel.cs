using System;
using System.Linq;
using System.Windows;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VoicePipe.Audio;
using VoicePipe.Core;
using VoicePipe.Services;

namespace VoicePipe.ViewModels;

public partial class AudioProcessItem : ObservableObject
{
    [ObservableProperty] private int _pid;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _iconPath;
    [ObservableProperty] private float _peakLevel;

    /// <summary>峰值达到/超过 0.99（接近满刻度）即视为削波</summary>
    public bool IsClipping => PeakLevel >= 0.99f;

    partial void OnPeakLevelChanged(float value) => OnPropertyChanged(nameof(IsClipping));

    /// <summary>ComboBox 显示文本</summary>
    public string DisplayName => $"{Name}  (PID {Pid})";
}

public partial class MicDeviceItem : ObservableObject
{
    [ObservableProperty] private string _id = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private float _peakLevel;
    internal string BaseName { get; set; } = "";

    /// <summary>峰值达到/超过 0.99（接近满刻度）即视为削波</summary>
    public bool IsClipping => PeakLevel >= 0.99f;

    partial void OnPeakLevelChanged(float value) => OnPropertyChanged(nameof(IsClipping));
}

/// <summary>监听输出可选设备项（Id 空字符串代表“系统默认”）。</summary>
public partial class MonitorDeviceItem : ObservableObject
{
    [ObservableProperty] private string _id = "";
    [ObservableProperty] private string _name = "";
    internal string BaseName { get; set; } = "";
}

public partial class MainViewModel : ObservableObject
{
    private readonly PipelineManager _pipeline = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _waveformTimer;
    private readonly DispatcherTimer _settingsSaveTimer;
    private bool _settingsSavePending;
    private bool _denoiseFailureNotified;

    internal enum PipelineUiMode
    {
        Idle = 0,
        StandaloneMonitor = 1,
        MicPassthrough = 2,
        Mixing = 3
    }

    private PipelineUiMode _pipelineMode = PipelineUiMode.Idle;
    private int _modeRequestEpoch;
    private bool _suppressSelectionSideEffects;
    private bool _initialStandaloneMonitorAttempted;
    private bool _isMicPassthroughActive => _pipelineMode == PipelineUiMode.MicPassthrough;

    internal PipelineUiMode CurrentPipelineModeForTest => _pipelineMode;
    internal int ModeRequestEpochForTest => _modeRequestEpoch;
    internal void SetPipelineModeForTest(PipelineUiMode mode) => SetPipelineMode(mode);
    internal void BumpModeRequestEpochForTest() => _modeRequestEpoch++;

    private void SetPipelineMode(PipelineUiMode mode)
    {
        _pipelineMode = mode;
        IsRunning = mode == PipelineUiMode.Mixing;
    }

    [ObservableProperty] private ObservableCollection<AudioProcessItem> _processes = new();
    [ObservableProperty] private AudioProcessItem? _selectedProcess;

    [ObservableProperty] private ObservableCollection<MicDeviceItem> _micDevices = new();
    [ObservableProperty] private MicDeviceItem? _selectedMic;

    [ObservableProperty] private float _appGain = 0.70f;
    [ObservableProperty] private float _micGain = 1.0f;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private bool _isCableAvailable;
    [ObservableProperty] private bool _micPassthrough;

    // ★ RefreshAllAsync 重入守卫：_refreshTimer.Tick 用 async void lambda，
    //   若上一轮 2s 内未完成又触发，会并发修改 Processes/MicDevices 集合。用此标志跳过重叠调用。
    private bool _refreshing;

    // ★ 直通态切麦防重入：用户快速连切两次麦时，第一次 Start->Stop 还在 await _gate，
    //   第二次又触发 Start -> await _gate 永久等待 -> UI 卡死。用此标志跳过重叠触发。
    private bool _passthroughSwitching;
    private string? _pendingPassthroughMicId;
    [ObservableProperty] private bool _isMicMuted;

    /// <summary>共享的管线管理器，供设置面板实时应用降噪等设置。</summary>
    public PipelineManager Pipeline => _pipeline;

    [ObservableProperty] private float[] _waveformData = Array.Empty<float>();

    // 卡片折叠状态（纯 UI，与功能开关 MonitorEnabled/NoiseGateEnabled 解耦）。
    [ObservableProperty] private bool _monitorExpanded;
    [ObservableProperty] private bool _noiseGateExpanded;

    // 频谱数据（双缓冲，与波形并存；由 ShowSpectrum 决定 UI 显示哪个）
    [ObservableProperty] private float[] _spectrumData = Array.Empty<float>();
    [ObservableProperty] private bool _showSpectrum;
    // 首次使用引导遮罩（首次启动显示一次）
    [ObservableProperty] private bool _showFirstRunGuide;
    private readonly float[][] _spectrumBuffers = { new float[VoicePipe.Audio.SpectrumAnalyzer.Bars], new float[VoicePipe.Audio.SpectrumAnalyzer.Bars] };
    private int _spectrumBufferIndex;

    // 输出峰值（dBFS 文本，如 "-12.3 dB" / "−∞"），在波形定时器里更新
    [ObservableProperty] private string _outputPeakText = "−∞ dB";

    // ── 设置面板（主页面内嵌切换视图，非独立窗口）──
    [ObservableProperty] private bool _showSettings;

    // 托盘 / 噪声门 / 自启 设置（基于共享 AppSettings.Current，即时应用 + 持久化）
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _noiseGateEnabled;
    [ObservableProperty] private float _noiseGateThreshold;
    [ObservableProperty] private float _denoiseStrength;
    [ObservableProperty] private bool _echoCancellationEnabled;
    [ObservableProperty] private MonitorDeviceItem? _selectedAecReferenceDevice;
    [ObservableProperty] private bool _allowAggregateAecReference;
    [ObservableProperty] private string _echoCancellationStatus = "Disabled";
    [ObservableProperty] private string _echoCancellationBackend = "";

    // 本地监听（耳机回放）：主开关 + 两个子开关
    [ObservableProperty] private bool _monitorEnabled;
    [ObservableProperty] private bool _monitorApp;
    [ObservableProperty] private bool _monitorMic;
    // 监听输出设备列表 + 选中项（首项为"系统默认"，Id=""）；AEC 参考设备列表单独过滤被回采排除的虚拟端点。
    [ObservableProperty] private ObservableCollection<MonitorDeviceItem> _monitorDevices = new();
    [ObservableProperty] private ObservableCollection<MonitorDeviceItem> _aecReferenceDevices = new();
    [ObservableProperty] private MonitorDeviceItem? _selectedMonitorDevice;
    [ObservableProperty] private float _monitorGain;
    [ObservableProperty] private bool _autoStartBoot;
    [ObservableProperty] private bool _autoStartPipelineSetting;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _autoCheckUpdate;

    // ★ 下载代理设置：每种模式独立地址，切换时互不干扰
    [ObservableProperty] private string _proxyMode = "none";
    [ObservableProperty] private string _proxyHttpAddr = "";
    [ObservableProperty] private string _proxySocksAddr = "";
    [ObservableProperty] private string _proxyUrlPrefix = "";

    // ★ 输入框绑定用：根据当前模式返回/设置对应地址
    public string ProxyAddress
    {
        get => ProxyMode switch
        {
            "http" => ProxyHttpAddr,
            "socks5" => ProxySocksAddr,
            "urlprefix" => ProxyUrlPrefix,
            _ => ""
        };
        set
        {
            switch (ProxyMode)
            {
                case "http": ProxyHttpAddr = value; break;
                case "socks5": ProxySocksAddr = value; break;
                case "urlprefix": ProxyUrlPrefix = value; break;
            }
            OnPropertyChanged(nameof(ProxyAddress));
        }
    }

    // ★ 派生属性控制 UI 显隐
    public bool HasProxy => !string.Equals(ProxyMode, "none", StringComparison.OrdinalIgnoreCase);
    public bool IsProxyHttp => string.Equals(ProxyMode, "http", StringComparison.OrdinalIgnoreCase);
    public bool IsProxySocks5 => string.Equals(ProxyMode, "socks5", StringComparison.OrdinalIgnoreCase);
    public bool IsProxyUrlPrefix => string.Equals(ProxyMode, "urlprefix", StringComparison.OrdinalIgnoreCase);

    // 热键绑定 + 冲突标志
    [ObservableProperty] private HotkeyBinding _muteHotkey;
    [ObservableProperty] private HotkeyBinding _pipelineHotkey;
    [ObservableProperty] private bool _muteHotkeyConflict;
    [ObservableProperty] private bool _pipelineHotkeyConflict;

    // 由 MainWindow 注入的服务（热键注册 / 开机自启）
    private Services.HotkeyManager? _hotkeyManager;
    private Services.AutoStartService? _autoStartService;
    private bool _settingsLoading;

    // ── 检查更新 ──
    private readonly Services.UpdateService _updateService = new();
    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _isCheckingUpdate;
    // 下载进度：0~1，仅在下载安装包时有意义；IsDownloading 控制进度条显隐
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string _downloadPercentText = "";

    /// <summary>当前版本号（显示在设置里）。</summary>
    public string AppVersion => Services.UpdateService.LocalVersion;

    // ★ 波形双缓冲：交替使用两个数组，既给绑定提供引用变化以触发重绘，
    // 又避免每帧 new float[512]（只在首次分配两个，之后复用）。
    private readonly float[][] _waveformBuffers = { new float[512], new float[512] };
    private int _waveformBufferIndex;

    public MainViewModel() : this(AppSettings.Current, startBackgroundServices: true) { }

    internal MainViewModel(AppSettings settings, bool startBackgroundServices = true)
    {
        _settings = settings;
        // ★ 必须先初始化防抖定时器，再回填任何可观察属性（且全程保持 _settingsLoading=true），
        //   彻底消除构造函数触发 OnXxxChanged → PersistSettingsDebounced 空指针崩溃及启动写盘。
        _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _settingsSaveTimer.Tick += (_, _) => FlushPendingSettingsSave();

        _settingsLoading = true;
        try
        {
            AppGain = _settings.AppGain;
            MicGain = _settings.MicGain;
            ShowSpectrum = _settings.ShowSpectrum;
            MonitorExpanded = _settings.MonitorExpanded;
            NoiseGateExpanded = _settings.NoiseGateExpanded;
            MicPassthrough = _settings.MicPassthrough;
            ShowFirstRunGuide = !_settings.FirstRunDone;
            NoiseGateEnabled = _settings.NoiseGateEnabled;
            NoiseGateThreshold = _settings.NoiseGateThreshold;
            DenoiseStrength = _settings.DenoiseStrength;
            EchoCancellationEnabled = _settings.EchoCancellationEnabled;
            AllowAggregateAecReference = _settings.AllowAggregateAecReference;
            MonitorEnabled = _settings.MonitorEnabled;
            MonitorApp = _settings.MonitorApp;
            MonitorMic = _settings.MonitorMic;
            MonitorGain = _settings.MonitorGain;
        }
        finally
        {
            _settingsLoading = false;
        }

        // 应用持久化的设备 ID（下拉列表项将在首轮 RefreshAllAsync 中回填）
        _pipeline.AecReferenceDeviceId = _settings.AecReferenceDeviceId;
        _pipeline.MonitorDeviceId = _settings.MonitorDeviceId;

        // 监听捕获/虚拟麦故障（携带故障源实例与原始 Writer 代次，在闸门内按实际归属条件停机）
        _pipeline.SessionCaptureFailed += (_, args) =>
        {
            var failingSource = args.FailingSource;
            int failedWriterGen = args.WriterGeneration;
            string msg = args.Message;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            dispatcher.BeginInvoke(async () =>
                await HandleSessionCaptureFailedAsync(failingSource, failedWriterGen, msg));
        };

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += async (_, _) => await RefreshAllAsync();

        _waveformTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) }; // 20fps
        _waveformTimer.Tick += WaveformTimer_Tick;

        if (startBackgroundServices)
        {
            _refreshTimer.Start();
            _waveformTimer.Start();
            PeakMonitor.Start();
            _ = RefreshAllAsync();
        }
    }

    internal async Task HandleSessionCaptureFailedAsync(object failingSource, int failedWriterGen, string msg)
    {
        // 在 await 之前快照 epoch：若等待停机期间用户已发起新的 Start/Stop，绝不越权递增 epoch 或把新状态覆写为 Idle。
        int epochBefore = _modeRequestEpoch;
        if (!await _pipeline.StopIfSourceMatchesAsync(failingSource, failedWriterGen))
            return;
        if (_modeRequestEpoch != epochBefore)
            return;
        StatusText = $"⚠ {msg}";
        SetPipelineMode(MonitorEnabled ? PipelineUiMode.StandaloneMonitor : PipelineUiMode.Idle);
        if (!MonitorEnabled)
            PeakMonitor.SetRunningMic(null);
    }

    // 仅在启动后的首次刷新尝试一次自动启动管线
    private bool _autoStartAttempted;

    private void WaveformTimer_Tick(object? sender, EventArgs e)
    {
        // ★ 列表已按进程名去重（一条=一个 app，用根进程 PID）。但出声的常是子进程，
        //   故按"进程名"查 PeakMonitor 的按名聚合峰值表（同名所有出声 PID 的最大值）来显示音量。
        foreach (var p in Processes)
        {
            if (PeakMonitor.ProcessPeaksByName.TryGetValue(p.Name, out var peak))
                p.PeakLevel = peak;
            else
                p.PeakLevel = 0f;
        }

        foreach (var m in MicDevices)
        {
            if (PeakMonitor.MicPeaks.TryGetValue(m.Id, out var peak))
                m.PeakLevel = peak;
        }

        // ★ 双缓冲：填充另一个数组并交换引用，触发重绘但不分配
        var buf = _waveformBuffers[_waveformBufferIndex];
        WaveformAnalyzer.GetSnapshot(buf);
        WaveformData = buf;
        _waveformBufferIndex ^= 1;

        // 输出峰值 dBFS 文本（供 UI 显示，便于精确调音）
        float pk = WaveformAnalyzer.GetLatestPeak();
        OutputPeakText = pk <= 0.0001f ? "−∞ dB" : $"{20f * MathF.Log10(pk):0.0} dB";

        // 频谱：仅在频谱模式下计算（双缓冲，避免每帧分配）
        if (ShowSpectrum)
        {
            var sbuf = _spectrumBuffers[_spectrumBufferIndex];
            VoicePipe.Audio.SpectrumAnalyzer.GetSpectrum(sbuf);
            SpectrumData = sbuf;
            _spectrumBufferIndex ^= 1;
        }

        // 分离用户意图与运行健康状态：仅当降噪引擎确实永久失败（非 Warming/Rebuilding）时给出状态提示，
        // 绝不把用户持久化偏好 NoiseGateEnabled 误改写回 false。
        if (NoiseGateEnabled && _pipeline.DenoiseHasFailed)
        {
            if (!_denoiseFailureNotified)
            {
                _denoiseFailureNotified = true;
                StatusText = Application.Current?.TryFindResource("StrDenoiseFailedStatus") as string
                             ?? "⚠ Denoise engine unavailable (bypassed safely)";
                Serilog.Log.Warning("MainViewModel: 降噪引擎不可用（保持用户开关偏好，仅旁路原声）");
            }
        }
        else if (_pipeline.DenoiseAvailable || !NoiseGateEnabled)
        {
            _denoiseFailureNotified = false;
        }
    }

    /// <summary>
    /// 窗口聚焦/失焦时调节可视化刷新率：失焦（如挂后台打游戏）时降帧省 CPU，
    /// 但波形仍在动（不冻结）。聚焦时恢复满帧。
    /// </summary>
    public void SetWindowFocused(bool focused)
    {
        if (focused)
        {
            _waveformTimer.Interval = TimeSpan.FromMilliseconds(50);  // 20fps
            _refreshTimer.Interval  = TimeSpan.FromSeconds(2);
            PeakMonitor.PollIntervalMs = 67;                           // 15fps
        }
        else
        {
            // ★ 失焦时大幅降帧省 CPU+GPU。用户看不到画面，没必要 15fps 重绘波形/频谱/音量条。
            //   500ms（2fps）只够音量条不卡死，波形近似静止——切回来时立刻恢复 20fps。
            _waveformTimer.Interval = TimeSpan.FromMilliseconds(500); // 2fps
            _refreshTimer.Interval  = TimeSpan.FromSeconds(5);        // 后台时进程列表刷新放慢
            PeakMonitor.PollIntervalMs = 200;                          // 5fps
        }
    }

    /// <summary>
    /// 所有重量级 COM 枚举操作在后台线程执行，只把结果带回 UI 线程更新集合。
    /// 彻底消除每 2 秒的 UI 冻结。
    /// </summary>
    private async Task RefreshAllAsync()
    {
        // ★ 重入守卫：2s 内未完成又触发时跳过，避免并发修改 Processes/MicDevices 集合
        if (_refreshing) return;
        _refreshing = true;
        try
        {
        // ★ 在后台线程执行所有 COM / 注册表元数据枚举
        var (processList, micList, cableAvail, renderList, aecRenderList) = await Task.Run(() =>
        {
            var procs = ProcessEnumerator.GetActiveAudioProcesses();
            var mics = MicCapturer.GetAvailableMics();
            var cable = VirtualMicWriter.IsCableInputAvailable();
            var renders = MonitorOutput.GetAvailableRenderDevices();
            var aecRenders = renders
                .Where(d => !SystemRenderReferenceManager.IsExcludedEndpoint(
                    d.Name, EndpointMetadataReader.GetRenderEndpointMetadata(d.Id)))
                .ToList();
            return (procs, mics, cable, renders, aecRenders);
        });

        ApplyRefreshResults(processList, micList, cableAvail, renderList, aecRenderList);
        }
        finally { _refreshing = false; }
    }

    internal void ApplyRefreshResults(
        List<ProcessInfo> processList,
        List<MicInfo> micList,
        bool cableAvail,
        List<RenderDeviceInfo> renderList,
        List<RenderDeviceInfo>? aecRenderList = null)
    {
        aecRenderList ??= renderList
            .Where(d => !SystemRenderReferenceManager.IsExcludedEndpointName(d.Name))
            .ToList();

        // ★ 回到 UI 线程更新 ObservableCollection
        IsCableAvailable = cableAvail;

        string defaultDeviceLabel = Application.Current?.TryFindResource("StrMonitorDefaultDevice") as string ?? "System default";
        string offlineSuffix = Application.Current?.TryFindResource("StrDeviceOfflineSuffix") as string ?? " (Offline)";
        string savedDeviceFallback = Application.Current?.TryFindResource("StrSavedDeviceFallback") as string ?? "Saved device";

        // 进程列表差异更新：若混音中的目标 App 已退出，立即停止/转直通，绝不自动切换到无关进程导致隐私泄音！
        var currentProcess = SelectedProcess;
        bool activeMixedProcessExited = IsRunning && currentProcess != null &&
                                        !processList.Any(l => l.Pid == currentProcess.Pid);

        bool prevSuppress = _suppressSelectionSideEffects;
        _suppressSelectionSideEffects = true;
        try
        {
            var procToRemove = Processes.Where(p => !processList.Any(l => l.Pid == p.Pid)).ToList();
            foreach (var r in procToRemove) Processes.Remove(r);
            foreach (var l in processList)
            {
                if (!Processes.Any(p => p.Pid == l.Pid))
                    Processes.Add(new AudioProcessItem { Pid = l.Pid, Name = l.Name, IconPath = l.IconPath });
            }

            if (activeMixedProcessExited)
            {
                SelectedProcess = null;
            }
            else if (SelectedProcess == null && !IsRunning)
            {
                SelectedProcess = Processes.FirstOrDefault(p => p.Name.Equals(_settings.LastAppProcessName, StringComparison.OrdinalIgnoreCase))
                                  ?? Processes.FirstOrDefault();
            }

            // 麦克风列表差异更新：运行/直通/监听中对当前选中麦保留离线占位，避免 USB 麦瞬断被 2s 刷新劫持到摄像头麦并打断 10×2s 自动重连。
            string? pinnedMicId = (SelectedMic != null && (IsRunning || _isMicPassthroughActive || MonitorEnabled))
                ? SelectedMic.Id
                : null;
            var micToRemove = MicDevices
                .Where(m => !micList.Any(l => l.Id == m.Id) &&
                            !string.Equals(m.Id, pinnedMicId, StringComparison.Ordinal))
                .ToList();
            foreach (var r in micToRemove) MicDevices.Remove(r);

            foreach (var m in MicDevices)
            {
                var online = micList.FirstOrDefault(l => l.Id == m.Id);
                if (online != null)
                {
                    m.BaseName = online.Name;
                    if (m.Name != online.Name) m.Name = online.Name;
                }
                else
                {
                    string baseName = string.IsNullOrEmpty(m.BaseName) ? m.Name : m.BaseName;
                    m.BaseName = baseName;
                    string display = baseName + offlineSuffix;
                    if (m.Name != display) m.Name = display;
                }
            }
            foreach (var l in micList)
            {
                if (!MicDevices.Any(m => m.Id == l.Id))
                    MicDevices.Add(new MicDeviceItem { Id = l.Id, Name = l.Name, BaseName = l.Name });
            }
            if (SelectedMic == null)
                SelectedMic = MicDevices.FirstOrDefault(m => m.Id == _settings.LastMicDeviceId) ?? MicDevices.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionSideEffects = prevSuppress;
        }

        if (activeMixedProcessExited)
        {
            Serilog.Log.Warning("RefreshAllAsync: 正在混音的目标进程 '{Name}' (PID {Pid}) 已退出，停止 App 混音而不自动切换无关进程",
                currentProcess!.Name, currentProcess.Pid);
            _ = StopPipelineCommand.ExecuteAsync(null);
        }

        // 监听输出设备列表 + AEC 参考设备列表（分离维护，首项固定“系统默认”且切语言即刻刷新，离线后缀基于 BaseName 永不叠加）。
        string savedMonitorId = _settings.MonitorDeviceId ?? "";
        string savedAecRefId = _settings.AecReferenceDeviceId ?? "";
        ReconcileRenderDeviceCollection(MonitorDevices, renderList, new[] { savedMonitorId }, defaultDeviceLabel, offlineSuffix, savedDeviceFallback);
        ReconcileRenderDeviceCollection(AecReferenceDevices, aecRenderList, new[] { savedAecRefId }, defaultDeviceLabel, offlineSuffix, savedDeviceFallback);

        if (MonitorEnabled && string.IsNullOrEmpty(savedMonitorId))
            _pipeline.RefreshMonitorDefaultDevice();

        bool prevLoading = _settingsLoading;
        _settingsLoading = true;
        try
        {
            if (SelectedMonitorDevice == null || !MonitorDevices.Contains(SelectedMonitorDevice))
                SelectedMonitorDevice = MonitorDevices.FirstOrDefault(d => d.Id == savedMonitorId)
                                        ?? MonitorDevices.FirstOrDefault();
            if (SelectedAecReferenceDevice == null || !AecReferenceDevices.Contains(SelectedAecReferenceDevice))
                SelectedAecReferenceDevice = AecReferenceDevices.FirstOrDefault(d => d.Id == savedAecRefId)
                                             ?? AecReferenceDevices.FirstOrDefault();
        }
        finally { _settingsLoading = prevLoading; }

        // These are actual pipeline health signals, separate from the user's enabled intent.
        EchoCancellationStatus = _pipeline.EchoCancellationStatus;
        EchoCancellationBackend = _pipeline.EchoCancellationBackend;

        bool autoStarted = TryAutoStartPipeline();

        // 若持久化开启了本地监听且未由 AutoStart 启动完整管线，在首轮选定麦克风后自动拉起独立监听（杜绝重启后“假开启”）。
        if (!autoStarted && !_initialStandaloneMonitorAttempted && MonitorEnabled &&
            !_pipeline.IsWriterActive && _pipelineMode == PipelineUiMode.Idle && SelectedMic != null)
        {
            _initialStandaloneMonitorAttempted = true;
            if (!Audio.MicCapturer.IsLoopbackDeviceId(SelectedMic.Id))
            {
                SetPipelineMode(PipelineUiMode.StandaloneMonitor);
                _ = _pipeline.EnsureMonitorRunningAsync(SelectedMic.Id);
            }
        }
    }

    private static void ReconcileRenderDeviceCollection(
        ObservableCollection<MonitorDeviceItem> collection,
        List<RenderDeviceInfo> onlineList,
        string[] pinnedIds,
        string defaultLabel,
        string offlineSuffix,
        string savedDeviceFallback)
    {
        if (collection.Count == 0 || collection[0].Id != "")
        {
            collection.Insert(0, new MonitorDeviceItem
            {
                Id = "",
                Name = defaultLabel,
                BaseName = defaultLabel
            });
        }
        else
        {
            collection[0].BaseName = defaultLabel;
            if (collection[0].Name != defaultLabel)
                collection[0].Name = defaultLabel;
        }

        var toRemove = collection
            .Where(d => d.Id != "" && !onlineList.Any(l => l.Id == d.Id) && !pinnedIds.Contains(d.Id))
            .ToList();
        foreach (var r in toRemove) collection.Remove(r);

        foreach (var d in collection)
        {
            if (d.Id == "") continue;
            var online = onlineList.FirstOrDefault(l => l.Id == d.Id);
            if (online != null)
            {
                d.BaseName = online.Name;
                if (d.Name != online.Name) d.Name = online.Name;
            }
            else
            {
                string baseName = string.IsNullOrEmpty(d.BaseName) ? savedDeviceFallback : d.BaseName;
                d.BaseName = baseName;
                string display = baseName + offlineSuffix;
                if (d.Name != display) d.Name = display;
            }
        }

        foreach (var l in onlineList)
        {
            if (!collection.Any(d => d.Id == l.Id))
                collection.Add(new MonitorDeviceItem { Id = l.Id, Name = l.Name, BaseName = l.Name });
        }

        foreach (string pinnedId in pinnedIds)
        {
            if (!string.IsNullOrEmpty(pinnedId) && !collection.Any(d => d.Id == pinnedId))
            {
                collection.Add(new MonitorDeviceItem
                {
                    Id = pinnedId,
                    BaseName = savedDeviceFallback,
                    Name = savedDeviceFallback + offlineSuffix
                });
            }
        }
    }

    /// <summary>界面语言切换后即时刷新设备列表中的“系统默认”项和离线后缀，避免等待 2s 轮询或后缀叠加。</summary>
    public void OnLanguageChanged()
    {
        string defaultDeviceLabel = Application.Current?.TryFindResource("StrMonitorDefaultDevice") as string ?? "System default";
        string offlineSuffix = Application.Current?.TryFindResource("StrDeviceOfflineSuffix") as string ?? " (Offline)";
        string savedDeviceFallback = Application.Current?.TryFindResource("StrSavedDeviceFallback") as string ?? "Saved device";

        RefreshCollectionLanguageLabels(MonitorDevices, defaultDeviceLabel, offlineSuffix, savedDeviceFallback);
        RefreshCollectionLanguageLabels(AecReferenceDevices, defaultDeviceLabel, offlineSuffix, savedDeviceFallback);
        foreach (var m in MicDevices)
        {
            if (!string.IsNullOrEmpty(m.BaseName) && m.Name != m.BaseName)
                m.Name = m.BaseName + offlineSuffix;
        }
    }

    private static void RefreshCollectionLanguageLabels(
        ObservableCollection<MonitorDeviceItem> collection,
        string defaultLabel,
        string offlineSuffix,
        string savedDeviceFallback)
    {
        foreach (var d in collection)
        {
            if (d.Id == "")
            {
                d.BaseName = defaultLabel;
                d.Name = defaultLabel;
            }
            else if (!string.IsNullOrEmpty(d.BaseName) && d.Name != d.BaseName)
            {
                bool isFallback = string.Equals(d.BaseName, "Saved device", StringComparison.Ordinal) ||
                                  string.Equals(d.BaseName, "已保存设备", StringComparison.Ordinal) ||
                                  string.Equals(d.BaseName, "已儲存裝置", StringComparison.Ordinal) ||
                                  string.Equals(d.BaseName, "保存済みデバイス", StringComparison.Ordinal) ||
                                  string.Equals(d.BaseName, "저장된 장치", StringComparison.Ordinal);
                if (isFallback) d.BaseName = savedDeviceFallback;
                d.Name = d.BaseName + offlineSuffix;
            }
        }
    }

    /// <summary>
    /// 启动时根据 AutoStartPipeline 自动接上次的源+麦克风并开始混音。只尝试一次。(Req 5.4-5.8)
    /// 关闭时（默认）不做任何事，也不显示任何缺失提示。
    /// </summary>
    private bool TryAutoStartPipeline()
    {
        if (_autoStartAttempted) return false;
        if (!_settings.AutoStartPipeline) return false; // Req 5.8：关闭时静默
        // ★ 决定恢复到哪种状态：
        //   LastWasRunning=true   → 完整恢复混音（StartPipeline）
        //   LastWasMicPassthrough=true → 恢复到麦克风直通
        //   都为 false             → 用户上次完全停止过，本次保持 Idle，不自启
        bool resumeFull = _settings.LastWasRunning;
        bool resumePassthrough = _settings.LastWasMicPassthrough;
        if (!resumeFull && !resumePassthrough)
        {
            _autoStartAttempted = true;
            return false;
        }
        _autoStartAttempted = true;

        // 按上次记录匹配源/麦克风
        var proc = Processes.FirstOrDefault(p =>
            p.Name.Equals(_settings.LastAppProcessName, StringComparison.OrdinalIgnoreCase));
        var mic = MicDevices.FirstOrDefault(m => m.Id == _settings.LastMicDeviceId);

        if (proc == null)
        {
            // ★ 上次的音频源未找到（常见于强制重启后应用还没打开）
            Serilog.Log.Information(
                "TryAutoStartPipeline: 上次的音频源 '{Name}' 未找到", _settings.LastAppProcessName);

            if (mic != null)
            {
                SelectedMic = mic;
                // ★ 进程找不到时，不管上次是完整运行还是直通，都直接恢复麦克风直通
                // 麦克风直通不依赖音频源进程，能开就开，比干等着 Idle 体验好
                Serilog.Log.Information("TryAutoStartPipeline: 恢复麦克风直通（无音频源）");
                _ = RestorePassthroughWithoutSourceAsync(mic.Id);
                return true;
            }
            return false;
        }
        if (mic == null)
        {
            // Req 5.7：上次的麦克风不可用
            StatusText = Application.Current?.TryFindResource("StrAutoStartNoMic") as string
                         ?? "Last microphone not found — pipeline not started";
            return false;
        }

        // Req 5.5：两者都可用 → 自动启动
        SelectedProcess = proc;
        SelectedMic = mic;

        // 异步启动，启动完成后若是直通模式则直接走直通入口
        _ = ResumeAsync(resumePassthrough);
        return true;
    }

    /// <summary>
    /// 启动管线后按上次的状态决定是否切到直通：
    /// resumePassthrough=true → 直接走直通入口（不经过完整混音，防止启动瞬间泄露 App 音频）
    /// resumePassthrough=false → 正常完整运行
    /// </summary>
    private async Task ResumeAsync(bool resumePassthrough)
    {
        if (resumePassthrough && SelectedMic != null)
        {
            await RestorePassthroughWithoutSourceAsync(SelectedMic.Id);
            if (SelectedProcess != null)
                _pipeline.ResumeLoopbackForAec(SelectedProcess.Pid);
            return;
        }
        await StartPipelineCommand.ExecuteAsync(null);
    }

    private async Task RestorePassthroughWithoutSourceAsync(string micId)
    {
        if (!IsCableAvailable) return;
        if (Audio.MicCapturer.IsLoopbackDeviceId(micId))
        {
            Serilog.Log.Warning("TryAutoStartPipeline: 拒绝回环设备作为直通麦克风 {Id}", micId);
            return;
        }
        int requestEpoch = ++_modeRequestEpoch;
        bool setRunningMic = false;
        try
        {
            PeakMonitor.SetRunningMic(micId);
            setRunningMic = true;
            await _pipeline.StartMicPassthroughAsync(micId);
            if (requestEpoch != _modeRequestEpoch || !_pipeline.IsWriterActive)
            {
                if (requestEpoch == _modeRequestEpoch && !MonitorEnabled && !_pipeline.IsWriterActive)
                    PeakMonitor.SetRunningMic(null);
                return;
            }
            SetPipelineMode(PipelineUiMode.MicPassthrough);
            StatusText = "🎤 麦克风直通中";
            Serilog.Log.Information("TryAutoStartPipeline: 麦克风直通恢复成功");
        }
        catch (Exception ex)
        {
            if (setRunningMic && requestEpoch == _modeRequestEpoch && !MonitorEnabled && !_pipeline.IsWriterActive)
                PeakMonitor.SetRunningMic(null);
            Serilog.Log.Error(ex, "TryAutoStartPipeline: 恢复麦克风直通失败");
        }
    }

    [RelayCommand]
    private async Task StartPipeline()
    {
        Serilog.Log.Information("StartPipeline: 开始 Process={Proc} Mic={Mic} Cable={Cable}",
            SelectedProcess?.Name ?? "(null)", SelectedMic?.Name ?? "(null)", IsCableAvailable);

        if (SelectedProcess == null)
        {
            StatusText = Application.Current?.TryFindResource("StrNoSource") as string ?? "Please select an app source";
            Serilog.Log.Warning("StartPipeline: 未选择音频源，已阻止启动");
            return;
        }
        if (SelectedMic == null)
        {
            StatusText = Application.Current?.TryFindResource("StrNoSource") as string ?? "Please select a microphone";
            Serilog.Log.Warning("StartPipeline: 未选择麦克风，已阻止启动");
            return;
        }
        if (!IsCableAvailable)
        {
            Serilog.Log.Warning("StartPipeline: VB-Cable 不可用，尝试引导修复");
            await RepairVbCableAsync();
            return;
        }
        // ★ 兜底防反馈环路：拒绝把 VB-Cable 回环录音端（CABLE Output 等）当麦克风启动。
        // 正常情况下这些设备已被麦克风列表过滤，此处防设置残留/异常恢复的回环 ID。
        if (Audio.MicCapturer.IsLoopbackDeviceId(SelectedMic.Id))
        {
            StatusText = "⚠ 不能选择 CABLE Output 作为麦克风（会产生回音）";
            Serilog.Log.Warning("StartPipeline: 拒绝回环设备作为麦克风 {Id}", SelectedMic.Id);
            return;
        }
        // ★ 拒绝把 VoicePipe 自身（含多开实例）当音频源：会形成 混音→CABLE→采集→再混音 的回环。
        //   列表里保留 VoicePipe 便于对比音量，但选它启动时在此拦截 + 提示。
        if (SelectedProcess.Name.Equals("VoicePipe", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "⚠ 不能选择 VoicePipe 自己作为音频源（会产生回音）";
            Serilog.Log.Warning("StartPipeline: 拒绝 VoicePipe 自身作为音频源 PID={Pid}", SelectedProcess.Pid);
            return;
        }

        try
        {
            int requestEpoch = ++_modeRequestEpoch;
            StatusText = "Starting...";
            _pipeline.AppGain = AppGain;
            _pipeline.MicGain = MicGain;
            await _pipeline.StartAsync(SelectedProcess.Pid, SelectedMic.Id);
            if (requestEpoch != _modeRequestEpoch || !_pipeline.IsMixingActive) return;
            SetPipelineMode(PipelineUiMode.Mixing);
            StatusText = $"Running: {SelectedProcess.Name} + Mic";
            Serilog.Log.Information("管线启动: 源={Source}(PID {Pid}) 麦克风={Mic} App增益={AppGain:P0} 麦增益={MicGain:P0} 降噪={Denoise}",
                SelectedProcess.Name, SelectedProcess.Pid, SelectedMic.Name, AppGain, MicGain,
                _pipeline.NoiseGateEnabled ? "开" : "关");

            // ★ 运行中的麦克风已被 MicCapturer 占用，meter 已唤醒，无需再开静默监听
            PeakMonitor.SetRunningMic(SelectedMic.Id);

            _settings.LastAppProcessName = SelectedProcess.Name;
            _settings.LastAppPid = SelectedProcess.Pid;
            _settings.LastMicDeviceId = SelectedMic.Id;
            _settings.AppGain = AppGain;
            _settings.MicGain = MicGain;
            _settings.LastWasRunning = true; // ★ 标记当前在跑，下次启动可恢复
            _settings.LastWasMicPassthrough = false; // ★ 完整运行模式，清掉直通标记
            _settings.Save();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Pipeline start failed\n{Stack}", ex.StackTrace);
            StatusText = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task StopPipeline()
    {
        int stopEpoch = ++_modeRequestEpoch;
        _settings.LastWasRunning = false;
        _settings.LastWasMicPassthrough = MicPassthrough;
        PersistSettings();

        if (MicPassthrough)
        {
            _pipeline.StopAppOnly();
            SetPipelineMode(PipelineUiMode.MicPassthrough);
            StatusText = "🎤 麦克风直通中";
            Serilog.Log.Information("管线停止 App 音频，保留麦克风直通");

            string? micId = SelectedMic?.Id;
            if (!string.IsNullOrEmpty(micId) && Audio.MicCapturer.IsLoopbackDeviceId(micId))
                micId = null;
            bool ready = await _pipeline.EnsurePassthroughReadyAsync(micId);
            if (stopEpoch != _modeRequestEpoch) return;
            if (!ready)
            {
                SetPipelineMode(MonitorEnabled ? PipelineUiMode.StandaloneMonitor : PipelineUiMode.Idle);
                StatusText = "Stopped";
                if (!MonitorEnabled)
                    PeakMonitor.SetRunningMic(null);
            }
        }
        else
        {
            await _pipeline.StopAsync();
            if (stopEpoch != _modeRequestEpoch) return;
            SetPipelineMode(MonitorEnabled ? PipelineUiMode.StandaloneMonitor : PipelineUiMode.Idle);
            StatusText = "Stopped";
            if (!MonitorEnabled)
                PeakMonitor.SetRunningMic(null);
            Serilog.Log.Information("管线已完全停止");
        }
    }

    partial void OnMicPassthroughChanged(bool value)
    {
        _settings.MicPassthrough = value;
        PersistSettings();

        // 仅在当前确实处于互斥的 MicPassthrough 模式时才停掉直通，绝不误停 Mixing 模式。
        if (!value && _pipelineMode == PipelineUiMode.MicPassthrough)
        {
            _ = StopPassthroughAsync();
        }
    }

    private async Task StopPassthroughAsync()
    {
        if (_pipelineMode != PipelineUiMode.MicPassthrough) return;
        int stopEpoch = ++_modeRequestEpoch;
        await _pipeline.StopAsync();
        if (stopEpoch != _modeRequestEpoch) return;
        if (_pipelineMode == PipelineUiMode.MicPassthrough)
        {
            SetPipelineMode(MonitorEnabled ? PipelineUiMode.StandaloneMonitor : PipelineUiMode.Idle);
            StatusText = "Stopped";
            if (!MonitorEnabled)
                PeakMonitor.SetRunningMic(null);
        }
        _settings.LastWasMicPassthrough = false;
        PersistSettings();
    }

    /// <summary>
    /// 异步切换混音管线启停并返回最终 IsRunning 状态（供全局热键准确播报切换结果）。(Req 2.7, 2.8)
    /// </summary>
    public async Task<bool> TogglePipelineAsync()
    {
        if (IsRunning)
            await StopPipelineCommand.ExecuteAsync(null);
        else
            await StartPipelineCommand.ExecuteAsync(null);
        return IsRunning;
    }

    /// <summary>
    /// 切换混音管线启停（供全局热键和 UI 共用，操作同一 IsRunning 状态）。(Req 2.7, 2.8)
    /// 停止时走 StopPipeline，启动时走 StartPipeline。
    /// </summary>
    public void TogglePipeline()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null)
            dispatcher.Invoke(() => { _ = TogglePipelineAsync(); });
        else
            _ = TogglePipelineAsync();
    }

    /// <summary>
    /// 切换麦克风静音（供全局热键和 UI 共用）。仅作用于 Mic_Path，App 音频不受影响。(Req 2.6)
    /// </summary>
    public void ToggleMicMute()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null)
            dispatcher.Invoke(() => IsMicMuted = !IsMicMuted);
        else
            IsMicMuted = !IsMicMuted;
    }

    partial void OnIsMicMutedChanged(bool value)
    {
        _pipeline.MicMuted = value;
        Serilog.Log.Information("麦克风静音: {State}", value ? "开" : "关");
        // 状态栏反馈：静音时提示，取消静音时按当前模式恢复（含直通态）
        if (value)
            StatusText = Application.Current?.TryFindResource("StrMicMuted") as string ?? "Mic muted";
        else if (IsRunning)
            StatusText = $"Running: {SelectedProcess?.Name} + Mic";
        else if (_isMicPassthroughActive)
            StatusText = "🎤 麦克风直通中";
        else
            StatusText = "Ready";
    }

    // ════════════ 内嵌设置面板 ════════════

    /// <summary>由 MainWindow 注入热键/自启服务并加载设置初值。</summary>
    public void InitSettings(HotkeyManager hotkeys, AutoStartService autoStart)
    {
        _hotkeyManager = hotkeys;
        _autoStartService = autoStart;

        bool prevLoading = _settingsLoading;
        _settingsLoading = true;
        try
        {
            MinimizeToTray = _settings.MinimizeToTray;
            NoiseGateEnabled = _settings.NoiseGateEnabled;
            NoiseGateThreshold = _settings.NoiseGateThreshold;
            DenoiseStrength = _settings.DenoiseStrength;
            EchoCancellationEnabled = _settings.EchoCancellationEnabled;
            AllowAggregateAecReference = _settings.AllowAggregateAecReference;
            MonitorEnabled = _settings.MonitorEnabled;
            MonitorApp = _settings.MonitorApp;
            MonitorMic = _settings.MonitorMic;
            MonitorGain = _settings.MonitorGain;
            try { AutoStartBoot = _autoStartService.IsEnabled(); } catch { AutoStartBoot = _settings.AutoStartBoot; }
            _settings.AutoStartBoot = AutoStartBoot;
            AutoStartPipelineSetting = _settings.AutoStartPipeline;
            StartMinimized = _settings.StartMinimized;
            AutoCheckUpdate = _settings.AutoCheckUpdate;
            // ★ 加载代理设置并应用到 UpdateService（异常安全降级）
            ProxyMode = _settings.ProxyMode;
            ProxyHttpAddr = _settings.ProxyHttpAddr;
            ProxySocksAddr = _settings.ProxySocksAddr;
            ProxyUrlPrefix = _settings.ProxyUrlPrefix;
            try { _updateService.ApplyProxySettings(_settings.ProxyMode, ProxyAddress); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "InitSettings: 应用下载代理设置失败，已降级直连"); }
            // ★ 通知所有派生属性（_settingsLoading=true 时 OnProxyModeChanged 被跳过，这里手动通知）
            OnPropertyChanged(nameof(HasProxy));
            OnPropertyChanged(nameof(IsProxyHttp));
            OnPropertyChanged(nameof(IsProxySocks5));
            OnPropertyChanged(nameof(IsProxyUrlPrefix));
            OnPropertyChanged(nameof(ProxyAddress));
            MuteHotkey = _settings.MuteHotkey;
            PipelineHotkey = _settings.PipelineHotkey;
        }
        finally
        {
            _settingsLoading = prevLoading;
        }

        // ★ 启动时自动检查更新（开关开启时，延迟 5 秒后台静默检查；
        //    silent 模式：没新版或网络失败都不打扰用户，只在有新版时弹询问；
        //    国内网络不稳时立即检查会卡 UI 几秒后弹失败提示，体验差）
        if (_settings.AutoCheckUpdate)
            _ = Task.Run(async () =>
            {
                await Task.Delay(5000);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null)
                    await dispatcher.InvokeAsync(() => CheckUpdateSilent());
            });
    }

    private void PersistSettings()
    {
        if (_settingsLoading) return;
        _settingsSaveTimer?.Stop();
        _settingsSavePending = false;
        _settings.Save();
    }

    /// <summary>高频滑块拖动去抖存盘（250 ms），退出时强制刷盘，避免 UI 线程频繁同步写文件。</summary>
    private void PersistSettingsDebounced()
    {
        if (_settingsLoading) return;
        _settingsSavePending = true;
        if (_settingsSaveTimer != null)
        {
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        }
        else
        {
            _settingsSavePending = false;
            _settings.Save();
        }
    }

    private void FlushPendingSettingsSave()
    {
        _settingsSaveTimer?.Stop();
        if (!_settingsSavePending) return;
        _settingsSavePending = false;
        _settings.Save();
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        _settings.MinimizeToTray = value;
        PersistSettings();
    }

    partial void OnNoiseGateEnabledChanged(bool value)
    {
        _pipeline.NoiseGateEnabled = value; // 即时应用（仅 Mic_Path）
        _settings.NoiseGateEnabled = value;
        if (!_settingsLoading) Serilog.Log.Information("降噪: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnNoiseGateThresholdChanged(float value)
    {
        _pipeline.NoiseGateThreshold = value;
        _settings.NoiseGateThreshold = value;
        PersistSettingsDebounced();
    }

    partial void OnDenoiseStrengthChanged(float value)
    {
        float normalized = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : DeepFilterNetFrameProcessor.DefaultStrength;
        // 与界面 {0:P0} 语义一致：小于 0.5% 显示为 0%，同步按 0 旁路处理。
        if (normalized < MicrophoneFrameProcessor.NativeDenoiseBypassThreshold) normalized = 0f;
        _pipeline.DenoiseStrength = normalized;
        _settings.DenoiseStrength = normalized;
        PersistSettingsDebounced();
    }

    partial void OnEchoCancellationEnabledChanged(bool value)
    {
        _pipeline.EchoCancellationEnabled = value;
        _settings.EchoCancellationEnabled = value;
        if (!_settingsLoading) Serilog.Log.Information("消除扬声器回声: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnSelectedAecReferenceDeviceChanged(MonitorDeviceItem? value)
    {
        if (value == null) return;
        _pipeline.AecReferenceDeviceId = value.Id;
        if (_settingsLoading) return;
        _settings.AecReferenceDeviceId = value.Id;
        Serilog.Log.Information("AEC reference render device: {Name}", string.IsNullOrEmpty(value.Id) ? "system default" : value.Name);
        PersistSettings();
    }

    partial void OnAllowAggregateAecReferenceChanged(bool value)
    {
        _pipeline.AllowAggregateAecReference = value;
        _settings.AllowAggregateAecReference = value;
        if (!_settingsLoading) Serilog.Log.Warning("Aggregate AEC reference: {State}; it can include unrelated playback routes", value ? "enabled" : "disabled");
        PersistSettings();
    }

    partial void OnMonitorEnabledChanged(bool value)
    {
        _pipeline.MonitorEnabled = value; // 即时启停监听输出链
        _settings.MonitorEnabled = value;
        if (!_settingsLoading) Serilog.Log.Information("本地监听: {State}", value ? "开" : "关");
        PersistSettings();

        // ★ 方案 A：完全停止混音后单独开/关监听也要工作
        //   开：确保 mic 在采 + 监听链启动（VB-Cable 停了就自驱动混音引擎）
        //   关：若 VB-Cable 没在跑，释放为监听单独拉起的 mic + 清波形
        if (_settingsLoading) return;
        _initialStandaloneMonitorAttempted = true;
        // 监听恢复与管线启停必须通过 PipelineManager 的同一生命周期 gate，
        // 防止启动时并发创建两条 MicCapturer。异步 fire-and-forget 不阻塞 UI。
        if (value)
        {
            string micId = SelectedMic?.Id ?? "";
            if (!string.IsNullOrEmpty(micId) && Audio.MicCapturer.IsLoopbackDeviceId(micId))
            {
                StatusText = "⚠ 不能选择 CABLE Output 作为麦克风（会产生回音）";
                Serilog.Log.Warning("OnMonitorEnabledChanged: 拒绝回环设备作为监听麦克风 {Id}", micId);
                return;
            }
            if (_pipelineMode == PipelineUiMode.Idle)
                SetPipelineMode(PipelineUiMode.StandaloneMonitor);
            _ = _pipeline.EnsureMonitorRunningAsync(micId);
        }
        else
        {
            if (_pipelineMode == PipelineUiMode.StandaloneMonitor)
                SetPipelineMode(PipelineUiMode.Idle);
            _ = _pipeline.StopMonitorStandaloneAsync();
        }
    }

    partial void OnMonitorAppChanged(bool value)
    {
        _pipeline.MonitorApp = value;
        _settings.MonitorApp = value;
        if (!_settingsLoading) Serilog.Log.Information("监听 App 音频: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnMonitorMicChanged(bool value)
    {
        _pipeline.MonitorMic = value;
        _settings.MonitorMic = value;
        if (!_settingsLoading) Serilog.Log.Information("监听麦克风: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnSelectedMonitorDeviceChanged(MonitorDeviceItem? value)
    {
        if (value == null) return;
        _pipeline.MonitorDeviceId = value.Id; // 空=系统默认；运行中改会即时切设备
        if (_settingsLoading) return;
        _settings.MonitorDeviceId = value.Id;
        Serilog.Log.Information("监听输出设备: {Name}", string.IsNullOrEmpty(value.Id) ? "系统默认" : value.Name);
        PersistSettings();
    }

    partial void OnMonitorGainChanged(float value)
    {
        _pipeline.MonitorGain = value; // 即时应用（仅监听信号，不影响 VB-Cable）
        _settings.MonitorGain = value;
        PersistSettingsDebounced();
    }

    partial void OnAutoStartBootChanged(bool value)
    {
        try { _autoStartService?.SetEnabled(value); } catch { }
        _settings.AutoStartBoot = value;
        if (!_settingsLoading) Serilog.Log.Information("开机自启: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnAutoStartPipelineSettingChanged(bool value)
    {
        _settings.AutoStartPipeline = value;
        if (!_settingsLoading) Serilog.Log.Information("自动启动管线: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnStartMinimizedChanged(bool value)
    {
        _settings.StartMinimized = value;
        if (!_settingsLoading) Serilog.Log.Information("开机静默到托盘: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnAutoCheckUpdateChanged(bool value)
    {
        _settings.AutoCheckUpdate = value;
        if (!_settingsLoading) Serilog.Log.Information("启动自动检查更新: {State}", value ? "开" : "关");
        PersistSettings();
    }

    partial void OnProxyModeChanged(string value)
    {
        if (_settingsLoading) return;
        if (string.Equals(_settings.ProxyMode, value, StringComparison.OrdinalIgnoreCase)) return;
        _settings.ProxyMode = value;
        // ★ 切换模式时用新模式的地址更新 UpdateService
        string addr = value switch
        {
            "http" => ProxyHttpAddr,
            "socks5" => ProxySocksAddr,
            "urlprefix" => ProxyUrlPrefix,
            _ => ""
        };
        try { _updateService.ApplyProxySettings(value, addr); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "OnProxyModeChanged: 应用代理失败，已降级直连"); }
        Serilog.Log.Information("下载代理模式: {Mode}", value);
        // 通知所有派生属性（包括 ProxyAddress，让输入框显示新模式的地址）
        OnPropertyChanged(nameof(HasProxy));
        OnPropertyChanged(nameof(IsProxyHttp));
        OnPropertyChanged(nameof(IsProxySocks5));
        OnPropertyChanged(nameof(IsProxyUrlPrefix));
        OnPropertyChanged(nameof(ProxyAddress));
        PersistSettings();
    }

    // ★ OnProxyAddressChanged 不存在了（ProxyAddress 是手写属性，不走 ObservableProperty）
    // 保存按钮处理

    [RelayCommand]
    private void SaveProxy()
    {
        // ★ 按当前模式存到对应字段 + 更新 UpdateService
        string addr = ProxyAddress;
        switch (ProxyMode)
        {
            case "http": _settings.ProxyHttpAddr = addr; break;
            case "socks5": _settings.ProxySocksAddr = addr; break;
            case "urlprefix": _settings.ProxyUrlPrefix = addr; break;
        }
        try { _updateService.ApplyProxySettings(ProxyMode, addr); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "SaveProxy: 应用代理失败，已降级直连"); }
        Serilog.Log.Information("下载代理地址已保存: {Addr} (模式={Mode})", addr, ProxyMode);
        PersistSettings();
    }

    partial void OnShowSpectrumChanged(bool value)
    {
        _settings.ShowSpectrum = value;
        if (!_settingsLoading) Serilog.Log.Information("可视化模式: {Mode}", value ? "频谱图" : "波形图");
        PersistSettings();
    }

    partial void OnMonitorExpandedChanged(bool value)
    {
        _settings.MonitorExpanded = value;
        PersistSettings();
    }

    partial void OnNoiseGateExpandedChanged(bool value)
    {
        _settings.NoiseGateExpanded = value;
        PersistSettings();
    }

    partial void OnMuteHotkeyChanged(HotkeyBinding value)
    {
        if (_settingsLoading) return;
        _settings.MuteHotkey = value;
        if (_hotkeyManager != null)
            MuteHotkeyConflict = !_hotkeyManager.Register(HotkeyManager.Action.ToggleMute, value);
        Serilog.Log.Information("静音热键已设置: Mod={Mod} Key={Key} 冲突={Conflict}",
            value.Modifiers, value.Key, MuteHotkeyConflict);
        PersistSettings();
    }

    partial void OnPipelineHotkeyChanged(HotkeyBinding value)
    {
        if (_settingsLoading) return;
        _settings.PipelineHotkey = value;
        if (_hotkeyManager != null)
            PipelineHotkeyConflict = !_hotkeyManager.Register(HotkeyManager.Action.TogglePipeline, value);
        Serilog.Log.Information("启停管线热键已设置: Mod={Mod} Key={Key} 冲突={Conflict}",
            value.Modifiers, value.Key, PipelineHotkeyConflict);
        PersistSettings();
    }

    /// <summary>把两个热键都重置为未设置（None）。各自的 OnXxxHotkeyChanged 会注销热键、清冲突标志并持久化。</summary>
    public void ResetHotkeys()
    {
        MuteHotkey = HotkeyBinding.None;
        PipelineHotkey = HotkeyBinding.None;
    }

    /// <summary>关闭首次使用引导并持久化（不再显示）。</summary>
    public void DismissFirstRunGuide()
    {
        ShowFirstRunGuide = false;
    }

    // 引导关闭即持久化 FirstRunDone=true（无论从哪条路径关闭，确保只弹一次）
    partial void OnShowFirstRunGuideChanged(bool value)
    {
        if (!value && !_settings.FirstRunDone)
        {
            _settings.FirstRunDone = true;
            _settings.Save();
            Serilog.Log.Information("首次使用引导：已记录 FirstRunDone=true（不再弹出）");
        }
    }

    /// <summary>
    /// 检查 GitHub 是否有新版本。有则提示用户是否更新，确认后下载安装包并运行（走安装流程覆盖安装）。
    /// 全程 try/catch，网络/解析失败只在状态栏提示，不崩溃。
    /// silent=true（启动时自动检查）：没新版/出错时静默，不动 UpdateStatus、不弹任何窗，只在有新版时弹询问；
    /// silent=false（用户主动点"检查更新"）：所有结果都更新 UpdateStatus，便于用户知道发生了什么。
    /// </summary>
    [RelayCommand]
    private Task CheckUpdate() => CheckUpdateInternal(silent: false);

    /// <summary>启动时自动检查（silent 模式入口，不走 RelayCommand 避免误触发 IsCheckingUpdate UI）。</summary>
    private Task CheckUpdateSilent() => CheckUpdateInternal(silent: true);

    private async Task CheckUpdateInternal(bool silent)
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        if (!silent)
            UpdateStatus = Application.Current.TryFindResource("StrUpdateChecking") as string ?? "Checking...";
        try
        {
            var result = await _updateService.CheckAsync();

            if (result.Error != null)
            {
                if (!silent)
                    UpdateStatus = Application.Current.TryFindResource("StrUpdateFailed") as string ?? "Check failed";
                return;
            }

            if (!result.Available)
            {
                if (!silent)
                    UpdateStatus = (Application.Current.TryFindResource("StrUpdateLatest") as string ?? "Already latest")
                                   + $" (v{result.LocalVersion})";
                return;
            }

            // 有新版本 → 询问用户
            UpdateStatus = (Application.Current.TryFindResource("StrUpdateAvailable") as string ?? "New version")
                           + $" v{result.LatestVersion}";
            string prompt = (Application.Current.TryFindResource("StrUpdatePrompt") as string
                             ?? "New version {0} found (current {1}). Update now?");
            string title = Application.Current.TryFindResource("StrUpdateTitle") as string ?? "Update available";
            var answer = System.Windows.MessageBox.Show(
                string.Format(prompt, result.LatestVersion, result.LocalVersion),
                title, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Information);
            if (answer != System.Windows.MessageBoxResult.Yes)
                return;

            // 优先下载安装包并运行；拿不到安装包资源则退回打开 Release 页面
            if (!string.IsNullOrEmpty(result.DownloadUrl))
            {
                UpdateStatus = Application.Current.TryFindResource("StrUpdateDownloading") as string ?? "Downloading...";
                IsDownloading = true;
                DownloadProgress = 0;
                DownloadPercentText = "0%";

                // 进度回调切回 UI 线程更新进度条
                var progress = new Progress<double>(p =>
                {
                    DownloadProgress = p;
                    DownloadPercentText = $"{p * 100:0}%";
                });

                string? path;
                try
                {
                    path = await _updateService.DownloadInstallerAsync(result.DownloadUrl, result.ExpectedSha256, progress);
                }
                finally
                {
                    IsDownloading = false;
                }

                if (path != null)
                {
                    // 下载完成 → 询问是否现在更新
                    string donePrompt = Application.Current.TryFindResource("StrUpdateDownloaded") as string
                                        ?? "Download complete. Install now? VoicePipe will close.";
                    string title2 = Application.Current.TryFindResource("StrUpdateTitle") as string ?? "Update available";
                    var go = System.Windows.MessageBox.Show(
                        donePrompt, title2,
                        System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Information);
                    if (go == System.Windows.MessageBoxResult.Yes)
                    {
                        // Re-hash from a non-writable handle immediately before launch so a
                        // same-user replacement after download verification is detected.
                        if (_updateService.TryLaunchVerifiedInstaller(path, result.ExpectedSha256))
                        {
                            Serilog.Log.Information("UpdateService: 已启动已验证安装包 {Path}，退出当前程序", path);
                            App.RequestShutdown();
                            return;
                        }
                        UpdateStatus = _updateService.LastDownloadError ?? "Installer verification failed";
                        return;
                    }
                    // 用户选稍后：提示安装包位置，不退出
                    UpdateStatus = (Application.Current.TryFindResource("StrUpdateReady") as string ?? "Installer ready")
                                   + $": {path}";
                    return;
                }
                UpdateStatus = _updateService.LastDownloadError
                               ?? Application.Current.TryFindResource("StrUpdateFailed") as string
                               ?? "Download failed";
            }

            // 退路：打开 Release 页面让用户手动下
            if (!string.IsNullOrEmpty(result.HtmlUrl))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = result.HtmlUrl,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "CheckUpdate: 异常");
            // silent 模式下不打扰用户，连状态栏都不动
            if (!silent)
                UpdateStatus = Application.Current.TryFindResource("StrUpdateFailed") as string ?? "Check failed";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    partial void OnAppGainChanged(float value)
    {
        _pipeline.AppGain = value;
        _settings.AppGain = value;
        PersistSettingsDebounced();
    }

    partial void OnMicGainChanged(float value)
    {
        _pipeline.MicGain = value;
        _settings.MicGain = value;
        PersistSettingsDebounced();
    }

    partial void OnSelectedProcessChanged(AudioProcessItem? value)
    {
        if (value != null)
            Serilog.Log.Information("已选择音频源: {Name}(PID {Pid})", value.Name, value.Pid);
        if (_suppressSelectionSideEffects) return;
        if (IsRunning && value != null && SelectedMic != null)
            _ = StartPipelineCommand.ExecuteAsync(null);
        // ★ 直通模式下选新音频源：恢复 loopback 运行（喂 AEC 参考），但不混入输出。
        //   之前 StopAppOnly 暂停了 loopback，选新源时需要恢复，否则 AEC 参考无数据。
        else if (!IsRunning && _isMicPassthroughActive && value != null)
        {
            _pipeline.ResumeLoopbackForAec(value.Pid);
        }
    }

    partial void OnSelectedMicChanged(MicDeviceItem? value)
    {
        // ★ 平时只监听选中的麦克风，告知 PeakMonitor 切换目标
        PeakMonitor.SetTargetMic(value?.Id);

        if (value != null)
            // ★ 诊断"跳麦克风"bug：记录每次变化的完整信息，便于定位是谁触发的
            Serilog.Log.Information("已选择麦克风: {Name} (Id={Id}) IsRunning={Run} Passthrough={Pt}",
                value.Name, value.Id, IsRunning, _isMicPassthroughActive);
        if (_suppressSelectionSideEffects) return;
        if (IsRunning && value != null && SelectedProcess != null)
            _ = StartPipelineCommand.ExecuteAsync(null);
        // ★ 直通状态下换麦克风：直接走 StartMicPassthroughAsync（不临时开启 App 混音，不闪动 IsRunning，
        //   快速连切多次时合并为最后一次目标，绝不会误退出直通状态）。
        else if (!IsRunning && _isMicPassthroughActive && value != null)
        {
            _ = SwitchPassthroughMicAsync(value.Id);
        }
        // ★ standalone 监听场景（已停止混音但监听开着，IsRunning=false）：
        //   换麦克风时 IsRunning 分支不会触发，需要主动让监听切到新麦克风，否则还在听旧麦克风。
        else if (!IsRunning && !_isMicPassthroughActive && MonitorEnabled && value != null)
        {
            if (Audio.MicCapturer.IsLoopbackDeviceId(value.Id))
            {
                StatusText = "⚠ 不能选择 CABLE Output 作为麦克风（会产生回音）";
                Serilog.Log.Warning("OnSelectedMicChanged: 拒绝回环设备作为监听麦克风 {Id}", value.Id);
                return;
            }
            if (_pipelineMode == PipelineUiMode.Idle)
                SetPipelineMode(PipelineUiMode.StandaloneMonitor);
            _ = _pipeline.EnsureMonitorRunningAsync(value.Id);
        }
    }

    /// <summary>直通模式下串行切换麦克风（合并快速连续切换为最新目标，保持直通态不混入 App 音频）。</summary>
    private async Task SwitchPassthroughMicAsync(string micId)
    {
        if (Audio.MicCapturer.IsLoopbackDeviceId(micId))
        {
            StatusText = "⚠ 不能选择 CABLE Output 作为麦克风（会产生回音）";
            Serilog.Log.Warning("SwitchPassthroughMicAsync: 拒绝回环设备作为直通麦克风 {Id}", micId);
            return;
        }
        _pendingPassthroughMicId = micId;
        if (_passthroughSwitching) return;
        _passthroughSwitching = true;
        try
        {
            while (_pendingPassthroughMicId != null && !IsRunning && _isMicPassthroughActive)
            {
                string nextMicId = _pendingPassthroughMicId;
                _pendingPassthroughMicId = null;
                if (Audio.MicCapturer.IsLoopbackDeviceId(nextMicId)) continue;
                PeakMonitor.SetRunningMic(nextMicId);
                await _pipeline.StartMicPassthroughAsync(nextMicId);
                if (!IsRunning && _isMicPassthroughActive)
                {
                    _settings.LastMicDeviceId = nextMicId;
                    PersistSettings();
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "SwitchPassthroughMicAsync: 直通切麦失败 Mic={Mic}", micId);
        }
        finally
        {
            _passthroughSwitching = false;
        }
    }

    /// <summary>麦克风下拉菜单打开：临时监听全部麦克风，便于用音量条辨认设备。</summary>
    public void OnMicDropDownOpened() => PeakMonitor.MonitorAllMics = true;

    /// <summary>麦克风下拉菜单关闭：收回到只监听选中的设备。</summary>
    public void OnMicDropDownClosed() => PeakMonitor.MonitorAllMics = false;

    // ════════════ VB-Cable 修复 ════════════

    /// <summary>
    /// VB-Cable 不可用时引导用户一键修复（卸载 → 重装）。
    /// 安装包已将 VBCABLE_Setup_x64.exe 常驻在 {app}\vbcable\ 目录。
    /// </summary>
    public async Task RepairVbCableAsync()
    {
        // ★ 先刷新检测：如果 VB-Cable 正常则无需修复
        IsCableAvailable = VirtualMicWriter.IsCableInputAvailable();
        if (IsCableAvailable)
        {
            MessageBox.Show(
                (Application.Current?.TryFindResource("StrCableOk") as string
                 ?? "VB-Cable 驱动状态正常，无需修复。"),
                "VoicePipe", MessageBoxButton.OK, MessageBoxImage.Information);
            Serilog.Log.Information("RepairVbCable: VB-Cable 正常，无需修复");
            return;
        }
        // 1. 查找安装包自带的 VB-Cable 安装器
        string appDir = AppContext.BaseDirectory;
        string setupExe = System.IO.Path.Combine(appDir, "vbcable", "VBCABLE_Setup_x64.exe");

        if (!System.IO.File.Exists(setupExe))
        {
            // 安装器不存在（可能是开发环境或便携版），提示手动下载
            StatusText = Application.Current?.TryFindResource("StrNoCable") as string ?? "VB-Cable not detected";
            Serilog.Log.Warning("TryRepairVbCable: 安装器不存在: {Path}", setupExe);

            var dlResult = MessageBox.Show(
                (Application.Current?.TryFindResource("StrCableRepairManual") as string
                 ?? "VB-Cable 虚拟声卡驱动未检测到。\n\n请前往 https://vb-audio.com/Cable/ 下载安装后重启电脑。\n\n是否打开下载页面？"),
                "VoicePipe",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (dlResult == MessageBoxResult.Yes)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "https://vb-audio.com/Cable/",
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "RepairVbCable: 无法打开浏览器下载页");
                }
            }
            return;
        }

        // 2. 提示用户：检测到 VB-Cable 损坏/缺失，是否尝试修复
        var answer = MessageBox.Show(
            (Application.Current?.TryFindResource("StrCableRepairPrompt") as string
             ?? "检测到 VB-Cable 虚拟声卡驱动异常，VoicePipe 无法正常工作。\n\n是否尝试修复？（将卸载并重新安装 VB-Cable 驱动，需要管理员权限）"),
            "VoicePipe",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            StatusText = Application.Current?.TryFindResource("StrNoCable") as string ?? "VB-Cable not detected";
            return;
        }

        // 3. 执行修复（UI 线程阻塞尽量短，实际安装在后台等待）
        StatusText = Application.Current?.TryFindResource("StrCableRepairing") as string ?? "正在修复 VB-Cable 驱动...";
        Serilog.Log.Information("TryRepairVbCable: 开始修复 → {Path}", setupExe);

        bool success = await Task.Run(() =>
        {
            try
            {
                // 第一步：卸载旧驱动（-u 卸载，-h 静默）
                Serilog.Log.Information("TryRepairVbCable: 正在卸载...");
                var uninstall = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = setupExe,
                    Arguments = "-u -h",
                    UseShellExecute = true,
                    Verb = "runas"   // 请求 UAC 提权
                });
                if (uninstall == null || !uninstall.WaitForExit(30_000) || uninstall.ExitCode != 0)
                {
                    Serilog.Log.Warning("TryRepairVbCable: 卸载超时或失败 ExitCode={ExitCode}", uninstall?.HasExited == true ? uninstall.ExitCode : null);
                    return false;
                }

                // 等待 Windows 音频子系统刷新
                System.Threading.Thread.Sleep(2000);

                // 第二步：重新安装（-i 安装，-h 静默）
                Serilog.Log.Information("TryRepairVbCable: 正在重新安装...");
                var install = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = setupExe,
                    Arguments = "-i -h",
                    UseShellExecute = true,
                    Verb = "runas"
                });
                if (install == null || !install.WaitForExit(30_000) || install.ExitCode != 0)
                {
                    Serilog.Log.Warning("TryRepairVbCable: 安装超时或失败 ExitCode={ExitCode}", install?.HasExited == true ? install.ExitCode : null);
                    return false;
                }

                // Wait for endpoint enumeration to stabilize instead of assuming a fixed delay proves success.
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    System.Threading.Thread.Sleep(1000);
                    if (VirtualMicWriter.IsCableInputAvailable()) return true;
                }
                return false;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 用户在 UAC 提示中点了"否"
                Serilog.Log.Warning("TryRepairVbCable: 用户取消了 UAC 授权");
                return false;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "TryRepairVbCable: 修复过程异常");
                return false;
            }
        });

        // 4. 更新检测状态
        IsCableAvailable = VirtualMicWriter.IsCableInputAvailable();

        if (success || IsCableAvailable)
        {
            StatusText = Application.Current?.TryFindResource("StrCableRepaired") as string ?? "VB-Cable 修复成功！";
            Serilog.Log.Information("RepairVbCable: 修复成功");

            // ★ 提示用户重启电脑以使驱动完全生效
            var restart = MessageBox.Show(
                (Application.Current?.TryFindResource("StrCableRepairRestart") as string
                 ?? "VB-Cable 驱动已重新安装！\n\n建议立即重启电脑，让虚拟声卡驱动完全生效。\n\n是否现在重启？"),
                "VoicePipe", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (restart == MessageBoxResult.Yes)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "shutdown",
                        Arguments = "/r /t 5 /c \"VoicePipe: VB-Cable 驱动修复完成，正在重启...\"",
                        UseShellExecute = true,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "RepairVbCable: 启动系统重启命令失败");
                }
                App.RequestShutdown();
            }
        }
        else
        {
            StatusText = Application.Current?.TryFindResource("StrCableRepairFail") as string ?? "VB-Cable 修复失败";
            Serilog.Log.Warning("RepairVbCable: 修复后仍未检测到 VB-Cable");

            // 修复失败也提示重启：驱动可能已安装但需重启才能激活
            var restart = MessageBox.Show(
                (Application.Current?.TryFindResource("StrCableRepairFailRestart") as string
                 ?? "VB-Cable 修复后仍未检测到驱动。\n\n驱动可能已安装但需要重启电脑才能生效。\n是否现在重启？\n\n如果重启后仍无法使用，请手动前往 https://vb-audio.com/Cable/ 下载安装。"),
                "VoicePipe", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (restart == MessageBoxResult.Yes)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "shutdown",
                        Arguments = "/r /t 5 /c \"VoicePipe: VB-Cable 驱动修复完成，正在重启...\"",
                        UseShellExecute = true,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "RepairVbCable: 启动系统重启命令失败");
                }
                App.RequestShutdown();
            }
        }
    }

    /// <summary>
    /// 重启 Windows 音频服务（Audiosrv + AudioEndpointBuilder）。
    /// 用于修复 VB-Cable 设备失效（COMException 0x8889000A）等问题，无需重启电脑。
    /// 需要管理员权限，通过 UAC 提权执行。
    /// </summary>
    [RelayCommand]
    public async Task RestartAudioService()
    {
        var confirm = MessageBox.Show(
            "将重启 Windows 音频服务（Audiosrv + AudioEndpointBuilder）。\n\n" +
            "此操作需要管理员权限，会短暂中断所有音频播放。\n" +
            "执行期间 VoicePipe 管线会自动停止，完成后请手动重新启动。\n\n" +
            "是否继续？",
            "VoicePipe - 重启音频服务", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        Serilog.Log.Information("RestartAudioService: 用户请求重启音频服务");

        bool restartRefreshTimer = _refreshTimer.IsEnabled;
        _refreshTimer.Stop();
        try
        {
            try
            {
                _modeRequestEpoch++;
                // 无条件释放所有音频会话（含直通、独立监听、AEC 参考与 PeakMonitor）并挂起维护锁，阻止重启期间重开流。
                bool allStopped = await _pipeline.StopAllForServiceRestartAsync();
                SetPipelineMode(PipelineUiMode.Idle);
                PeakMonitor.SetRunningMic(null);
                StatusText = allStopped ? "Stopped" : "⚠ 部分音频会话超时未完全停止";
                if (!allStopped)
                    return;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "RestartAudioService: failed to stop pipeline");
                StatusText = "Could not stop VoicePipe audio pipeline";
                return;
            }

            // 用 PowerShell 重启服务，通过 runas 提权
            var script = "Restart-Service -Name Audiosrv -Force; " +
                         "Restart-Service -Name AudioEndpointBuilder -Force; " +
                         "Write-Output 'Audio services restarted successfully'";
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"{script}\"",
                Verb = "runas", // UAC 提权
                UseShellExecute = true,
                CreateNoWindow = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal
            };

            try
            {
                var proc = System.Diagnostics.Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync();
                    if (proc.ExitCode == 0)
                    {
                        Serilog.Log.Information("RestartAudioService: 音频服务重启成功");
                        StatusText = "音频服务已重启，请重新启动管线";
                        MessageBox.Show(
                            "音频服务已重启成功。\n\n请重新启动管线。",
                            "VoicePipe", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        Serilog.Log.Warning("RestartAudioService: 音频服务重启返回非零退出码: {Code}", proc.ExitCode);
                        StatusText = "音频服务重启可能失败";
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // 用户取消了 UAC 授权
                Serilog.Log.Warning("RestartAudioService: 用户取消了 UAC 授权");
                StatusText = "已取消";
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "RestartAudioService: 重启过程异常");
                StatusText = $"重启失败: {ex.Message}";
            }
        }
        finally
        {
            _pipeline.EndServiceRestartMaintenance();
            PeakMonitor.Start();
            if (restartRefreshTimer) _refreshTimer.Start();
        }
    }

    /// <summary>
    /// 完全清理管线（包括保持运行的 LoopbackCapturer），应用退出时调用。
    /// </summary>
    public void Cleanup()
    {
        // ★ 停 UI 定时器并把防抖中的设置立刻刷盘
        _refreshTimer.Stop();
        _waveformTimer.Stop();
        FlushPendingSettingsSave();
        PeakMonitor.Stop();

        // ★ 管线 Dispose 全部 fire-and-forget 到后台线程：
        //   writer.Stop / monitor.Dispose / micCapture.Dispose / loopback.Dispose 全是慢 COM 调用，
        //   在 UI 线程同步调会卡死（HyperX 驱动 Dispose 卡数秒 / MonitorOutput lock(_sync) 等后台线程）。
        //   进程退出时 OS 自动回收所有资源，不需要等 Dispose 完成。
        _ = Task.Run(() =>
        {
            try { _pipeline.Dispose(); } catch (Exception ex) { Serilog.Log.Warning(ex, "Cleanup: pipeline Dispose 异常"); }
        });
    }
}