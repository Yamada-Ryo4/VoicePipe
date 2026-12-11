using NAudio.CoreAudioApi;
using VoicePipe.Core;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VoicePipe.Audio;

public class PipelineManager : IDisposable
{
    private readonly AudioMixEngine _mixer = new();
    private MonitorOutput? _monitor;
    // ★ 缓存所有用过的 LoopbackCapturer，按 PID 索引
    // Windows Per-Process Loopback API 不允许对已关闭的 PID 重新激活（E_UNEXPECTED），
    // 所以必须保持所有用过的 capturer 在后台运行，切换时直接复用。
    private readonly Dictionary<int, LoopbackCapturer> _loopbackCache = new();
    // ★ 当前唯一允许把进程级 loopback 喂入 AEC App 回退参考的 PID。
    //   聚合 Process Loopback（Exclude VoicePipe 自身）是 AEC 主参考；只有它失败时，
    //   才回退到这个选中进程的 App 参考。历史上"所有缓存 PID 同时写一个 FIFO"的多进程方案
    //   会导致 FIFO 溢出 + 参考失真 + E_UNEXPECTED，已彻底移除。
    private volatile int _aecFallbackPid;
    private volatile int _currentPid;
    private MicCapturer? _micCapture;
    // Callback lease: revocation and processor reset/new-session handover are atomic
    // with respect to the callback body, not merely a generation check at entry.
    private readonly CallbackOwnership<MicCapturer> _micCallbackOwnership = new();
    private VirtualMicWriter? _writer;
    private readonly SystemRenderReferenceManager _aecReferences = new();

    public PipelineManager()
    {
        _mixer.SetAecReferenceProvider(_aecReferences);
        // 聚合 Process Loopback 排除 VoicePipe 自身进程树，捕获其余所有应用的系统播放音频。
        _aecReferences.SetAggregateTargetPid(Environment.ProcessId);
    }

    // ★ 串行化 StartAsync/StopAsync，防止运行中快速切换音源/麦克风时
    // 两次 Start 重叠创建出两个 Writer / 竞态。
    private readonly AudioLifecycleGate _gate = new();

    /// <summary>
    /// 应用音频捕获彻底失败时触发（LoopbackCapturer 重试耗尽）。
    /// </summary>
    public event EventHandler<string>? CaptureFailed;

    public float AppGain
    {
        get => _mixer.AppGain;
        set => _mixer.AppGain = value;
    }

    public float MicGain
    {
        get => _mixer.MicGain;
        set => _mixer.MicGain = value;
    }

    public bool MicMuted
    {
        get => _mixer.MicMuted;
        set => _mixer.MicMuted = value;
    }

    public bool NoiseGateEnabled
    {
        get => _mixer.NoiseGateEnabled;
        set => _mixer.NoiseGateEnabled = value;
    }

    public bool DenoiseInitializing => _mixer.DenoiseInitializing;

    public bool DenoiseAvailable => _mixer.DenoiseAvailable;

    public string ActiveDenoiserName => _mixer.ActiveDenoiserName;

    public float NoiseGateThreshold
    {
        get => _mixer.NoiseGateThreshold;
        set => _mixer.NoiseGateThreshold = value;
    }

    /// <summary>降噪强度（干湿混合比，0~1）。1=最彻底去噪，0=纯原声。仅 Mic_Path。</summary>
    public float DenoiseStrength
    {
        get => _mixer.DenoiseStrength;
        set => _mixer.DenoiseStrength = value;
    }

    public bool EchoCancellationEnabled
    {
        get => _mixer.EchoCancellationEnabled;
        set
        {
            _mixer.EchoCancellationEnabled = value;
            // 参考通道始终保持运行（只要有麦克风），即使 AEC 开关关闭。
            // 这样 AEC 在后台持续适应，用户开/关 AEC 时是即时切换。
            _aecReferences.SetEnabled(_micCapture != null);

            // ★ loopback 始终保持运行（不管 AEC 开关），保证预适应参考信号不断。
            // 之前关闭 AEC 时暂停 loopback 导致参考信号中断，再开时需要重新收敛。
            if (_currentPid == 0)
            {
                // 直通模式：loopback 只喂 AEC 参考，不混入输出。
                // 仅恢复当前 AEC 回退 PID 对应的 Capturer，避免历史缓存 PID 同时写 App 参考 FIFO。
                int fallbackPid = _aecFallbackPid;
                foreach (var kv in _loopbackCache)
                    kv.Value.Paused = kv.Key != fallbackPid;
            }
        }
    }

    public bool EchoCancellationAvailable => _mixer.EchoCancellationAvailable;
    public string EchoCancellationStatus => _mixer.EchoCancellationEnabled &&
        _aecReferences.CurrentSourceStatus == "UnsupportedFormat" ? "UnsupportedFormat" : _mixer.EchoCancellationStatus;
    public string EchoCancellationBackend => _mixer.EchoCancellationBackend;
    public string AecReferenceDeviceId
    {
        get => _aecReferences.ReferenceDeviceId;
        set => _aecReferences.ReferenceDeviceId = value ?? string.Empty;
    }
    public bool AllowAggregateAecReference
    {
        get => _aecReferences.AllowAggregateFallback;
        set => _aecReferences.AllowAggregateFallback = value;
    }

    // ── 本地监听（耳机回放）pass-through。独立于 VB-Cable 路径，绝不影响其 10ms 延迟。──

    /// <summary>本地监听主开关：把混音回放到默认播放设备（耳机）。</summary>
    public bool MonitorEnabled
    {
        get => _mixer.MonitorEnabled;
        set
        {
            _mixer.MonitorEnabled = value;
            _ = ReconcileMonitorAsync(value);
        }
    }

    /// <summary>子开关：单独监听 App 音频。两个子开关都关 + 主开关开 = 监听整个输出。</summary>
    public bool MonitorApp
    {
        get => _mixer.MonitorApp;
        set => _mixer.MonitorApp = value;
    }

    /// <summary>子开关：单独监听麦克风。</summary>
    public bool MonitorMic
    {
        get => _mixer.MonitorMic;
        set => _mixer.MonitorMic = value;
    }

    /// <summary>监听音量（0~2，独立于 VB-Cable 输出音量）。仅影响耳机监听响度。</summary>
    public float MonitorGain
    {
        get => _mixer.MonitorGain;
        set => _mixer.MonitorGain = value;
    }

    // 监听目标设备 ID（空=系统默认）。在 _monitor 未创建时先记住，创建时套用。
    private string _monitorDeviceId = "";

    /// <summary>监听输出目标设备 ID（空=系统默认）。运行中改会即时切设备。</summary>
    public string MonitorDeviceId
    {
        get => _monitorDeviceId;
        set
        {
            _monitorDeviceId = value ?? "";
            if (_monitor != null) _monitor.TargetDeviceId = _monitorDeviceId;
        }
    }

    private void OnWriterPlaybackStopped(object? sender, Exception? error)
    {
        _ = HandleWriterPlaybackStoppedAsync(sender as VirtualMicWriter, error);
    }

    private async Task HandleWriterPlaybackStoppedAsync(VirtualMicWriter? writer, Exception? error)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (writer == null || !ReferenceEquals(writer, _writer)) return;
            _writer = null;
            _mixer.VbCableActive = false;
            if (error != null)
            {
                Serilog.Log.Error(error, "Virtual microphone output stopped");
                CaptureFailed?.Invoke(this, "Virtual microphone output stopped unexpectedly.");
            }
        }
        finally { _gate.Release(); }
    }

    private async Task ReconcileMonitorAsync(bool requestedEnabled)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A newer setter/start/stop transition wins while this request queued.
            if (_mixer.MonitorEnabled != requestedEnabled) return;
            var monitor = _monitor;
            if (monitor == null) return;
            if (requestedEnabled) await Task.Run(monitor.EnsureStarted).ConfigureAwait(false);
            else await Task.Run(monitor.Stop).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task StartAsync(int targetPid, string micId)
    {
        Serilog.Log.Information("StartAsync: 等待 _gate PID={Pid} Mic={Mic}", targetPid, micId);
        // ★ 串行化，防止运行中快速切换源/麦克风导致两次 Start 重叠
        await _gate.WaitAsync();
        Serilog.Log.Information("StartAsync: _gate 获取成功，开始");
        try
        {
        // ★★ 复用判断（核心优化）：
        //   仅在设备/资源真的需要换的时候才拆解重建。三类资源各自独立判断：
        //     1) Writer（VB-Cable）：只要 IsAlive 就一直复用 - 我们永远输出到 CABLE Input 这一个设备
        //     2) MicCapturer：当前设备 == 新设备 -> 复用；否则才重建
        //     3) MonitorOutput：在下面 EnsureStarted 里幂等处理
        //
        //   解决"直通->开始混音(同麦)" 的卡顿问题：以前无脑 Dispose 旧 mic + new writer，
        //   HyperX 等驱动 WASAPI 资源拆解可耗 3-7s。现在直接走快路径，几毫秒完成。
        bool reuseWriter = _writer != null && _writer.IsAlive;
        bool reuseMic = _micCapture != null && _micCapture.IsAlive
                        && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);
        Serilog.Log.Information("StartAsync: reuseWriter={W} reuseMic={M}", reuseWriter, reuseMic);

        // 后台线程清理 + 必要的拆解（任何 COM 操作都不在 UI 线程做）
        Serilog.Log.Information("StartAsync: 开始后台清理（PurgeDeadSessions + Dispose）");
        await Task.Run(() =>
        {
            // 清理已退出进程的缓存会话
            PurgeDeadSessions();

            // 只在不能复用时才停（WasapiOut.Stop / WasapiCapture.Dispose 都是慢同步 COM 调用）
            if (!reuseWriter)
            {
                var oldWriter = _writer;
                _writer = null;
                if (oldWriter != null) oldWriter.StopAsync().GetAwaiter().GetResult();
            }
            if (!reuseMic)
            {
                // ★ fire-and-forget 旧 MicCapturer 的 Dispose：
                //   HyperX 等虚拟音频设备的 WasapiCapture.Dispose 可能卡数秒（驱动慢）。
                //   之前同步 await 等 Dispose 完成 -> StartAsync 卡住 -> 用户再切麦 -> 第二次 StartAsync 等 _gate -> 永久死锁。
                //   现在把旧 capturer 拎出来后台 Dispose，立即 _micCapture = null 让 StartAsync 继续。
                RevokeMicCallbackOwnership();
                var oldMic = _micCapture;
                _micCapture = null;
                if (oldMic != null)
                    _ = Task.Run(() => { try { oldMic.Dispose(); } catch { } });
            }
        });
        Serilog.Log.Information("StartAsync: 后台清理完成");

        // 切换当前 PID（影响哪个 capturer 的数据会被喂入 mixer）
        _currentPid = targetPid;
        // 聚合参考失败时，App 回退只允许这一个 PID 写入，避免多进程 FIFO 溢出。
        // 先让 manager 建立 authoritative PID/channel binding，再发布回调热路径的预过滤 PID。
        // SwitchAppFallbackPid 不再代表实际 AEC 主源切换，generation 由 manager 选中非空主源时统一增加。
        _aecReferences.SwitchAppFallbackPid(targetPid);
        _aecFallbackPid = targetPid;

        // ★ 暂停所有非活跃 PID 的 capturer，避免后台空转；只激活当前 PID
        foreach (var kv in _loopbackCache)
            kv.Value.Paused = kv.Key != targetPid;

        // 查找或创建该 PID 的 LoopbackCapturer（已在后台线程）
        if (!_loopbackCache.TryGetValue(targetPid, out var capturer))
        {
            Serilog.Log.Information("StartAsync: 创建新 LoopbackCapturer PID={Pid}", targetPid);
            capturer = new LoopbackCapturer();
            capturer.Paused = false;

            // 闭包捕获 pid，只有当前活跃 PID 的数据才喂入 mixer；
            // AEC App 回退参考只允许 _aecFallbackPid 对应的进程写入，其余进程由聚合参考覆盖。
            // 每个 LoopbackCapturer 独占一份下混缓冲：切 PID 时旧/新回调可能短暂重叠，
            // 绝不能复用 manager 级 scratch，否则旧回调会污染新 FIFO 的复制内容。
            int pid = targetPid;
            float[] appFallbackMono = new float[4096];
            capturer.SamplesAvailable += (_, args) =>
            {
                if (_currentPid == pid)
                {
                    _mixer.FeedApp(args.Samples, args.Count);
                }
                if (_aecFallbackPid == pid)
                {
                    int requiredSamples = args.Count;
                    if (requiredSamples > appFallbackMono.Length) appFallbackMono = new float[requiredSamples];
                    _aecReferences.FeedAppReference(pid, appFallbackMono, args);
                }
            };

            capturer.CaptureFailed += (_, msg) => CaptureFailed?.Invoke(this, msg);

            _loopbackCache[targetPid] = capturer;
            await capturer.StartAsync(targetPid);
            Serilog.Log.Information("StartAsync: LoopbackCapturer 启动完成 PID={Pid}", targetPid);
        }
        else
        {
            Serilog.Log.Information("StartAsync: LoopbackCapturer 缓存命中 PID={Pid}", targetPid);
        }

        // ★ 复用 Writer 时不要 Reset mixer：会清空 RingBuffer 导致正在输出的连续流出现微杂音/断续。
        //   只有真的拆建过 writer 时才需要 Reset 以避免遗留数据。
        if (!reuseWriter) _micCallbackOwnership.Handover(reuseMic ? _micCapture : null, _mixer.Reset);

        // A standalone monitor may currently be the mixer consumer.  Quiesce it before
        // starting the writer, so it cannot race the writer's first Read callback.
        if (!reuseWriter && _monitor != null)
            await Task.Run(() => _monitor.Stop());
        // ★ Writer 初始化（FindCableInputDevice 枚举 + WasapiOut 构造）移到后台线程
        if (!reuseWriter)
        {
            Serilog.Log.Information("StartAsync: 初始化 Writer");
            var writer = new VirtualMicWriter();
            await Task.Run(() => writer.Initialize(_mixer));
            writer.PlaybackStopped += OnWriterPlaybackStopped;
            _writer = writer;
            Serilog.Log.Information("StartAsync: Writer 初始化完成");
        }
        // else: 复用现有 writer，CABLE Input 输出从未断过，零延迟切换
        _mixer.VbCableActive = true; // ★ VB-Cable 在跑，监听走 _monitorBuffer（Read 填的）

        // 麦克风：复用就跳过整次 Start（几毫秒级；否则才重建）
        if (!reuseMic)
        {
            var next = new MicCapturer();
            next.SamplesAvailable += OnMicSamplesAvailable;
            _micCallbackOwnership.Handover(next, () =>
            {
                _mixer.ResetMicProcessing();
                Serilog.Log.Information("StartAsync: 创建新 MicCapturer Mic={Mic}", micId);
                _micCapture = next;
                next.Start(micId);
            });
            Serilog.Log.Information("StartAsync: MicCapturer Start 已调用");
        }
        _aecReferences.SetEnabled(true); // 始终保持参考通道运行，AEC 后台持续适应

        // ★ 本地监听：若主开关开着，启动独立监听输出链（不影响 VB-Cable）
        //   用 EnsureStarted 幂等启动，已在跑就直接复用，避免每次 StartAsync 都 Stop+New 一次（~50ms）
        _monitor ??= new MonitorOutput(_mixer);
        _monitor.TargetDeviceId = _monitorDeviceId; // 套用持久化的监听设备（空=系统默认）
        if (_mixer.MonitorEnabled) await Task.Run(_monitor.EnsureStarted);
        Serilog.Log.Information("StartAsync: 全部完成");
        }
        finally
        {
            _gate.Release();
            Serilog.Log.Information("StartAsync: _gate 已释放");
        }
    }

    /// <summary>
    /// 直接进入麦克风直通状态，无需音频源进程。
    /// 仅初始化 Writer（VB-Cable）+ MicCapturer，不启动 LoopbackCapturer。
    /// 用于非正常重启后恢复直通：上次是直通态，但上次的 App 还没打开。
    /// </summary>
    public async Task StartMicPassthroughAsync(string micId)
    {
        await _gate.WaitAsync();
        try
        {
            bool reuseWriter = _writer != null && _writer.IsAlive;
            bool reuseMic = _micCapture != null && _micCapture.IsAlive
                            && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);

            await Task.Run(() =>
            {
                PurgeDeadSessions();
                if (!reuseWriter) { _writer?.Stop(); _writer = null; }
                if (!reuseMic)
                {
                    // ★ 同 StartAsync：先撤销旧麦回调租约，再后台释放旧 MicCapturer，
                    //   防止旧麦回调与 ResetMicProcessing / 新麦并发写入同一条 AEC/RNNoise 管线。
                    RevokeMicCallbackOwnership();
                    var oldMic = _micCapture;
                    _micCapture = null;
                    if (oldMic != null)
                        _ = Task.Run(() => { try { oldMic.Dispose(); } catch { } });
                }
            });

            _currentPid = 0;
            // 直通模式没有选中进程；AEC 主参考由聚合 Process Loopback 提供。
            // 保留 _aecFallbackPid 不变，让上一轮选中的进程继续给 App 回退兜底；其余缓存全部暂停。
            int fallbackPid = _aecFallbackPid;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = kv.Key != fallbackPid;

            if (!reuseWriter) _micCallbackOwnership.Handover(reuseMic ? _micCapture : null, _mixer.Reset);

            if (!reuseWriter)
            {
                if (_monitor != null) await Task.Run(() => _monitor.Stop());
                var writer = new VirtualMicWriter();
                await Task.Run(() => writer.Initialize(_mixer));
                writer.PlaybackStopped += OnWriterPlaybackStopped;
                _writer = writer;
            }
            _mixer.VbCableActive = true;

            if (!reuseMic)
            {
                var next = new MicCapturer();
                next.SamplesAvailable += OnMicSamplesAvailable;
                _micCallbackOwnership.Handover(next, () =>
                {
                    _mixer.ResetMicProcessing();
                    _micCapture = next;
                    next.Start(micId);
                });
            }
            _aecReferences.SetEnabled(true); // 始终保持参考通道运行，AEC 后台持续适应

            _monitor ??= new MonitorOutput(_mixer);
            _monitor.TargetDeviceId = _monitorDeviceId;
            if (_mixer.MonitorEnabled) await Task.Run(_monitor.EnsureStarted);

            Serilog.Log.Information("PipelineManager: 麦克风直通已启动（无音频源）Mic={Mic}", micId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        Serilog.Log.Information("StopAsync: 等待 _gate");
        await _gate.WaitAsync();
        Serilog.Log.Information("StopAsync: _gate 获取成功");
        try
        {
        // Writer is the sole mixer pump while VB-Cable is active.  Its callback must
        // quiesce before publishing standalone-monitor ownership, or two consumers
        // could drain the same buffers/scratch concurrently.
        var oldWriter = _writer;
        _writer = null;
        if (oldWriter != null)
            await oldWriter.StopAsync();
        _mixer.VbCableActive = false;

        // ★ 监听是否还开着，决定停止语义：
        //   监听开 -> 保留数据源（MicCapturer + loopback）继续喂混音引擎，
        //            监听端 WasapiOut 接管泵动 -> 停混音后仍能单独听麦克风/App、波形继续动
        //   监听关 -> 完全拆除所有数据源 + 清波形（彻底空闲）
        bool keepForMonitor = _mixer.MonitorEnabled;

        if (keepForMonitor)
        {
            // App 不再混入（用户停的是"发往 VB-Cable 的混音"），但 mic 继续喂以便监听麦克风
            _currentPid = 0;
            int fallbackPid = _aecFallbackPid;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = kv.Key != fallbackPid;
            // ★ 监听已开 -> 确保监听输出链在跑（它现在自驱动混音引擎）
            //   Task.Run：EnsureStarted 内 lock(_sync) + 慢 COM，不能在 UI 线程同步调
            var mon = _monitor;
            if (mon != null) await Task.Run(mon.EnsureStarted);
            // MicCapturer 保持不动，继续 FeedMic -> GenerateMonitorStandalone 消费
        }
        else
        {
            // 完全停止：停监听输出、暂停所有 loopback、释放 mic、清波形显示
            var monStop = _monitor;
            if (monStop != null) await Task.Run(monStop.Stop);
            foreach (var capturer in _loopbackCache.Values)
                capturer.Paused = true;
            RevokeMicCallbackOwnership();
            var oldMic = _micCapture;
            _micCapture = null;
            if (oldMic != null)
                _ = Task.Run(() => { try { oldMic.Dispose(); } catch { } });
            _currentPid = 0;
            _aecReferences.SetEnabled(false);
            // ★ 清波形/频谱，避免冻结在最后一帧（B：完全停止后显示平线）
            WaveformAnalyzer.Clear();
            SpectrumAnalyzer.Clear();
        }
        }
        finally
        {
            _gate.Release();
            Serilog.Log.Information("StopAsync: _gate 已释放");
        }
    }

    /// <summary>
    /// 仅停止 App 音频混入，保留麦克风直通到虚拟麦克风。
    /// Writer 和 MicCapturer 继续运行，只是不再混入应用声音。
    /// 但如果 AEC 开启，保持进程级 loopback 运行（仅喂 AEC 参考，不混入输出），
    /// 因为设备级 loopback 可能失效（如 USB 音箱），进程级是唯一的参考来源。
    /// </summary>
    public void StopAppOnly()
    {
        _currentPid = 0;
        // ★ loopback 始终保持运行（不管 AEC 开关），保证预适应参考信号不断。
        // _currentPid=0 阻止混入输出；只保留 AEC 回退 PID 喂 App 参考，其余历史缓存暂停。
        int fallbackPid = _aecFallbackPid;
        foreach (var kv in _loopbackCache)
            kv.Value.Paused = kv.Key != fallbackPid;
    }

    /// <summary>
    /// 直通模式下选新音频源时恢复 loopback 运行（仅喂 AEC 参考，不混入输出）。
    /// 之前 StopAppOnly 可能暂停了 loopback，选新源时需要恢复，否则 AEC 参考无数据。
    /// 如果目标 PID 还没有 capturer，会创建一个新的。
    /// </summary>
    public async void ResumeLoopbackForAec(int targetPid)
    {
        await _gate.WaitAsync();
        try
        {
            // 直通模式下选新音频源：更新 AEC 回退 PID，只让这一个进程的 loopback 喂 App 参考。
            // 先更新 manager 的 authoritative binding，再发布 callback 热路径预过滤 PID。
            _aecReferences.SwitchAppFallbackPid(targetPid);
            _aecFallbackPid = targetPid;
            int fallbackPid = targetPid;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = kv.Key != fallbackPid;

            // 如果该 PID 还没有 capturer，创建一个
            if (!_loopbackCache.TryGetValue(targetPid, out var capturer))
            {
                capturer = new LoopbackCapturer();
                capturer.Paused = false;
                int pid = targetPid;
                // 每个 capturer 独占下混缓冲，避免切 PID 时旧/新回调并发污染（同 StartAsync）。
                float[] appFallbackMono = new float[4096];
                capturer.SamplesAvailable += (_, args) =>
                {
                    if (_currentPid == pid)
                        _mixer.FeedApp(args.Samples, args.Count);
                    if (_aecFallbackPid == pid)
                    {
                        int requiredSamples = args.Count;
                        if (requiredSamples > appFallbackMono.Length) appFallbackMono = new float[requiredSamples];
                        _aecReferences.FeedAppReference(pid, appFallbackMono, args);
                    }
                };
                capturer.CaptureFailed += (_, msg) => CaptureFailed?.Invoke(this, msg);
                _loopbackCache[targetPid] = capturer;
                await capturer.StartAsync(targetPid);
                Serilog.Log.Information("ResumeLoopbackForAec: 创建新 LoopbackCapturer PID={Pid}", targetPid);
            }
            else
            {
                capturer.Paused = false;
                Serilog.Log.Information("ResumeLoopbackForAec: 恢复 LoopbackCapturer PID={Pid}", targetPid);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "ResumeLoopbackForAec: 恢复失败 PID={Pid}", targetPid);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// ★ 方案 A 支撑：在"完全停止混音"之后，用户单独开启监听时调用。
    /// 此时 VB-Cable writer 已停（VbCableActive=false），监听由 GenerateMonitorStandalone 自驱动，
    /// 但需要数据源喂混音引擎。本方法确保：
    ///   - MicCapturer 在跑（喂麦克风，让监听能听到麦克风、波形能动）
    ///   - 监听输出链 EnsureStarted
    /// 不重启 VB-Cable（保持完全停止状态，不往 CABLE 发声）。
    /// micId 为空则不拉 mic（用户没选麦克风时只是空监听）。
    /// </summary>
    public async Task EnsureMonitorRunningAsync(string micId)
    {
        await _gate.WaitAsync();
        try
        {
            // 监听没开就不做（setter 已处理停止）
            if (!_mixer.MonitorEnabled) return;

            // VB-Cable 在跑时监听走原路径（_monitorBuffer），无需自驱动，直接确保监听链在跑即可。
            if (_mixer.VbCableActive)
            {
                _monitor ??= new MonitorOutput(_mixer);
                _monitor.TargetDeviceId = _monitorDeviceId;
                var mon1 = _monitor;
                if (mon1 != null) await Task.Run(mon1.EnsureStarted);
                return;
            }

            // 必须在持有与 StartAsync 相同的 gate 后重新检查。
            // 否则监听恢复可在 StartAsync 计算 reuseMic=false 后插入一条 MicCapturer，
            // 随后又被 StartAsync 创建的第二条覆盖，两条回调会同时写入 AEC/麦克风 FIFO。
            bool micAlive = _micCapture != null && _micCapture.IsAlive
                            && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);
            if (!micAlive && !string.IsNullOrEmpty(micId))
            {
                RevokeMicCallbackOwnership();
                var oldMic = _micCapture;
                _micCapture = null;
                if (oldMic != null)
                    _ = Task.Run(() => { try { oldMic.Dispose(); } catch { } });
                var next = new MicCapturer();
                next.SamplesAvailable += OnMicSamplesAvailable;
                _micCallbackOwnership.Handover(next, () =>
                {
                    _mixer.ResetMicProcessing();
                    _micCapture = next;
                    next.Start(micId);
                });
            }
            _aecReferences.SetEnabled(_micCapture != null);
            if (!string.IsNullOrEmpty(micId))
                PeakMonitor.SetRunningMic(micId);

            _monitor ??= new MonitorOutput(_mixer);
            _monitor.TargetDeviceId = _monitorDeviceId;
            var mon2 = _monitor;
            if (mon2 != null) await Task.Run(mon2.EnsureStarted);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// ★ 方案 A 支撑：完全停止状态下用户关闭监听时调用。
    /// 释放为监听单独拉起的 MicCapturer，回到彻底空闲，并清波形。
    /// 仅在 VB-Cable 未运行时有意义（运行中关监听只停监听输出链，由 MonitorEnabled setter 处理）。
    /// </summary>
    public async Task StopMonitorStandaloneAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_mixer.VbCableActive) return; // VB-Cable 在跑，mic 归主路径管，别动
            if (_monitor != null) await Task.Run(_monitor.Stop);
            RevokeMicCallbackOwnership();
            var oldMic = _micCapture;
            _micCapture = null;
            if (oldMic != null)
                _ = Task.Run(() => { try { oldMic.Dispose(); } catch { } });
            PeakMonitor.SetRunningMic(null);
            _aecReferences.SetEnabled(false);
            WaveformAnalyzer.Clear();
            SpectrumAnalyzer.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnMicSamplesAvailable(object? sender, MicrophoneCapturePacket packet)
    {
        if (sender is MicCapturer capture)
            _micCallbackOwnership.TryRun(capture, () => _mixer.FeedMic(packet));
    }

    private void RevokeMicCallbackOwnership() => _micCallbackOwnership.Revoke();

    /// <summary>
    /// 扫描缓存，清理已退出进程的 LoopbackCapturer 会话。
    /// 防止用户切换多个音频源后，旧进程退出但 capturer 仍在后台空转导致内存泄漏。
    /// </summary>
    private void PurgeDeadSessions()
    {
        var deadPids = new List<int>();
        foreach (var pid in _loopbackCache.Keys)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                // 进程仍然存活，保留
            }
            catch
            {
                // GetProcessById 抛异常 = 进程已退出
                deadPids.Add(pid);
            }
        }

        foreach (var pid in deadPids)
        {
            Serilog.Log.Information("PipelineManager: 清理已退出进程 PID={Pid} 的 Loopback 会话", pid);
            try { _loopbackCache[pid].Dispose(); } catch { }
            _loopbackCache.Remove(pid);
            if (_aecFallbackPid == pid) _aecFallbackPid = 0;
        }
    }

    /// <summary>
    /// 完全清理（应用退出时调用）。
    /// </summary>
    public void Dispose()
    {
        RevokeMicCallbackOwnership();
        _writer?.Stop();
        _writer = null;

        // ★ 释放本地监听输出链
        try { _monitor?.Dispose(); } catch { }
        _monitor = null;

        foreach (var capturer in _loopbackCache.Values)
        {
            try { capturer.Dispose(); } catch { }
        }
        _loopbackCache.Clear();

        // ★ AEC 参考由 SystemRenderReferenceManager 内部聚合 Capturer 提供，
        //   历史"每进程 AEC 参考缓存"已移除，这里只释放 _aecReferences 自身。
        try { _aecReferences.Dispose(); } catch { }

        _micCapture?.Dispose();
        _micCapture = null;

        // ★ 释放混音器持有的 AEC/RNNoise 原生状态，避免非托管内存泄漏
        try { _mixer.Dispose(); } catch { }

        _gate.Dispose();
    }
}