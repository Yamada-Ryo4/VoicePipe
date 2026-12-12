using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Collections.Generic;

namespace VoicePipe.Audio;

/// <summary>监听输出可选的播放设备信息（Id 用于持久化/选择，Name 用于显示）。</summary>
public record RenderDeviceInfo(string Id, string Name);

public enum MonitorPlaybackState
{
    Stopped = 0,
    Starting = 1,
    Playing = 2,
    Recovering = 3,
    Failed = 4
}

internal interface IMonitorWavePlayer : IDisposable
{
    PlaybackState PlaybackState { get; }
    event EventHandler<StoppedEventArgs>? PlaybackStopped;
    void Init(IWaveProvider provider);
    void Play();
    void Stop();
}

internal interface IMonitorDeviceResolver
{
    RenderDeviceInfo? ResolveExplicit(string deviceId);
    RenderDeviceInfo? ResolveDefault();
    IMonitorWavePlayer CreatePlayer(RenderDeviceInfo device, int latencyMs);
}

internal sealed class WasapiMonitorWavePlayer : IMonitorWavePlayer
{
    private readonly MMDevice _device;
    private readonly WasapiOut _wasapiOut;

    public WasapiMonitorWavePlayer(MMDevice device, int latencyMs)
    {
        _device = device;
        _wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
    }

    public PlaybackState PlaybackState => _wasapiOut.PlaybackState;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped
    {
        add => _wasapiOut.PlaybackStopped += value;
        remove => _wasapiOut.PlaybackStopped -= value;
    }

    public void Init(IWaveProvider provider) => _wasapiOut.Init(provider);
    public void Play() => _wasapiOut.Play();
    public void Stop() => _wasapiOut.Stop();

    public void Dispose()
    {
        try { _wasapiOut.Stop(); } catch { }
        try { _wasapiOut.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}

internal sealed class WasapiMonitorDeviceResolver : IMonitorDeviceResolver
{
    internal static readonly WasapiMonitorDeviceResolver Instance = new();

    public RenderDeviceInfo? ResolveExplicit(string deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            if (dev == null || dev.State != DeviceState.Active) return null;
            return new RenderDeviceInfo(dev.ID, dev.FriendlyName);
        }
        catch
        {
            return null;
        }
    }

    public RenderDeviceInfo? ResolveDefault()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (dev == null || dev.State != DeviceState.Active) return null;
            return new RenderDeviceInfo(dev.ID, dev.FriendlyName);
        }
        catch
        {
            return null;
        }
    }

    public IMonitorWavePlayer CreatePlayer(RenderDeviceInfo deviceInfo, int latencyMs)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(deviceInfo.Id);
        if (device == null || device.State != DeviceState.Active)
        {
            try { device?.Dispose(); } catch { }
            throw new InvalidOperationException($"Monitor device unavailable: {deviceInfo.Name}");
        }
        // 激活前末道 fail-closed 硬校验：无法确认非 VB-Cable（含驱动硬件 ID 元数据不可读）时拒绝激活。
        if (VirtualMicWriter.IsVirtualCableRenderDevice(device.FriendlyName, device.ID, failClosedOnUnreadableMetadata: true))
        {
            try { device.Dispose(); } catch { }
            throw new InvalidOperationException($"Refused to activate virtual/unverified cable endpoint for monitor: {deviceInfo.Name}");
        }
        try
        {
            return new WasapiMonitorWavePlayer(device, latencyMs);
        }
        catch
        {
            try { device.Dispose(); } catch { }
            throw;
        }
    }
}

/// <summary>
/// 本地监听输出：把 AudioMixEngine 生成的监听信号回放到物理播放设备（耳机/扬声器）。
///
/// 并发与隔离设计：
/// - 所有生命周期操作（Start / EnsureStarted / TargetDevice / Escalate / Recover / Stop / Dispose）
///   均由单一串行执行闸门 _lifecycleGate 保护，同一时刻绝不存在并发 Init/Play 与 Stop/Dispose 竞态；
/// - 音频回调 MonitorProvider.Read 与 PlaybackStopped 永不获取 _lifecycleGate，杜绝与停机互等死锁；
/// - 每个播放会话由 MonitorSessionHolder 独占单次释放权与独立欠载计数；
/// - 四重硬隔离 VB-Cable（列表/解析/复用/激活，结合 PnP 硬件元数据 fail-closed）。
/// </summary>
public sealed class MonitorOutput : IDisposable
{
    internal static readonly int[] LatencyTiersMs = { 15, 30, 50 };
    private const int MaxRecoveryAttempts = 5;
    private const int UnderrunEscalationThreshold = 12;
    internal const int HealthyReadsBeforeBudgetReset = 10;

    private sealed class MonitorSessionHolder
    {
        public readonly IMonitorWavePlayer Player;
        public readonly RenderDeviceInfo Device;
        public readonly int Generation;
        public readonly int LatencyMs;
        private int _consecutiveUnderruns;
        private int _consecutiveHealthyReads;
        private int _disposed;

        public MonitorSessionHolder(IMonitorWavePlayer player, RenderDeviceInfo device, int generation, int latencyMs)
        {
            Player = player;
            Device = device;
            Generation = generation;
            LatencyMs = latencyMs;
        }

        public int RecordUnderrun()
        {
            Volatile.Write(ref _consecutiveHealthyReads, 0);
            return Interlocked.Increment(ref _consecutiveUnderruns);
        }

        public int RecordHealthyRead()
        {
            Volatile.Write(ref _consecutiveUnderruns, 0);
            return Interlocked.Increment(ref _consecutiveHealthyReads);
        }

        public void ClearUnderruns() => Volatile.Write(ref _consecutiveUnderruns, 0);

        public void StopAndDisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Player.Stop(); } catch { }
            try { Player.Dispose(); } catch { }
        }
    }

    private readonly AudioMixEngine _engine;
    private readonly IMonitorDeviceResolver _resolver;
    private readonly int _recoveryDelayMs;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private MonitorSessionHolder? _activeSession;
    private volatile bool _disposed;
    private volatile bool _shouldRun;
    private int _sessionGeneration;
    private int _recoveryAttempts;
    private int _latencyTierIndex;
    private int _state;
    private int _activeLatencyMs;
    private string? _lastFailedRouteKey;

    private readonly object _targetSync = new();
    private string _targetDeviceId = "";
    private int _targetDeviceEpoch;
    private int _appliedTargetEpoch;

    public MonitorPlaybackState State => (MonitorPlaybackState)Volatile.Read(ref _state);
    public int ActiveLatencyMs => Volatile.Read(ref _activeLatencyMs);
    internal string? ActiveDeviceId => Volatile.Read(ref _activeSession)?.Device.Id;

    public string TargetDeviceId
    {
        get { lock (_targetSync) return _targetDeviceId; }
        set
        {
            var requested = value ?? "";
            int epoch;
            lock (_targetSync)
            {
                if (string.Equals(requested, _targetDeviceId, StringComparison.Ordinal)) return;
                _targetDeviceId = requested;
                epoch = ++_targetDeviceEpoch;
            }
            _ = Task.Run(() => ApplyTargetDevice(epoch));
        }
    }

    private (string TargetId, int Epoch) ReadTargetSnapshot()
    {
        lock (_targetSync) return (_targetDeviceId, _targetDeviceEpoch);
    }

    private void ApplyTargetDevice(int epoch)
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            var (_, latestEpoch) = ReadTargetSnapshot();
            if (_disposed || epoch != latestEpoch || _appliedTargetEpoch == epoch) return;
            _latencyTierIndex = 0;
            Volatile.Write(ref _recoveryAttempts, 0);
            _lastFailedRouteKey = null;
            if (_shouldRun || _activeSession != null)
                RestartSerialized();
        }
        finally { _lifecycleGate.Release(); }
    }

    public MonitorOutput(AudioMixEngine engine)
        : this(engine, WasapiMonitorDeviceResolver.Instance, recoveryDelayMs: 1500)
    {
    }

    internal MonitorOutput(AudioMixEngine engine, IMonitorDeviceResolver resolver, int recoveryDelayMs = 100)
    {
        _engine = engine;
        _resolver = resolver;
        _recoveryDelayMs = Math.Max(10, recoveryDelayMs);
    }

    public void Start()
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            if (_disposed) return;
            _shouldRun = true;
            Volatile.Write(ref _recoveryAttempts, 0);
            _lastFailedRouteKey = null;
            RestartSerialized();
        }
        finally { _lifecycleGate.Release(); }
    }

    /// <summary>
    /// 幂等启动：已在运行且设备匹配且播放健康时直接复用；否则重建。
    /// 若用户未显式换设备且之前对同一路由已耗尽重试，定时路由复核不绕过预算。
    /// </summary>
    public void EnsureStarted() => EnsureStartedCore(fromPeriodicRouteCheck: false);

    /// <summary>供定时刷新调用：仅在系统默认设备实际切换时重连，绝不绕过已耗尽的失败预算。</summary>
    internal void RefreshDefaultRouteIfChanged() => EnsureStartedCore(fromPeriodicRouteCheck: true);

    private void EnsureStartedCore(bool fromPeriodicRouteCheck)
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            if (_disposed) return;
            if (fromPeriodicRouteCheck && !_shouldRun) return;
            _shouldRun = true;

            var session = _activeSession;
            var (targetId, _) = ReadTargetSnapshot();
            bool defaultRequested = string.IsNullOrEmpty(targetId);
            RenderDeviceInfo? currentDefault = defaultRequested ? _resolver.ResolveDefault() : null;

            if (fromPeriodicRouteCheck)
            {
                if (!defaultRequested) return;
                string routeKey = currentDefault?.Id ?? "(none)";
                if (State is MonitorPlaybackState.Failed or MonitorPlaybackState.Recovering &&
                    string.Equals(_lastFailedRouteKey, routeKey, StringComparison.Ordinal))
                    return;
            }

            if (session != null && State == MonitorPlaybackState.Playing)
            {
                bool alive = false;
                try { alive = session.Player.PlaybackState == PlaybackState.Playing; } catch { alive = false; }
                if (alive && !VirtualMicWriter.IsVirtualCableRenderDevice(session.Device.Name, session.Device.Id, failClosedOnUnreadableMetadata: true))
                {
                    if (defaultRequested)
                    {
                        if (currentDefault != null &&
                            string.Equals(currentDefault.Id, session.Device.Id, StringComparison.Ordinal) &&
                            !VirtualMicWriter.IsVirtualCableRenderDevice(currentDefault.Name, currentDefault.Id, failClosedOnUnreadableMetadata: true))
                            return;
                    }
                    else if (string.Equals(session.Device.Id, targetId, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
            }

            if (fromPeriodicRouteCheck)
            {
                _latencyTierIndex = 0;
                Volatile.Write(ref _recoveryAttempts, 0);
            }
            else if (State is MonitorPlaybackState.Stopped or MonitorPlaybackState.Failed)
            {
                _latencyTierIndex = 0;
                Volatile.Write(ref _recoveryAttempts, 0);
                _lastFailedRouteKey = null;
            }
            RestartSerialized();
        }
        finally { _lifecycleGate.Release(); }
    }

    // 必须在持有 _lifecycleGate 时调用。整个 Stop(old) -> Create/Init/Play(new) 串行完成，绝无并发停机竞态。
    private void RestartSerialized(int? expectedGeneration = null)
    {
        if (_disposed || !_shouldRun) return;
        if (expectedGeneration.HasValue && Volatile.Read(ref _sessionGeneration) != expectedGeneration.Value)
            return;

        StopSessionSerialized(resetShouldRun: false);
        int startGen = Volatile.Read(ref _sessionGeneration);
        Volatile.Write(ref _state, (int)MonitorPlaybackState.Starting);

        var (requestedId, targetEpoch) = ReadTargetSnapshot();
        if (_appliedTargetEpoch != targetEpoch)
        {
            // 若旧路由的恢复任务先于 ApplyTargetDevice 拿到闸门，立刻为新目标重置延迟档与失败预算。
            _appliedTargetEpoch = targetEpoch;
            _latencyTierIndex = 0;
            Volatile.Write(ref _recoveryAttempts, 0);
            _lastFailedRouteKey = null;
        }
        RenderDeviceInfo? resolved;
        if (!string.IsNullOrEmpty(requestedId))
        {
            // 先做非 fail-closed 拦截（缓存 VB-Cable ID 或可读 PnP 驱动元数据明确指向虚拟线时立刻拒绝）；
            // 离线/临时缺失注册表属性的显式设备交由 ResolveExplicit 进入等待恢复，绝不误判为虚拟线永久 Failed。
            if (VirtualMicWriter.IsVirtualCableRenderDevice(null, requestedId, failClosedOnUnreadableMetadata: false))
            {
                Serilog.Log.Error("MonitorOutput: 拒绝把虚拟麦克风端点作为监听目标 ({Id})", requestedId);
                _lastFailedRouteKey = requestedId;
                Volatile.Write(ref _state, (int)MonitorPlaybackState.Failed);
                return;
            }
            resolved = _resolver.ResolveExplicit(requestedId);
            if (resolved == null)
            {
                Serilog.Log.Warning("MonitorOutput: 指定监听设备离线或不可用 ({Id})，等待恢复而不静默切到外放", requestedId);
                _lastFailedRouteKey = requestedId;
                ScheduleRecoverySerialized();
                return;
            }
        }
        else
        {
            resolved = _resolver.ResolveDefault();
            if (resolved == null)
            {
                Serilog.Log.Warning("MonitorOutput: 未找到可用默认播放设备，等待恢复");
                _lastFailedRouteKey = "(none)";
                ScheduleRecoverySerialized();
                return;
            }
        }

        if (VirtualMicWriter.IsVirtualCableRenderDevice(resolved.Name, resolved.Id, failClosedOnUnreadableMetadata: true))
        {
            Serilog.Log.Warning("MonitorOutput: 拦截向虚拟麦克风/未验证端点输出本地监听 ({Name} / {Id})", resolved.Name, resolved.Id);
            _lastFailedRouteKey = resolved.Id;
            Volatile.Write(ref _state, (int)MonitorPlaybackState.Failed);
            return;
        }

        int startTier = Math.Clamp(_latencyTierIndex, 0, LatencyTiersMs.Length - 1);
        Exception? lastError = null;
        for (int tier = startTier; tier < LatencyTiersMs.Length; tier++)
        {
            int latencyMs = LatencyTiersMs[tier];
            MonitorSessionHolder? holder = null;
            IMonitorWavePlayer? rawPlayer = null;
            try
            {
                int playGen = Interlocked.Increment(ref _sessionGeneration);
                rawPlayer = _resolver.CreatePlayer(resolved, latencyMs);
                holder = new MonitorSessionHolder(rawPlayer, resolved, playGen, latencyMs);
                var boundHolder = holder;

                rawPlayer.PlaybackStopped += (_, e) => OnPlayerStopped(boundHolder, e.Exception);
                rawPlayer.Init(new MonitorProvider(
                    _engine,
                    () => OnMonitorUnderrun(boundHolder),
                    () => OnMonitorHealthyRead(boundHolder)));

                _activeSession = holder;
                _lastFailedRouteKey = null;
                Volatile.Write(ref _activeLatencyMs, latencyMs);
                Volatile.Write(ref _state, (int)MonitorPlaybackState.Playing);

                rawPlayer.Play();
                _latencyTierIndex = tier;
                Serilog.Log.Information("MonitorOutput: 本地监听已启动 设备={Name} 延迟档={Latency}ms", resolved.Name, latencyMs);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (holder != null)
                {
                    if (ReferenceEquals(_activeSession, holder))
                    {
                        _activeSession = null;
                        Volatile.Write(ref _activeLatencyMs, 0);
                        Volatile.Write(ref _state, (int)MonitorPlaybackState.Starting);
                    }
                    holder.StopAndDisposeOnce();
                }
                else if (rawPlayer != null)
                {
                    try { rawPlayer.Stop(); } catch { }
                    try { rawPlayer.Dispose(); } catch { }
                }
                Serilog.Log.Warning(ex, "MonitorOutput: 设备 {Name} 在 {Latency}ms 延迟档启动失败，尝试升档回退", resolved.Name, latencyMs);
            }
        }

        Serilog.Log.Warning(lastError, "MonitorOutput: 设备 {Name} 所有延迟档均启动失败，计划重连", resolved.Name);
        _lastFailedRouteKey = resolved.Id;
        ScheduleRecoverySerialized();
    }

    private void OnMonitorHealthyRead(MonitorSessionHolder holder)
    {
        if (holder.Generation != Volatile.Read(ref _sessionGeneration)) return;
        // 需连续 >= HealthyReadsBeforeBudgetReset 次健康读取才重置失败预算，
        // 避免 NAudio PlayThread 在 AudioClient.Start() 前的首帧 FillBuffer 预填击穿 MaxRecoveryAttempts。
        if (holder.RecordHealthyRead() >= HealthyReadsBeforeBudgetReset)
            Interlocked.Exchange(ref _recoveryAttempts, 0);
    }

    // 音频播放回调永不获取 _lifecycleGate；仅更新会话局部计数并异步派发升档。
    private void OnMonitorUnderrun(MonitorSessionHolder holder)
    {
        if (holder.Generation != Volatile.Read(ref _sessionGeneration)) return;
        if (holder.RecordUnderrun() != UnderrunEscalationThreshold) return;
        _ = Task.Run(() => EscalateLatencyBackground(holder));
    }

    private void EscalateLatencyBackground(MonitorSessionHolder holder)
    {
        if (_disposed || holder.Generation != Volatile.Read(ref _sessionGeneration)) return;
        _lifecycleGate.Wait();
        try
        {
            if (_disposed || !_shouldRun || !ReferenceEquals(_activeSession, holder) ||
                holder.Generation != Volatile.Read(ref _sessionGeneration))
                return;
            if (_latencyTierIndex >= LatencyTiersMs.Length - 1) return;
            _latencyTierIndex++;
            holder.ClearUnderruns();
            Serilog.Log.Warning("MonitorOutput: 持续欠载，自动升档监听延迟至 {Latency}ms", LatencyTiersMs[_latencyTierIndex]);
            RestartSerialized(expectedGeneration: holder.Generation);
        }
        finally { _lifecycleGate.Release(); }
    }

    private void OnPlayerStopped(MonitorSessionHolder holder, Exception? ex)
    {
        if (holder.Generation != Volatile.Read(ref _sessionGeneration)) return;
        _ = Task.Run(() => HandlePlayerStoppedBackground(holder, ex));
    }

    private void HandlePlayerStoppedBackground(MonitorSessionHolder holder, Exception? ex)
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            if (_disposed || !_shouldRun || !ReferenceEquals(_activeSession, holder) ||
                holder.Generation != Volatile.Read(ref _sessionGeneration))
                return;
            _activeSession = null;
            Volatile.Write(ref _activeLatencyMs, 0);
            _lastFailedRouteKey = holder.Device.Id;
            if (_latencyTierIndex < LatencyTiersMs.Length - 1 && ex != null)
                _latencyTierIndex++;
            holder.StopAndDisposeOnce();
            bool willRecover = ScheduleRecoverySerialized();
            Serilog.Log.Warning(ex, "MonitorOutput: 监听播放意外停止（recover={Recover}）", willRecover);
        }
        finally { _lifecycleGate.Release(); }
    }

    private bool ScheduleRecoverySerialized()
    {
        if (_disposed || !_shouldRun)
        {
            Volatile.Write(ref _state, (int)MonitorPlaybackState.Stopped);
            return false;
        }
        int attempt = Interlocked.Increment(ref _recoveryAttempts);
        if (attempt > MaxRecoveryAttempts)
        {
            Volatile.Write(ref _state, (int)MonitorPlaybackState.Failed);
            return false;
        }
        int myGen = Interlocked.Increment(ref _sessionGeneration);
        Volatile.Write(ref _state, (int)MonitorPlaybackState.Recovering);
        int delay = _recoveryDelayMs;
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (_disposed || Volatile.Read(ref _sessionGeneration) != myGen) return;
            _lifecycleGate.Wait();
            try
            {
                if (_disposed || !_shouldRun || Volatile.Read(ref _sessionGeneration) != myGen) return;
                RestartSerialized(expectedGeneration: myGen);
            }
            finally { _lifecycleGate.Release(); }
        });
        return true;
    }

    public static List<RenderDeviceInfo> GetAvailableRenderDevices()
    {
        var result = new List<RenderDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var col = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int i = 0; i < col.Count; i++)
            {
                using var dev = col[i];
                if (VirtualMicWriter.IsVirtualCableRenderDevice(dev.FriendlyName, dev.ID, failClosedOnUnreadableMetadata: true))
                    continue;
                result.Add(new RenderDeviceInfo(dev.ID, dev.FriendlyName));
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "MonitorOutput: 枚举播放设备失败");
        }
        return result;
    }

    public void Stop()
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            StopSessionSerialized(resetShouldRun: true);
        }
        finally { _lifecycleGate.Release(); }
    }

    private void StopSessionSerialized(bool resetShouldRun)
    {
        if (resetShouldRun)
        {
            _shouldRun = false;
            _latencyTierIndex = 0;
            Volatile.Write(ref _recoveryAttempts, 0);
            _lastFailedRouteKey = null;
        }
        Interlocked.Increment(ref _sessionGeneration);
        var old = _activeSession;
        _activeSession = null;
        Volatile.Write(ref _activeLatencyMs, 0);
        Volatile.Write(ref _state, (int)MonitorPlaybackState.Stopped);
        old?.StopAndDisposeOnce();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _lifecycleGate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            StopSessionSerialized(resetShouldRun: true);
        }
        finally { _lifecycleGate.Release(); }
    }

    private sealed class MonitorProvider : IWaveProvider
    {
        private readonly AudioMixEngine _engine;
        private readonly Action _onUnderrun;
        private readonly Action _onHealthyRead;
        private float[] _temp = new float[6000];
        private float _lastOutL;
        private float _lastOutR;
        private bool _hasObservedAnySamples;

        public MonitorProvider(AudioMixEngine engine, Action onUnderrun, Action onHealthyRead)
        {
            _engine = engine;
            _onUnderrun = onUnderrun;
            _onHealthyRead = onHealthyRead;
        }

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);

        public int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count)
                throw new ArgumentOutOfRangeException(nameof(count), "Monitor read range exceeds destination buffer.");
            int alignedBytes = count & ~7;
            int samplesNeeded = alignedBytes / 4;
            if (samplesNeeded == 0)
            {
                if (count > 0) Array.Clear(buffer, offset, count);
                return count;
            }
            if (_temp.Length < samplesNeeded) _temp = new float[samplesNeeded];

            if (_engine.VbCableActive)
            {
                int got = _engine.ReadMonitorSamples(_temp, 0, samplesNeeded);
                if (got > 0) _hasObservedAnySamples = true;
                if (got < samplesNeeded)
                {
                    if (_engine.MonitorEnabled && _hasObservedAnySamples)
                        _onUnderrun();
                    int fadeStart = got;
                    float tailL = got >= 2 ? _temp[got - 2] : _lastOutL;
                    float tailR = got >= 2 ? _temp[got - 1] : _lastOutR;
                    int remainFrames = (samplesNeeded - fadeStart) / 2;
                    int fadeFrames = Math.Min(remainFrames, 32);
                    for (int f = 0; f < fadeFrames; f++)
                    {
                        float gain = 1f - (f + 1f) / (fadeFrames + 1f);
                        _temp[fadeStart + f * 2] = tailL * gain;
                        _temp[fadeStart + f * 2 + 1] = tailR * gain;
                    }
                    int zeroStart = fadeStart + fadeFrames * 2;
                    if (zeroStart < samplesNeeded)
                        Array.Clear(_temp, zeroStart, samplesNeeded - zeroStart);
                }
                else
                {
                    _onHealthyRead();
                }
            }
            else
            {
                _engine.GenerateMonitorStandalone(_temp, samplesNeeded);
                _hasObservedAnySamples = true;
                _onHealthyRead();
            }

            if (samplesNeeded >= 2)
            {
                _lastOutL = _temp[samplesNeeded - 2];
                _lastOutR = _temp[samplesNeeded - 1];
            }

            unsafe
            {
                fixed (byte* ptr = &buffer[offset])
                {
                    float* fptr = (float*)ptr;
                    for (int i = 0; i < samplesNeeded; i++) fptr[i] = _temp[i];
                }
            }
            if (alignedBytes < count)
                Array.Clear(buffer, offset + alignedBytes, count - alignedBytes);
            return count;
        }
    }
}
