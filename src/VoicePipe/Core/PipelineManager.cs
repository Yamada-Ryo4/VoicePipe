using NAudio.CoreAudioApi;
using VoicePipe.Core;
using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<int, LoopbackCapturer> _loopbackCache = new();
    private readonly object _micDisposeSync = new();
    private readonly List<Task> _pendingMicDisposes = new();
    // ★ 当前唯一允许把进程级 loopback 喂入 AEC App 回退参考的 PID。
    //   聚合 Process Loopback（Exclude VoicePipe 自身）是 AEC 主参考；只有它失败时，
    //   才回退到这个选中进程的 App 参考。历史上"所有缓存 PID 同时写一个 FIFO"的多进程方案
    //   会导致 FIFO 溢出 + 参考失真 + E_UNEXPECTED，已彻底移除。
    private volatile int _aecFallbackPid;
    private volatile int _currentPid;
    private volatile bool _disposing;
    private volatile bool _maintenanceSuspended;
    private readonly object _routingSync = new();
    private int _routingEpoch;
    private int _writerGeneration;
    private int _sessionEpoch;
    private MicCapturer? _micCapture;
    private readonly CallbackOwnership<MicCapturer> _micCallbackOwnership = new();
    private readonly CallbackOwnership<LoopbackCapturer> _appCallbackOwnership = new();
    private VirtualMicWriter? _writer;
    private readonly SystemRenderReferenceManager _aecReferences = new();

    internal int CurrentSessionGeneration => Volatile.Read(ref _sessionEpoch);
    internal bool IsWriterActive => !_disposing && _writer != null && _writer.IsAlive;
    internal bool IsMixingActive => !_disposing && _currentPid != 0 && _writer != null && _writer.IsAlive;
    internal bool IsVbCableActiveForTest => _mixer.VbCableActive;
    internal void SeedLoopbackCacheForTest(int pid, LoopbackCapturer capturer) => _loopbackCache[pid] = capturer;
    internal bool TryRemoveLoopbackCacheForTest(int pid) => _loopbackCache.TryRemove(pid, out _);

    internal async Task HoldGateForTestAsync(TaskCompletionSource entered, Task release)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            entered.TrySetResult();
            await release.ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TrackMicDispose(MicCapturer? mic)
    {
        if (mic == null) return;
        var task = mic.DisposeAndWaitAsync();
        lock (_micDisposeSync)
        {
            _pendingMicDisposes.RemoveAll(t => t.IsCompleted);
            _pendingMicDisposes.Add(task);
        }
    }

    private async Task<bool> DrainPendingMicDisposesAsync(TimeSpan timeout)
    {
        Task[] tasks;
        lock (_micDisposeSync)
        {
            _pendingMicDisposes.RemoveAll(t => t.IsCompleted);
            tasks = _pendingMicDisposes.ToArray();
        }
        if (tasks.Length == 0) return true;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal event EventHandler<(object FailingSource, int WriterGeneration, string Message)>? SessionCaptureFailed;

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

    public bool DenoiseHasFailed => _mixer.DenoiseHasFailed;

    public string ActiveDenoiserName => _mixer.ActiveDenoiserName;

    public float NoiseGateThreshold
    {
        get => _mixer.NoiseGateThreshold;
        set => _mixer.NoiseGateThreshold = value;
    }

    /// <summary>降噪强度（0~1，映射 DeepFilterNet3 原生衰减上限 0~24 dB；0=旁路原声）。仅 Mic_Path。</summary>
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
            // 参考通道始终保持运行（只要有麦克风且未处于维护挂起），即使 AEC 开关关闭。
            // 这样 AEC 在后台持续适应，用户开/关 AEC 时是即时切换。
            _aecReferences.SetEnabled(!_maintenanceSuspended && _micCapture != null);

            // ★ loopback 始终保持运行（不管 AEC 开关），保证预适应参考信号不断。
            // 仅在有有效回退 PID 且当前有活跃麦克风/未维护挂起时恢复该回退源，避免空闲态唤醒多余 LoopbackCapturer。
            if (_currentPid == 0)
            {
                int fallbackPid = (!_maintenanceSuspended && _micCapture != null) ? _aecFallbackPid : 0;
                foreach (var kv in _loopbackCache)
                    kv.Value.Paused = fallbackPid == 0 || kv.Key != fallbackPid;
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

    private void RaiseSessionCaptureFailed(object failingSource, int writerGen, string msg)
    {
        SessionCaptureFailed?.Invoke(this, (failingSource, writerGen, msg));
        CaptureFailed?.Invoke(this, msg);
    }

    private void OnMicCaptureFailed(MicCapturer sourceMic, string msg)
    {
        if (_disposing || !ReferenceEquals(sourceMic, _micCapture))
            return;
        // 携带实际故障的 MicCapturer 实例身份（复用该 Mic 切换 App 后依然有效，切走旧 Mic 后自动失效）。
        RaiseSessionCaptureFailed(sourceMic, Volatile.Read(ref _writerGeneration), msg);
    }

    private void OnWriterPlaybackStopped(VirtualMicWriter writer, int writerGen, Exception? error)
    {
        if (_disposing || Volatile.Read(ref _writerGeneration) != writerGen) return;
        _ = HandleWriterPlaybackStoppedAsync(writer, writerGen, error);
    }

    private async Task HandleWriterPlaybackStoppedAsync(VirtualMicWriter? writer, int writerGen, Exception? error)
    {
        if (_disposing || writer == null || Volatile.Read(ref _writerGeneration) != writerGen) return;
        bool gateAcquired = false;
        VirtualMicWriter? toDispose = null;
        bool notifyFailure = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || Volatile.Read(ref _writerGeneration) != writerGen || !ReferenceEquals(writer, _writer)) return;
            _writer = null;
            _mixer.VbCableActive = false;
            toDispose = writer;
            notifyFailure = true;
        }
        catch (ObjectDisposedException) { return; }
        finally
        {
            if (gateAcquired) _gate.Release();
        }

        if (toDispose != null)
        {
            try { await toDispose.StopAsync().ConfigureAwait(false); } catch { }
            try { toDispose.Dispose(); } catch { }
        }
        // 只携带创建期绑定的精确 writerGen，绝不在事后读取可能已被新 Start 递增的代次。
        if (notifyFailure && !_disposing && Volatile.Read(ref _writerGeneration) == writerGen)
        {
            if (error != null)
                Serilog.Log.Error(error, "Virtual microphone output stopped unexpectedly");
            else
                Serilog.Log.Warning("Virtual microphone output stopped unexpectedly without exception");
            RaiseSessionCaptureFailed(toDispose!, writerGen, "Virtual microphone output stopped unexpectedly.");
        }
    }

    /// <summary>
    /// 在闸门内按实际故障源身份条件停机：
    /// - VirtualMicWriter：仅当 _writer 为空且 _writerGeneration 仍等于创建期故障代次（未启动新 Writer）；
    /// - MicCapturer：仅当它仍是当前 _micCapture（兼容复用的 Mic 报故障，忽略已切走的旧 Mic）；
    /// - LoopbackCapturer：仅当它仍是当前 _currentPid 活跃源（兼容缓存命中的 App 报故障，忽略旧源）。
    /// </summary>
    internal async Task<bool> StopIfSourceMatchesAsync(object failingSource, int expectedWriterGen)
    {
        if (_disposing || failingSource == null) return false;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing) return false;

            bool matches = failingSource switch
            {
                VirtualMicWriter => _writer == null && Volatile.Read(ref _writerGeneration) == expectedWriterGen,
                MicCapturer mic => ReferenceEquals(_micCapture, mic),
                LoopbackCapturer cap => _currentPid != 0 &&
                                        _loopbackCache.TryGetValue(_currentPid, out var active) &&
                                        ReferenceEquals(active, cap),
                _ => false
            };
            if (!matches) return false;

            Interlocked.Increment(ref _sessionEpoch);
            Interlocked.Increment(ref _writerGeneration);
            StopAppRouteLocked();
            var oldWriter = _writer;
            _writer = null;
            if (oldWriter != null)
            {
                await oldWriter.StopAsync().ConfigureAwait(false);
                oldWriter.Dispose();
            }
            _mixer.VbCableActive = false;
            if (failingSource is LoopbackCapturer failedCap)
            {
                foreach (var kv in _loopbackCache)
                {
                    if (ReferenceEquals(kv.Value, failedCap) &&
                        _loopbackCache.TryRemove(new KeyValuePair<int, LoopbackCapturer>(kv.Key, failedCap)))
                    {
                        if (_aecFallbackPid == kv.Key)
                        {
                            _aecFallbackPid = 0;
                            _aecReferences.SwitchAppFallbackPid(0);
                        }
                        _ = Task.Run(() => { try { failedCap.Dispose(); } catch { } });
                        break;
                    }
                }
            }

            bool keepForMonitor = _mixer.MonitorEnabled && !_maintenanceSuspended;
            if (keepForMonitor)
            {
                if (failingSource is MicCapturer)
                {
                    // 故障源本身就是麦克风：绝不把已死亡的 _micCapture 留在监听态。
                    RevokeMicCallbackOwnership();
                    var deadMic = _micCapture;
                    _micCapture = null;
                    TrackMicDispose(deadMic);
                    _aecReferences.SetEnabled(false);
                }
                int fallbackPid = _micCapture != null ? _aecFallbackPid : 0;
                foreach (var kv in _loopbackCache)
                    kv.Value.Paused = fallbackPid == 0 || kv.Key != fallbackPid;
                var mon = _monitor;
                if (mon != null) await Task.Run(mon.EnsureStarted).ConfigureAwait(false);
            }
            else
            {
                var monStop = _monitor;
                if (monStop != null) await Task.Run(monStop.Stop).ConfigureAwait(false);
                _aecFallbackPid = 0;
                _aecReferences.SwitchAppFallbackPid(0);
                foreach (var capturer in _loopbackCache.Values)
                    capturer.Paused = true;
                RevokeMicCallbackOwnership();
                var oldMic = _micCapture;
                _micCapture = null;
                TrackMicDispose(oldMic);
                _aecReferences.SetEnabled(false);
                WaveformAnalyzer.Clear();
                SpectrumAnalyzer.Clear();
            }
            return true;
        }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    private int StopAppRouteLocked()
    {
        lock (_routingSync)
        {
            int epoch = ++_routingEpoch;
            _appCallbackOwnership.Handover(null, () =>
            {
                _currentPid = 0;
                _mixer.SetAppRouteActive(false);
            });
            return epoch;
        }
    }

    /// <summary>复核监听路由（仅当系统默认设备实际切换时重连，不绕过已耗尽的重试预算）。</summary>
    public void RefreshMonitorDefaultDevice()
    {
        if (_disposing || _maintenanceSuspended || !_mixer.MonitorEnabled || !string.IsNullOrEmpty(_monitorDeviceId)) return;
        var mon = _monitor;
        if (mon != null) _ = Task.Run(mon.RefreshDefaultRouteIfChanged);
    }

    private async Task ReconcileMonitorAsync(bool requestedEnabled)
    {
        if (_disposing || (_maintenanceSuspended && requestedEnabled)) return;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || (_maintenanceSuspended && requestedEnabled) || _mixer.MonitorEnabled != requestedEnabled) return;
            var monitor = _monitor;
            if (monitor == null) return;
            if (requestedEnabled) await Task.Run(monitor.EnsureStarted).ConfigureAwait(false);
            else await Task.Run(monitor.Stop).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    public async Task StartAsync(int targetPid, string micId)
    {
        if (_disposing || _maintenanceSuspended) return;
        int startEpoch;
        int sessionEpoch = Interlocked.Increment(ref _sessionEpoch);
        lock (_routingSync) startEpoch = ++_routingEpoch;
        Serilog.Log.Information("StartAsync: 等待 _gate PID={Pid} Mic={Mic} epoch={Epoch}", targetPid, micId, startEpoch);
        bool gateAcquired = false;
        try
        {
        await _gate.WaitAsync().ConfigureAwait(false);
        gateAcquired = true;
        Serilog.Log.Information("StartAsync: _gate 获取成功，开始");
        if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch) return;
        bool reuseWriter = _writer != null && _writer.IsAlive;
        bool reuseMic = _micCapture != null && _micCapture.IsAlive
                        && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);
        Serilog.Log.Information("StartAsync: reuseWriter={W} reuseMic={M}", reuseWriter, reuseMic);

        Serilog.Log.Information("StartAsync: 开始后台清理（PurgeDeadSessions + Dispose）");
        await Task.Run(() =>
        {
            PurgeDeadSessions();

            if (!reuseWriter)
            {
                var oldWriter = _writer;
                _writer = null;
                _mixer.VbCableActive = false;
                if (oldWriter != null)
                {
                    oldWriter.StopAsync().GetAwaiter().GetResult();
                    oldWriter.Dispose();
                }
            }
            if (!reuseMic)
            {
                RevokeMicCallbackOwnership();
                var oldMic = _micCapture;
                _micCapture = null;
                TrackMicDispose(oldMic);
            }
        }).ConfigureAwait(false);
        if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch) return;
        Serilog.Log.Information("StartAsync: 后台清理完成");

        _aecReferences.SwitchAppFallbackPid(targetPid);
        _aecFallbackPid = targetPid;

        // 暂停全部非当前源；若命中缓存的 LoopbackCapturer 已经失效则移除并重建，绝不提前解除暂停。
        foreach (var kv in _loopbackCache)
            kv.Value.Paused = true;

        if (_loopbackCache.TryGetValue(targetPid, out var cached) && !cached.IsAlive)
        {
            Serilog.Log.Warning("StartAsync: 缓存的 LoopbackCapturer PID={Pid} 已失效，移除重建", targetPid);
            if (_loopbackCache.TryRemove(new KeyValuePair<int, LoopbackCapturer>(targetPid, cached)))
                try { cached.Dispose(); } catch { }
        }

        if (!_loopbackCache.TryGetValue(targetPid, out var capturer))
        {
            Serilog.Log.Information("StartAsync: 创建新 LoopbackCapturer PID={Pid}", targetPid);
            capturer = new LoopbackCapturer();
            capturer.Paused = true;

            int pid = targetPid;
            var boundCapturer = capturer;
            float[] appFallbackMono = new float[4096];
            capturer.SamplesAvailable += (_, args) =>
            {
                _appCallbackOwnership.TryRun(boundCapturer, () =>
                {
                    if (_currentPid == pid)
                        _mixer.FeedApp(args.Samples, args.Count);
                });
                if (_aecFallbackPid == pid)
                {
                    int requiredSamples = args.Count;
                    if (requiredSamples > appFallbackMono.Length) appFallbackMono = new float[requiredSamples];
                    _aecReferences.FeedAppReference(pid, appFallbackMono, args);
                }
            };

            capturer.CaptureFailed += (_, msg) =>
            {
                if (!_disposing && _currentPid == pid &&
                    _loopbackCache.TryGetValue(pid, out var active) && ReferenceEquals(active, boundCapturer))
                {
                    RaiseSessionCaptureFailed(boundCapturer, Volatile.Read(ref _writerGeneration), msg);
                }
            };

            try
            {
                await capturer.StartAsync(targetPid).ConfigureAwait(false);
            }
            catch
            {
                try { capturer.Dispose(); } catch { }
                throw;
            }
            if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch)
            {
                try { capturer.Dispose(); } catch { }
                return;
            }
            _loopbackCache[targetPid] = capturer;
            Serilog.Log.Information("StartAsync: LoopbackCapturer 启动完成 PID={Pid}", targetPid);
        }
        else
        {
            Serilog.Log.Information("StartAsync: LoopbackCapturer 缓存命中 PID={Pid}", targetPid);
        }

        if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch) return;

        // 在停监听 / 创建 Writer 之前先校验捕获源存活，避免无谓拆建或留下悬空 Writer。
        if (!capturer.IsAlive)
            throw new InvalidOperationException($"应用音频捕获会话在交接前已停止（PID={targetPid}）。");

        bool monitorStoppedForInit = false;
        VirtualMicWriter? newlyCreatedWriter = null;
        if (!reuseWriter)
        {
            // 先停独立监听再 Reset 混音器，杜绝与 GenerateMonitorStandalone 并发竞态。
            if (_monitor != null)
            {
                await Task.Run(() => _monitor.Stop()).ConfigureAwait(false);
                monitorStoppedForInit = true;
            }
            if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch)
            {
                if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                    await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false);
                return;
            }

            _micCallbackOwnership.Handover(reuseMic ? _micCapture : null, reuseMic ? _mixer.ResetBuffersPreserveMicProcessing : _mixer.Reset);

            Serilog.Log.Information("StartAsync: 初始化 Writer");
            int writerGen = Interlocked.Increment(ref _writerGeneration);
            var writer = new VirtualMicWriter();
            writer.PlaybackStopped += (_, err) => OnWriterPlaybackStopped(writer, writerGen, err);
            try
            {
                await Task.Run(() => writer.Initialize(_mixer)).ConfigureAwait(false);
                if (!writer.IsAlive)
                    throw new InvalidOperationException("VirtualMicWriter 启动后未进入播放状态。");
            }
            catch
            {
                try { await writer.StopAsync().ConfigureAwait(false); } catch { }
                try { writer.Dispose(); } catch { }
                if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                    try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
                throw;
            }
            if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch)
            {
                try { await writer.StopAsync().ConfigureAwait(false); } catch { }
                try { writer.Dispose(); } catch { }
                if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                    try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
                return;
            }
            newlyCreatedWriter = writer;
            Serilog.Log.Information("StartAsync: Writer 初始化完成");
        }

        // 在 Handover 内部原子校验 capturer 存活并发布新 Writer / VbCableActive / App 回调租约，
        // 若交接瞬间 capturer 失效则立即回滚新建 Writer 并按需恢复独立监听，绝不留悬空 Writer。
        bool handoverAborted = false;
        bool capturerDiedBeforeHandover = false;
        lock (_routingSync)
        {
            if (_disposing || _maintenanceSuspended || _routingEpoch != startEpoch)
            {
                handoverAborted = true;
            }
            else if (!capturer.IsAlive)
            {
                capturerDiedBeforeHandover = true;
            }
            else
            {
                if (newlyCreatedWriter != null) _writer = newlyCreatedWriter;
                _mixer.VbCableActive = true;
                _appCallbackOwnership.Handover(capturer, () =>
                {
                    if (_currentPid != targetPid) _mixer.ClearAppBuffer();
                    _mixer.SetAppRouteActive(true);
                    _currentPid = targetPid;
                });
                capturer.Paused = false;
            }
        }

        if (handoverAborted || capturerDiedBeforeHandover)
        {
            if (newlyCreatedWriter != null)
            {
                try { await newlyCreatedWriter.StopAsync().ConfigureAwait(false); } catch { }
                try { newlyCreatedWriter.Dispose(); } catch { }
            }
            if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
            if (capturerDiedBeforeHandover)
                throw new InvalidOperationException($"应用音频捕获会话在交接前已停止（PID={targetPid}）。");
            return;
        }

        if (!reuseMic)
        {
            var next = new MicCapturer();
            var boundMic = next;
            next.SamplesAvailable += OnMicSamplesAvailable;
            next.CaptureFailed += (_, msg) => OnMicCaptureFailed(boundMic, msg);
            _micCallbackOwnership.Handover(next, () =>
            {
                _mixer.ResetMicProcessing();
                Serilog.Log.Information("StartAsync: 创建新 MicCapturer Mic={Mic}", micId);
                _micCapture = next;
                next.Start(micId);
            });
            Serilog.Log.Information("StartAsync: MicCapturer Start 已调用");
        }
        _aecReferences.SetEnabled(true);

        _monitor ??= new MonitorOutput(_mixer);
        _monitor.TargetDeviceId = _monitorDeviceId;
        if (_mixer.MonitorEnabled && !_maintenanceSuspended) await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false);
        Serilog.Log.Information("StartAsync: 全部完成");
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
            Serilog.Log.Information("StartAsync: _gate 已释放");
        }
    }

    public async Task StartMicPassthroughAsync(string micId)
    {
        if (_disposing || _maintenanceSuspended) return;
        int startEpoch;
        int sessionEpoch = Interlocked.Increment(ref _sessionEpoch);
        lock (_routingSync) startEpoch = ++_routingEpoch;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch) return;
            bool reuseWriter = _writer != null && _writer.IsAlive;
            bool reuseMic = _micCapture != null && _micCapture.IsAlive
                            && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);

            await Task.Run(() =>
            {
                PurgeDeadSessions();
                if (!reuseWriter)
                {
                    var oldWriter = _writer;
                    _writer = null;
                    _mixer.VbCableActive = false;
                    if (oldWriter != null)
                    {
                        oldWriter.StopAsync().GetAwaiter().GetResult();
                        oldWriter.Dispose();
                    }
                }
                if (!reuseMic)
                {
                    RevokeMicCallbackOwnership();
                    var oldMic = _micCapture;
                    _micCapture = null;
                    TrackMicDispose(oldMic);
                }
            }).ConfigureAwait(false);
            if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch) return;

            lock (_routingSync)
            {
                if (_disposing || _maintenanceSuspended || _routingEpoch != startEpoch) return;
                _appCallbackOwnership.Handover(null, () =>
                {
                    _currentPid = 0;
                    _mixer.SetAppRouteActive(false);
                });
            }
            int fallbackPid = _aecFallbackPid;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = fallbackPid == 0 || kv.Key != fallbackPid;

            bool monitorStoppedForInit = false;
            if (!reuseWriter)
            {
                // 先停监听再 Reset 混音器，杜绝与 GenerateMonitorStandalone 并发竞态。
                if (_monitor != null)
                {
                    await Task.Run(() => _monitor.Stop()).ConfigureAwait(false);
                    monitorStoppedForInit = true;
                }
                if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch)
                {
                    if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                        try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
                    return;
                }
                _micCallbackOwnership.Handover(reuseMic ? _micCapture : null, reuseMic ? _mixer.ResetBuffersPreserveMicProcessing : _mixer.Reset);

                int writerGen = Interlocked.Increment(ref _writerGeneration);
                var writer = new VirtualMicWriter();
                writer.PlaybackStopped += (_, err) => OnWriterPlaybackStopped(writer, writerGen, err);
                try
                {
                    await Task.Run(() => writer.Initialize(_mixer)).ConfigureAwait(false);
                    if (!writer.IsAlive)
                        throw new InvalidOperationException("VirtualMicWriter 启动后未进入播放状态。");
                }
                catch
                {
                    try { await writer.StopAsync().ConfigureAwait(false); } catch { }
                    try { writer.Dispose(); } catch { }
                    if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                        try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
                    throw;
                }
                if (_disposing || _maintenanceSuspended || Volatile.Read(ref _routingEpoch) != startEpoch)
                {
                    try { await writer.StopAsync().ConfigureAwait(false); } catch { }
                    try { writer.Dispose(); } catch { }
                    if (monitorStoppedForInit && _mixer.MonitorEnabled && !_disposing && !_maintenanceSuspended && _monitor != null)
                        try { await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false); } catch { }
                    return;
                }
                _writer = writer;
            }
            _mixer.VbCableActive = true;

            if (!reuseMic)
            {
                var next = new MicCapturer();
                var boundMic = next;
                next.SamplesAvailable += OnMicSamplesAvailable;
                next.CaptureFailed += (_, msg) => OnMicCaptureFailed(boundMic, msg);
                _micCallbackOwnership.Handover(next, () =>
                {
                    _mixer.ResetMicProcessing();
                    _micCapture = next;
                    next.Start(micId);
                });
            }
            _aecReferences.SetEnabled(true);

            _monitor ??= new MonitorOutput(_mixer);
            _monitor.TargetDeviceId = _monitorDeviceId;
            if (_mixer.MonitorEnabled && !_maintenanceSuspended) await Task.Run(_monitor.EnsureStarted).ConfigureAwait(false);

            Serilog.Log.Information("PipelineManager: 麦克风直通已启动（无音频源）Mic={Mic}", micId);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        if (_disposing) return;
        int stopEpoch = StopAppRouteLocked();
        Interlocked.Increment(ref _sessionEpoch);
        Interlocked.Increment(ref _writerGeneration);
        Serilog.Log.Information("StopAsync: 等待 _gate");
        bool gateAcquired = false;
        try
        {
        await _gate.WaitAsync().ConfigureAwait(false);
        gateAcquired = true;
        Serilog.Log.Information("StopAsync: _gate 获取成功");
        // 若排队等待期间已有更新的 StartAsync 接管了路由代次，旧 StopAsync 不覆盖新 Start。
        if (_disposing || Volatile.Read(ref _routingEpoch) != stopEpoch) return;
        var oldWriter = _writer;
        _writer = null;
        _mixer.VbCableActive = false;
        if (oldWriter != null)
        {
            await oldWriter.StopAsync().ConfigureAwait(false);
            oldWriter.Dispose();
        }

        bool keepForMonitor = _mixer.MonitorEnabled && !_maintenanceSuspended;

        if (keepForMonitor)
        {
            int fallbackPid = _micCapture != null ? _aecFallbackPid : 0;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = fallbackPid == 0 || kv.Key != fallbackPid;
            var mon = _monitor;
            if (mon != null) await Task.Run(mon.EnsureStarted).ConfigureAwait(false);
        }
        else
        {
            var monStop = _monitor;
            if (monStop != null) await Task.Run(monStop.Stop).ConfigureAwait(false);
            _aecFallbackPid = 0;
            _aecReferences.SwitchAppFallbackPid(0);
            foreach (var capturer in _loopbackCache.Values)
                capturer.Paused = true;
            RevokeMicCallbackOwnership();
            var oldMic = _micCapture;
            _micCapture = null;
            TrackMicDispose(oldMic);
            _aecReferences.SetEnabled(false);
            WaveformAnalyzer.Clear();
            SpectrumAnalyzer.Clear();
        }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
            Serilog.Log.Information("StopAsync: _gate 已释放");
        }
    }

    public void EndServiceRestartMaintenance() => _maintenanceSuspended = false;

    public async Task<bool> StopAllForServiceRestartAsync()
    {
        if (_disposing) return false;
        // 立刻进入服务重启维护态，阻止在途或后续的 Start/监听/直通在重启窗口重新打开音频流。
        _maintenanceSuspended = true;
        StopAppRouteLocked();
        Interlocked.Increment(ref _sessionEpoch);
        Interlocked.Increment(ref _writerGeneration);
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing) return false;
            StopAppRouteLocked();
            var oldWriter = _writer;
            _writer = null;
            _mixer.VbCableActive = false;
            if (oldWriter != null)
            {
                await oldWriter.StopAsync().ConfigureAwait(false);
                oldWriter.Dispose();
            }

            if (_monitor != null) await Task.Run(_monitor.Stop).ConfigureAwait(false);

            RevokeMicCallbackOwnership();
            var oldMic = _micCapture;
            _micCapture = null;
            TrackMicDispose(oldMic);
            bool micsDrained = await DrainPendingMicDisposesAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

            _aecFallbackPid = 0;
            _aecReferences.SwitchAppFallbackPid(0);
            foreach (var kv in _loopbackCache.ToArray())
            {
                if (_loopbackCache.TryRemove(kv))
                    await Task.Run(() => { try { kv.Value.Dispose(); } catch { } }).ConfigureAwait(false);
            }

            bool refsStopped = await _aecReferences.StopAndWaitAsync().ConfigureAwait(false);
            bool peakStopped = await PeakMonitor.StopAsync().ConfigureAwait(false);
            if (!refsStopped || !peakStopped || !micsDrained)
                Serilog.Log.Warning("StopAllForServiceRestartAsync: 部分后台会话在超时前未完全退出 (refs={Refs} peak={Peak} mics={Mics})",
                    refsStopped, peakStopped, micsDrained);
            _mixer.ClearMonitorBuffer();
            WaveformAnalyzer.Clear();
            SpectrumAnalyzer.Clear();
            return refsStopped && peakStopped && micsDrained;
        }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    public void StopAppOnly()
    {
        StopAppRouteLocked();
        int fallbackPid = (!_maintenanceSuspended && _micCapture != null) ? _aecFallbackPid : 0;
        foreach (var kv in _loopbackCache)
            kv.Value.Paused = fallbackPid == 0 || kv.Key != fallbackPid;
    }

    /// <summary>
    /// 在 StopAppOnly 之后进入 _gate 确认 Writer 与 Mic 未因中途切麦/启写中止而被拆空；
    /// 若已健康则立刻返回 true，否则使用当前选定 micId 补齐直通流，避免静音“假直通”。
    /// </summary>
    internal async Task<bool> EnsurePassthroughReadyAsync(string? micId)
    {
        if (_disposing || _maintenanceSuspended) return false;
        bool needRepair = false;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || _maintenanceSuspended) return false;
            if (_currentPid != 0) return false; // 已被更新的 StartAsync 接管
            if (_writer != null && _writer.IsAlive && _micCapture != null)
                return true;
            needRepair = !string.IsNullOrEmpty(micId);
        }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (gateAcquired) _gate.Release();
        }

        if (!needRepair) return false;
        await StartMicPassthroughAsync(micId!).ConfigureAwait(false);
        return IsWriterActive && _micCapture != null;
    }

    public async void ResumeLoopbackForAec(int targetPid)
    {
        if (_disposing || _maintenanceSuspended) return;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || _maintenanceSuspended) return;
            _aecReferences.SwitchAppFallbackPid(targetPid);
            _aecFallbackPid = targetPid;
            int fallbackPid = targetPid;
            foreach (var kv in _loopbackCache)
                kv.Value.Paused = kv.Key != fallbackPid;

            if (!_loopbackCache.TryGetValue(targetPid, out var capturer) || !capturer.IsAlive)
            {
                if (capturer != null && _loopbackCache.TryRemove(new KeyValuePair<int, LoopbackCapturer>(targetPid, capturer)))
                    try { capturer.Dispose(); } catch { }
                capturer = new LoopbackCapturer();
                capturer.Paused = false;
                int pid = targetPid;
                var boundCapturer = capturer;
                float[] appFallbackMono = new float[4096];
                capturer.SamplesAvailable += (_, args) =>
                {
                    _appCallbackOwnership.TryRun(boundCapturer, () =>
                    {
                        if (_currentPid == pid)
                            _mixer.FeedApp(args.Samples, args.Count);
                    });
                    if (_aecFallbackPid == pid)
                    {
                        int requiredSamples = args.Count;
                        if (requiredSamples > appFallbackMono.Length) appFallbackMono = new float[requiredSamples];
                        _aecReferences.FeedAppReference(pid, appFallbackMono, args);
                    }
                };
                capturer.CaptureFailed += (_, msg) =>
                {
                    if (!_disposing && _currentPid == pid &&
                        _loopbackCache.TryGetValue(pid, out var active) && ReferenceEquals(active, boundCapturer))
                    {
                        RaiseSessionCaptureFailed(boundCapturer, Volatile.Read(ref _writerGeneration), msg);
                    }
                };
                try
                {
                    await capturer.StartAsync(targetPid).ConfigureAwait(false);
                }
                catch
                {
                    try { capturer.Dispose(); } catch { }
                    throw;
                }
                if (_disposing || _maintenanceSuspended)
                {
                    try { capturer.Dispose(); } catch { }
                    return;
                }
                _loopbackCache[targetPid] = capturer;
                Serilog.Log.Information("ResumeLoopbackForAec: 创建新 LoopbackCapturer PID={Pid}", targetPid);
            }
            else
            {
                capturer.Paused = false;
                Serilog.Log.Information("ResumeLoopbackForAec: 恢复 LoopbackCapturer PID={Pid}", targetPid);
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "ResumeLoopbackForAec: 恢复失败 PID={Pid}", targetPid);
        }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    public async Task EnsureMonitorRunningAsync(string micId)
    {
        if (_disposing || _maintenanceSuspended) return;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || _maintenanceSuspended || !_mixer.MonitorEnabled) return;

            if (_mixer.VbCableActive)
            {
                _monitor ??= new MonitorOutput(_mixer);
                _monitor.TargetDeviceId = _monitorDeviceId;
                var mon1 = _monitor;
                if (mon1 != null) await Task.Run(mon1.EnsureStarted).ConfigureAwait(false);
                return;
            }

            bool micAlive = _micCapture != null && _micCapture.IsAlive
                            && string.Equals(_micCapture.CurrentDeviceId, micId, StringComparison.Ordinal);
            if (!micAlive && !string.IsNullOrEmpty(micId))
            {
                RevokeMicCallbackOwnership();
                var oldMic = _micCapture;
                _micCapture = null;
                TrackMicDispose(oldMic);
                var next = new MicCapturer();
                var boundMic = next;
                next.SamplesAvailable += OnMicSamplesAvailable;
                next.CaptureFailed += (_, msg) => OnMicCaptureFailed(boundMic, msg);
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
            if (mon2 != null) await Task.Run(mon2.EnsureStarted).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
        }
    }

    public async Task StopMonitorStandaloneAsync()
    {
        if (_disposing) return;
        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            if (_disposing || _mixer.VbCableActive || _mixer.MonitorEnabled) return;
            if (_monitor != null) await Task.Run(_monitor.Stop).ConfigureAwait(false);
            RevokeMicCallbackOwnership();
            var oldMic = _micCapture;
            _micCapture = null;
            TrackMicDispose(oldMic);
            PeakMonitor.SetRunningMic(null);
            _aecReferences.SetEnabled(false);
            WaveformAnalyzer.Clear();
            SpectrumAnalyzer.Clear();
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (gateAcquired) _gate.Release();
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
            if (_loopbackCache.TryRemove(pid, out var deadCapturer))
                try { deadCapturer.Dispose(); } catch { }
            if (_aecFallbackPid == pid)
            {
                _aecFallbackPid = 0;
                _aecReferences.SwitchAppFallbackPid(0);
            }
        }
    }

    private void DisposeOwnedResourcesLocked()
    {
        _appCallbackOwnership.Revoke();
        RevokeMicCallbackOwnership();
        var writer = _writer;
        _writer = null;
        _mixer.VbCableActive = false;
        if (writer != null)
        {
            try { writer.Stop(); } catch { }
            try { writer.Dispose(); } catch { }
        }

        try { _monitor?.Dispose(); } catch { }
        _monitor = null;

        foreach (var kv in _loopbackCache.ToArray())
        {
            if (_loopbackCache.TryRemove(kv))
                try { kv.Value.Dispose(); } catch { }
        }

        try { _aecReferences.Dispose(); } catch { }

        try { _micCapture?.Dispose(); } catch { }
        _micCapture = null;

        try { _mixer.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;
        StopAppRouteLocked();
        Interlocked.Increment(ref _writerGeneration);

        // 原子关闭协议：立刻拒绝新请求、取消所有已排队等待者；
        // 若当前空闲则立刻释放全部资源，若存在唯一活跃持有者则由其在 Release() 时保证恰好释放一次。
        _gate.BeginClose(DisposeOwnedResourcesLocked);
    }
}