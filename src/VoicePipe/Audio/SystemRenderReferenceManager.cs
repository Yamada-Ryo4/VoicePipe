using NAudio.CoreAudioApi;

namespace VoicePipe.Audio;

/// <summary>
/// Provides one causally ordered physical render reference. A broad process-loopback
/// reference is deliberately opt-in and is never mixed with an endpoint reference.
/// </summary>
internal sealed class SystemRenderReferenceManager : IAecReferenceProvider, IDisposable
{
    private static readonly string[] ExcludedMarkers =
    {
        "CABLE Input", "CABLE-A Input", "CABLE-B Input", "VB-Audio", "VoiceMeeter Input",
        "VoiceMeeter Aux Input", "Virtual Desktop Audio", "Virtual Audio Cable", "网易虚拟音频设备",
        "NGENUITY", "DeskIn"
    };

    private readonly object _sync = new();
    private readonly bool _automaticCapture;

    public SystemRenderReferenceManager() : this(automaticCapture: true) { }

    internal SystemRenderReferenceManager(bool automaticCapture)
        : this(automaticCapture, () => new LoopbackCapturer(ProcessLoopbackCaptureMode.ExcludeTargetProcessTree), automaticCapture) { }

    private readonly bool _automaticAggregateCapture;

    internal SystemRenderReferenceManager(bool automaticCapture, Func<IAggregateCapturer> aggregateCapturerFactory,
        bool automaticAggregateCapture = true)
    {
        _automaticCapture = automaticCapture;
        _automaticAggregateCapture = automaticAggregateCapture;
        _aggregateCapturerFactory = aggregateCapturerFactory ?? throw new ArgumentNullException(nameof(aggregateCapturerFactory));
    }
    private readonly Dictionary<string, (RenderReferenceChannel Channel, RenderReferenceCapturer Capturer)> _captures = new();
    private readonly List<Task> _pendingCaptureDisposes = new();
    private readonly AggregateCaptureLifecycle _aggregateLifecycle = new();
    private bool _aggregateTeardownFailed;
    private readonly Func<IAggregateCapturer> _aggregateCapturerFactory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private volatile RenderReferenceChannel[] _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
    private volatile RenderReferenceChannel? _aggregateChannel;
    private volatile RenderReferenceChannel? _appFallbackChannel;
    private volatile RenderReferenceChannel? _currentSource;
    private volatile int _appFallbackPid;
    private volatile int _channelCount;
    private CancellationTokenSource? _cts;
    private IAggregateCapturer? _aggregateCapturer;
    private volatile bool _enabled;
    private volatile bool _disposed;
    private int _generation;
    private long _pendingRouteChanges;
    private long _pendingSourceChanges;
    private AecReferenceReadDiagnostics _lastReadDiagnostics;
    private int _aggregateTargetPid;
    private string _referenceDeviceId = string.Empty;
    private volatile string? _defaultRenderDeviceId;
    private volatile string? _currentSourceName;
    private bool _allowAggregateFallback;
    private long _nextEndpointRecoveryTick;
    private int _routeRevision;
    private int _aggregateEpoch;
    private int _endpointFailures;
    private int _aggregateFailures;
    private long _endpointStartedTick;
    private long _aggregateStartedTick;
    internal const long MinorPositionGapMaxFrames = AudioFormat.SampleRate * 40 / 1000; // 40 ms (1920 frames @ 48 kHz)
    internal const long MinorPositionGapMaxQpc100Ns = 500_000; // 50 ms
    internal const long MinorGapBurstWindowMs = 2000;
    internal const int MaxMinorGapsPerWindow = 2;

    private volatile string? _endpointFailureReason;
    private bool _endpointWasOffline;
    private long _minorGapWindowStartTick;
    private int _minorGapCountInWindow;

    public string ReferenceDeviceId
    {
        get { lock (_sync) return _referenceDeviceId; }
        set
        {
            lock (_sync)
            {
                value ??= string.Empty;
                if (string.Equals(_referenceDeviceId, value, StringComparison.Ordinal)) return;
                _referenceDeviceId = value;
                NewRouteEpochLocked();
            }
            _ = Task.Run(RefreshEndpoints);
        }
    }

    public bool AllowAggregateFallback
    {
        get { lock (_sync) return _allowAggregateFallback; }
        set
        {
            lock (_sync)
            {
                if (_allowAggregateFallback == value) return;
                _allowAggregateFallback = value;
                NewRouteEpochLocked();
                if (!value)
                {
                    // Revoking opt-in invalidates any in-flight start before adoption and serially tears down native capture.
                    _aggregateEpoch++;
                    var aggregate = _aggregateCapturer;
                    _aggregateCapturer = null;
                    _aggregateChannel = null;
                    if (aggregate != null) QueueAggregateStop(aggregate);
                }
                else if (_enabled && !_disposed)
                {
                    // Enqueue while holding _sync so a concurrent off transition cannot be overtaken.
                    QueueAggregateStart();
                }
            }
        }
    }

    public string CurrentSourceStatus => _endpointFailureReason ?? _currentSourceName ?? "No routed render reference";
    public int ChannelCount => _channelCount;
    public int MaxFramesPerRead => 32;
    public int Generation => Volatile.Read(ref _generation);
    public AecReferenceReadDiagnostics LastReadDiagnostics => _lastReadDiagnostics;
    internal int FirstReadyLogCount => 0;
    internal int LastFirstReadyGeneration => Generation;

    public static bool IsExcludedEndpointName(string friendlyName) =>
        string.IsNullOrWhiteSpace(friendlyName) || ExcludedMarkers.Any(marker => friendlyName.Contains(marker, StringComparison.OrdinalIgnoreCase));

    internal static bool IsExcludedEndpointMetadata(string metadata) =>
        !string.IsNullOrWhiteSpace(metadata) &&
        (metadata.Contains("NEVirtualDevice", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("nevaudio", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("VDVAD", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("VBCable", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("NGENUITY", StringComparison.OrdinalIgnoreCase) ||
         metadata.Contains("DeskIn", StringComparison.OrdinalIgnoreCase));

    internal static bool IsExcludedEndpoint(string friendlyName, string metadata) =>
        IsExcludedEndpointName(friendlyName) || IsExcludedEndpointMetadata(metadata);

    public bool TryGetLastPacketTiming(out AudioPacketTiming timing)
    {
        var source = _currentSource;
        if (source != null && source.TryGetLastReadFrameTiming(out timing)) return true;
        timing = default;
        return false;
    }

    internal void SetAggregateTargetPid(int pid)
    {
        Volatile.Write(ref _aggregateTargetPid, pid);
        if (_enabled && _allowAggregateFallback) QueueAggregateStart();
    }

    public void SetEnabled(bool enabled)
    {
        CancellationToken refreshToken = default;
        bool startAggregate = false;
        CancellationTokenSource? oldCts = null;
        RenderReferenceCapturer[] oldCaptures = Array.Empty<RenderReferenceCapturer>();
        lock (_sync)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (enabled)
            {
                oldCts = _cts;
                _cts = new CancellationTokenSource();
                refreshToken = _cts.Token;
                NewRouteEpochLocked();
                _channelCount = 2;
                if (_appFallbackPid != 0) _appFallbackChannel = NewStereoChannel("app-fallback", "App fallback reference");
                startAggregate = _allowAggregateFallback;
            }
            else
            {
                _channelCount = 0;
                NewRouteEpochLocked();
                (oldCts, oldCaptures) = DetachActiveResourcesLocked();
                TrackCapturesDisposeLocked(oldCaptures);
            }
        }
        if (oldCts != null) { try { oldCts.Cancel(); oldCts.Dispose(); } catch { } }
        if (!enabled) return;
        _ = Task.Run(() => RefreshLoop(refreshToken), refreshToken);
        if (startAggregate) QueueAggregateStart();
    }

    private async Task RefreshLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            RefreshEndpoints();
            try { await Task.Delay(2000, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static RenderReferenceChannel NewStereoChannel(string id, string name) => new(id, name, channelCount: 2);

    private void NewRouteEpochLocked()
    {
        _routeRevision++;
        _endpointFailures = _aggregateFailures = 0;
        _nextEndpointRecoveryTick = 0;
        _endpointFailureReason = null;
        _endpointWasOffline = false;
        _minorGapWindowStartTick = 0;
        _minorGapCountInWindow = 0;
        _currentSource = null;
        _currentSourceName = null;
        Interlocked.Increment(ref _pendingRouteChanges);
        Interlocked.Increment(ref _generation);
    }

    internal int EndpointFailureCountForTest { get { lock (_sync) return _endpointFailures; } }

    internal void RecordEndpointStartFailureForTest(Exception ex)
    {
        lock (_sync) RecordEndpointStartFailureLocked(ex);
    }

    internal bool SimulateStaleCaptureTeardownForTest(RenderReferenceChannel channel, long startedTick, long nowTick, int initialFailures)
    {
        lock (_sync)
        {
            _endpointStartedTick = startedTick;
            _endpointFailures = initialFailures;
            _nextEndpointRecoveryTick = 0;
            return ShouldResetEndpointFailuresOnStaleTeardown(channel, startedTick, nowTick);
        }
    }

    private static bool ShouldResetEndpointFailuresOnStaleTeardown(RenderReferenceChannel channel, long startedTick, long nowTick) =>
        channel.LastWriteTick != 0 && nowTick - startedTick >= 30_000;

    private void RecordEndpointStartFailureLocked(Exception ex)
    {
        long now = Environment.TickCount64;
        if (ex is NotSupportedException)
        {
            // Preserve UnsupportedFormat across repeated probes (never clobber to generic "Failed")
            // and keep a slow 16 s re-probe budget so switching Windows speaker config back to stereo recovers.
            _endpointFailureReason = "UnsupportedFormat";
            _endpointFailures = Math.Min(_endpointFailures + 1, 4);
            _nextEndpointRecoveryTick = now + (1000L << 4);
            return;
        }
        _endpointFailures++;
        _nextEndpointRecoveryTick = now + (1000L << Math.Min(_endpointFailures, 4));
        _endpointFailureReason = _endpointFailures >= 5 ? "Failed" : "Recovering";
    }

    private void RefreshEndpoints()
    {
        if (!_automaticCapture || !_refreshGate.Wait(0)) return;
        try { RefreshEndpointsCore(); }
        finally { _refreshGate.Release(); }
    }

    private void RefreshEndpointsCore()
    {
        string requested;
        int revision;
        lock (_sync)
        {
            if (!_enabled || _disposed) return;
            requested = _referenceDeviceId;
            revision = _routeRevision;
        }
        string? defaultId = string.IsNullOrEmpty(requested) ? GetDefaultRenderId() : _defaultRenderDeviceId;
        string? wantedId = string.IsNullOrEmpty(requested) ? defaultId : requested;
        var retired = new List<RenderReferenceCapturer>();
        lock (_sync)
        {
            if (!_enabled || _disposed || revision != _routeRevision) return;
            if (string.IsNullOrEmpty(requested) && _defaultRenderDeviceId != defaultId)
            {
                _defaultRenderDeviceId = defaultId;
                NewRouteEpochLocked();
                revision = _routeRevision;
            }
            foreach (var id in _captures.Keys.Where(id => id != wantedId).ToArray())
            {
                retired.Add(_captures[id].Capturer);
                _captures.Remove(id);
            }
            // If the active capture stopped delivering packets (>4 s unhealthy), tear it down and retry.
            long nowTick = Environment.TickCount64;
            if (wantedId != null && _captures.TryGetValue(wantedId, out var existing) &&
                nowTick - _endpointStartedTick > 4000 &&
                !AecReferenceSourceSelector.IsHealthy(existing.Channel, nowTick) &&
                nowTick >= _nextEndpointRecoveryTick)
            {
                retired.Add(existing.Capturer);
                _captures.Remove(wantedId);
                if (ReferenceEquals(_currentSource, existing.Channel))
                {
                    _currentSource = null;
                    _currentSourceName = null;
                    Interlocked.Increment(ref _generation);
                }
                _routeRevision++;
                revision = _routeRevision;
                if (ShouldResetEndpointFailuresOnStaleTeardown(existing.Channel, _endpointStartedTick, nowTick))
                    _endpointFailures = 0;
                _endpointFailures++;
                _nextEndpointRecoveryTick = nowTick + (1000L << Math.Min(_endpointFailures, 4));
                _endpointFailureReason = _endpointFailures >= 5 ? "Failed" : "Recovering";
                Serilog.Log.Warning("SystemRenderReferenceManager: 端点回采持续无包，重建 {Id}（失败次数={N}）", wantedId, _endpointFailures);
            }
            _endpointSnapshot = _captures.Values.Select(x => x.Channel).ToArray();
            TrackCapturesDisposeLocked(retired);
        }

        // If an explicit/default endpoint previously exhausted its retry budget while offline and
        // has now returned to Active, re-open the recovery budget cleanly.
        if (wantedId != null)
        {
            bool currentlyActive = IsEndpointCurrentlyActive(wantedId);
            lock (_sync)
            {
                if (!_enabled || _disposed || revision != _routeRevision) return;
                if (!currentlyActive)
                {
                    _endpointWasOffline = true;
                }
                else if (_endpointWasOffline && _endpointFailures >= 5)
                {
                    _endpointWasOffline = false;
                    _endpointFailures = 0;
                    _nextEndpointRecoveryTick = 0;
                    _endpointFailureReason = null;
                    NewRouteEpochLocked();
                    revision = _routeRevision;
                }
            }
        }

        lock (_sync)
        {
            if (!_enabled || _disposed || revision != _routeRevision) return;
            if (wantedId == null || _captures.ContainsKey(wantedId) || _endpointFailures >= 5 ||
                Environment.TickCount64 < _nextEndpointRecoveryTick) return;
        }

        MMDevice? device = null;
        RenderReferenceCapturer? candidate = null;
        bool adopted = false;
        int stopped = 0;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(wantedId);
            if (device.State != DeviceState.Active || IsExcludedEndpoint(device.FriendlyName,
                    EndpointMetadataReader.GetRenderEndpointMetadata(device.ID))) return;
            var channel = NewStereoChannel(wantedId, device.FriendlyName);
            candidate = new RenderReferenceCapturer(device, channel);
            var bound = candidate;
            candidate.CaptureStopped += (_, _) =>
            {
                Volatile.Write(ref stopped, 1);
                OnEndpointStopped(wantedId, bound);
            };
            candidate.Start();
            lock (_sync)
            {
                if (!_enabled || _disposed || revision != _routeRevision || Volatile.Read(ref stopped) != 0) return;
                _captures[wantedId] = (channel, candidate);
                _endpointSnapshot = new[] { channel };
                _endpointStartedTick = Environment.TickCount64;
                _endpointFailureReason = null;
                adopted = true;
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (revision == _routeRevision)
                    RecordEndpointStartFailureLocked(ex);
            }
            Serilog.Log.Warning(ex, "AEC routed render capture unavailable");
        }
        finally
        {
            if (!adopted)
            {
                if (candidate != null) candidate.Dispose();
                else device?.Dispose();
            }
        }
    }

    private void OnEndpointStopped(string id, RenderReferenceCapturer capturer)
    {
        bool recover;
        lock (_sync)
        {
            if (!_captures.TryGetValue(id, out var current) || !ReferenceEquals(current.Capturer, capturer)) return;
            _captures.Remove(id);
            _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
            if (ReferenceEquals(_currentSource, current.Channel))
            {
                _currentSource = null;
                _currentSourceName = null;
                Interlocked.Increment(ref _generation);
            }
            _routeRevision++;
            if (Environment.TickCount64 - _endpointStartedTick >= 30_000) _endpointFailures = 0;
            _endpointFailures++;
            recover = _enabled && !_disposed && _endpointFailures < 5;
            _nextEndpointRecoveryTick = Environment.TickCount64 + (1000L << Math.Min(_endpointFailures, 4));
            _endpointFailureReason = recover ? "Recovering" : "Failed";
            TrackCaptureDisposeLocked(capturer);
        }
        if (recover) _ = Task.Run(async () => { await Task.Delay(250); RefreshEndpoints(); });
    }

    private void QueueAggregateStart() =>
        ObserveAggregateTransition(_aggregateLifecycle.RunAsync(StartAggregateCapturerAsync));

    // Preserve strict FIFO ordering under _aggregateLifecycle. Only capture-thread failure callbacks
    // need ThreadPool offload to prevent synchronous self-stop; control-thread callers enqueue directly.
    private void QueueAggregateStop(IAggregateCapturer capturer, bool offloadFromCaptureThread = false) =>
        ObserveAggregateTransition(offloadFromCaptureThread
            ? _aggregateLifecycle.RunAsync(() => Task.Run(() => StopAggregateCapturerAsync(capturer)))
            : _aggregateLifecycle.RunAsync(() => StopAggregateCapturerAsync(capturer)));

    private static async void ObserveAggregateTransition(Task transition)
    {
        try { await transition.ConfigureAwait(false); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Aggregate capture transition failed"); }
    }

    private async Task StartAggregateCapturerAsync()
    {
        if (!_automaticAggregateCapture) return;
        IAggregateCapturer? candidate = null;
        try
        {
            int pid;
            int startAggregateEpoch;
            RenderReferenceChannel channel;
            lock (_sync)
            {
                if (!_enabled || _disposed || !_allowAggregateFallback || _aggregateCapturer != null || _aggregateFailures >= 3 || _aggregateTeardownFailed) return;
                startAggregateEpoch = _aggregateEpoch;
                pid = Volatile.Read(ref _aggregateTargetPid);
                if (pid == 0) pid = Environment.ProcessId;
                channel = NewStereoChannel("aggregate", "System aggregate reference");
            }
            candidate = _aggregateCapturerFactory();
            var scratch = new float[8192];
            var bound = candidate;
            int failedDuringStart = 0;
            candidate.SamplesAvailable += (_, packet) =>
            {
                if (scratch.Length < packet.Count) scratch = new float[packet.Count];
                WriteAggregatePacket(channel, scratch, packet);
            };
            candidate.CaptureFailed += (_, _) =>
            {
                Interlocked.Exchange(ref failedDuringStart, 1);
                HandleAggregateFailed(bound);
            };
            await candidate.StartAsync(pid).ConfigureAwait(false);
            lock (_sync)
            {
                if (Volatile.Read(ref failedDuringStart) != 0) throw new InvalidOperationException("Aggregate capture failed before adoption.");
                if (!_enabled || _disposed || !_allowAggregateFallback || _aggregateCapturer != null || _aggregateEpoch != startAggregateEpoch) return;
                _aggregateCapturer = candidate;
                _aggregateChannel = channel;
                _aggregateStartedTick = Environment.TickCount64;
                candidate = null;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "AEC aggregate loopback start failed");
            lock (_sync)
            {
                if (_enabled && !_disposed && _allowAggregateFallback) _aggregateFailures++;
            }
            QueueAggregateRetry();
        }
        finally
        {
            if (candidate != null) await StopAggregateCapturerAsync(candidate).ConfigureAwait(false);
        }
    }

    private async Task StopAggregateCapturerAsync(IAggregateCapturer capturer)
    {
        try
        {
            await capturer.StopAsync().ConfigureAwait(false);
            capturer.Dispose();
        }
        catch
        {
            // A failed stop is not proof of quiescence. Do not activate another session over it.
            lock (_sync) _aggregateTeardownFailed = true;
            throw;
        }
    }

    private void HandleAggregateFailed(IAggregateCapturer failed)
    {
        bool restart;
        lock (_sync)
        {
            if (!ReferenceEquals(_aggregateCapturer, failed)) return;
            var prevChannel = _aggregateChannel;
            _aggregateCapturer = null;
            _aggregateChannel = null;
            if (prevChannel != null && ReferenceEquals(_currentSource, prevChannel))
            {
                _currentSource = null;
                _currentSourceName = null;
                Interlocked.Increment(ref _generation);
            }
            _routeRevision++;
            if (Environment.TickCount64 - _aggregateStartedTick > 30_000) _aggregateFailures = 0;
            _aggregateFailures++;
            restart = _enabled && !_disposed && _allowAggregateFallback && _aggregateFailures < 3;
            QueueAggregateStop(failed, offloadFromCaptureThread: true);
        }
        if (restart) QueueAggregateRetry();
    }

    private void QueueAggregateRetry()
    {
        bool retry;
        lock (_sync) retry = _enabled && !_disposed && _allowAggregateFallback && _aggregateFailures < 3;
        if (retry) _ = Task.Run(async () => { await Task.Delay(500).ConfigureAwait(false); QueueAggregateStart(); });
    }

    internal void SetAggregateChannelForTest(RenderReferenceChannel? channel) => _aggregateChannel = channel;
    internal void SetEndpointChannelsForTest(RenderReferenceChannel[] channels) => _endpointSnapshot = channels;
    internal int AppFallbackBufferedSamples => _appFallbackChannel?.BufferedSamples ?? 0;

    internal void WriteAggregatePacket(RenderReferenceChannel? boundChannel, float[] scratch, LoopbackCapturePacket packet)
    {
        if (boundChannel == null || !ReferenceEquals(boundChannel, _aggregateChannel) || packet.Count <= 0) return;
        if (packet.Count % 2 != 0) return;
        if (scratch.Length < packet.Count) Array.Resize(ref scratch, packet.Count);
        Array.Copy(packet.Samples, 0, scratch, 0, packet.Count);
        // Keep standby aggregate channel from overflowing at 500 ms while primary endpoint is active.
        if (!ReferenceEquals(boundChannel, _currentSource) && boundChannel.BufferedSamples >= MicrophoneFrameProcessor.FrameSize * 3)
            boundChannel.ResetToLatestWindow(MicrophoneFrameProcessor.FrameSize * 2);
        boundChannel.WriteInterleaved(scratch, packet.Count, 2, packet.DevicePosition, packet.QpcPosition100Ns, packet.TimestampReliable, packet.HasDiscontinuity);
    }

    internal void FeedAppReference(int pid, float[] scratch, LoopbackCapturePacket packet, int offset = 0)
    {
        RenderReferenceChannel? channel;
        lock (_sync)
        {
            if (pid != _appFallbackPid || !_enabled) return;
            channel = _appFallbackChannel;
        }
        if (channel == null || packet.Count <= 0 || packet.Count % 2 != 0) return;
        if (scratch.Length < packet.Count) throw new ArgumentException("scratch is too short", nameof(scratch));
        Array.Copy(packet.Samples, offset, scratch, 0, packet.Count);
        // Recheck that both identity parts still form the same binding before publishing callback data.
        lock (_sync)
        {
            if (pid != _appFallbackPid || !ReferenceEquals(channel, _appFallbackChannel)) return;
        }
        if (!ReferenceEquals(channel, _currentSource) && channel.BufferedSamples >= MicrophoneFrameProcessor.FrameSize * 3)
            channel.ResetToLatestWindow(MicrophoneFrameProcessor.FrameSize * 2);
        channel.WriteInterleaved(scratch, packet.Count, 2, packet.DevicePosition, packet.QpcPosition100Ns, packet.TimestampReliable, packet.HasDiscontinuity);
    }

    internal void SwitchAppFallbackPid(int pid)
    {
        lock (_sync)
        {
            var prevFallback = _appFallbackChannel;
            _appFallbackPid = pid;
            _routeRevision++;
            if (prevFallback != null && ReferenceEquals(_currentSource, prevFallback))
            {
                _currentSource = null;
                _currentSourceName = null;
                Interlocked.Increment(ref _generation);
                Interlocked.Increment(ref _pendingRouteChanges);
            }
            if (_enabled) _appFallbackChannel = NewStereoChannel("app-fallback", "App fallback reference");
            else _appFallbackChannel = null;
        }
    }

    public bool TryReadFrame(float[] interleaved, int frameSize)
    {
        _lastReadDiagnostics = default;
        if (!_enabled || _channelCount != 2 || interleaved.Length < frameSize * 2) return false;
        var (source, routeRev) = SelectRoutedSource();
        if (source == null)
        {
            _lastReadDiagnostics = new(RouteChanges: Interlocked.Exchange(ref _pendingRouteChanges, 0));
            Array.Clear(interleaved, 0, frameSize * 2);
            return false;
        }
        // 换源时先校验路由代次并把新源裁剪到最新短窗口，再读取首帧，避免换源首帧读出旧积压。
        lock (_sync)
        {
            if (!_enabled || _disposed || _routeRevision != routeRev)
            {
                Array.Clear(interleaved, 0, frameSize * 2);
                return false;
            }
            if (!ReferenceEquals(source, _currentSource)) UpdateCurrentSourceLocked(source);
        }
        var result = source.ReadInterleavedFrame(interleaved, 0, frameSize);
        lock (_sync)
        {
            if (!_enabled || _disposed || _routeRevision != routeRev || !ReferenceEquals(source, _currentSource))
            {
                Array.Clear(interleaved, 0, frameSize * 2);
                return false;
            }
            if (result.Status == RenderReferenceReadStatus.Discontinuity &&
                ShouldIncrementGenerationOnDiscontinuityLocked(result.Events))
            {
                Interlocked.Increment(ref _generation);
            }
        }
        _lastReadDiagnostics = new(source.DeviceId, source.DeviceName, result.Events, result.BufferedSamples,
            Interlocked.Exchange(ref _pendingSourceChanges, 0), Interlocked.Exchange(ref _pendingRouteChanges, 0));
        if (!result.IsReady) { Array.Clear(interleaved, 0, frameSize * 2); return false; }
        return true;
    }

    private (RenderReferenceChannel? Source, int RouteRevision) SelectRoutedSource()
    {
        string requested;
        bool allowAggregate;
        int routeRev;
        string? defaultId;
        lock (_sync)
        {
            if (!_enabled || _disposed) return (null, _routeRevision);
            requested = _referenceDeviceId;
            allowAggregate = _allowAggregateFallback;
            routeRev = _routeRevision;
            defaultId = _defaultRenderDeviceId;
        }
        string? wantedId = string.IsNullOrEmpty(requested) ? defaultId : requested;
        var primary = _endpointSnapshot.FirstOrDefault(x => string.Equals(x.DeviceId, wantedId, StringComparison.Ordinal));
        long now = Environment.TickCount64;
        if (AecReferenceSourceSelector.IsHealthy(primary, now)) return (primary, routeRev);
        if (!allowAggregate) return (null, routeRev);
        var aggregate = _aggregateChannel;
        if (AecReferenceSourceSelector.IsHealthy(aggregate, now)) return (aggregate, routeRev);
        var appFallback = _appFallbackChannel;
        return (AecReferenceSourceSelector.IsHealthy(appFallback, now) ? appFallback : null, routeRev);
    }

    internal static bool IsMinorBoundedPositionGap(RenderReferenceEvents events) =>
        events.PositionGaps == 1 &&
        events.Overflows == 0 &&
        events.NativeDiscontinuities <= 1 &&
        events.DevicePositionDelta != 0 &&
        events.DevicePositionDelta >= -MinorPositionGapMaxFrames &&
        events.DevicePositionDelta <= MinorPositionGapMaxFrames &&
        events.QpcDelta100Ns >= -MinorPositionGapMaxQpc100Ns &&
        events.QpcDelta100Ns <= MinorPositionGapMaxQpc100Ns;

    private bool ShouldIncrementGenerationOnDiscontinuityLocked(RenderReferenceEvents events)
    {
        // 单次有界轻微 WASAPI 位置抖动（<=40ms 且无溢出/换源）：RenderReferenceChannel 已丢弃过期尾帧，
        // 保留已收敛的 WebRTC AEC3 实例让其内部自适应延迟跟踪平滑吸收，避免无故重建重启 ~30s 透明模式窗口。
        // 若短时间内连续高频抖动（2 秒内超过 2 次），则升级为正常世代递增并触发恢复闸门。
        if (!IsMinorBoundedPositionGap(events))
            return true;

        long now = Environment.TickCount64;
        if (_minorGapCountInWindow == 0 || now - _minorGapWindowStartTick > MinorGapBurstWindowMs)
        {
            _minorGapWindowStartTick = now;
            _minorGapCountInWindow = 1;
            return false;
        }

        _minorGapCountInWindow++;
        if (_minorGapCountInWindow <= MaxMinorGapsPerWindow)
            return false;

        _minorGapWindowStartTick = now;
        _minorGapCountInWindow = 0;
        return true;
    }

    private void UpdateCurrentSourceLocked(RenderReferenceChannel source)
    {
        if (!ReferenceEquals(_currentSource, source))
        {
            // Never dump hundreds of milliseconds of stale standby audio when switching sources.
            if (source.BufferedSamples > MicrophoneFrameProcessor.FrameSize * 2)
                source.ResetToLatestWindow(MicrophoneFrameProcessor.FrameSize * 2);
            _minorGapWindowStartTick = 0;
            _minorGapCountInWindow = 0;
            Interlocked.Increment(ref _generation);
            Interlocked.Increment(ref _pendingSourceChanges);
        }
        _currentSource = source;
        _currentSourceName = source.DeviceName;
    }

    private (CancellationTokenSource? Cts, RenderReferenceCapturer[] Captures) DetachActiveResourcesLocked()
    {
        var cts = _cts;
        _cts = null;
        var captures = _captures.Values.Select(x => x.Capturer).ToArray();
        _captures.Clear();
        _aggregateEpoch++;
        var aggregate = _aggregateCapturer;
        _aggregateCapturer = null;
        _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
        _aggregateChannel = null;
        _appFallbackChannel = null;
        _currentSource = null;
        _currentSourceName = null;
        _appFallbackPid = 0;
        if (aggregate != null) QueueAggregateStop(aggregate);
        return (cts, captures);
    }

    private static bool IsEndpointCurrentlyActive(string deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            return dev != null && dev.State == DeviceState.Active;
        }
        catch { return false; }
    }

    private void TrackCaptureDisposeLocked(RenderReferenceCapturer capture)
    {
        var task = Task.Run(() => { try { capture.Dispose(); } catch { } });
        _pendingCaptureDisposes.RemoveAll(t => t.IsCompleted);
        _pendingCaptureDisposes.Add(task);
    }

    private void TrackCapturesDisposeLocked(IEnumerable<RenderReferenceCapturer> captures)
    {
        foreach (var capture in captures)
            TrackCaptureDisposeLocked(capture);
    }

    internal async Task<bool> StopAndWaitAsync()
    {
        CancellationTokenSource? cts;
        Task aggregateDrain;
        lock (_sync)
        {
            _enabled = false;
            _channelCount = 0;
            NewRouteEpochLocked();
            RenderReferenceCapturer[] captures;
            (cts, captures) = DetachActiveResourcesLocked();
            TrackCapturesDisposeLocked(captures);
            aggregateDrain = _aggregateLifecycle.RunAsync(() => Task.CompletedTask);
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { }

        // 先等待在途 RefreshEndpointsCore 退出，再在 _sync 内一次性快照所有已登记的退役释放任务。
        bool refreshDrained = false;
        try
        {
            refreshDrained = await _refreshGate.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
        Task[] allDisposes;
        if (refreshDrained)
        {
            try
            {
                lock (_sync)
                {
                    var (_, lateCaptures) = DetachActiveResourcesLocked();
                    TrackCapturesDisposeLocked(lateCaptures);
                    _pendingCaptureDisposes.RemoveAll(t => t.IsCompleted);
                    allDisposes = _pendingCaptureDisposes.ToArray();
                }
            }
            finally { _refreshGate.Release(); }
        }
        else
        {
            lock (_sync)
            {
                _pendingCaptureDisposes.RemoveAll(t => t.IsCompleted);
                allDisposes = _pendingCaptureDisposes.ToArray();
            }
        }

        var waitList = new List<Task>(allDisposes.Length + 1);
        waitList.AddRange(allDisposes);
        waitList.Add(aggregateDrain);
        try
        {
            await Task.WhenAll(waitList).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            return refreshDrained;
        }
        catch
        {
            return false;
        }
    }

    private void Stop()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            RenderReferenceCapturer[] captures;
            (cts, captures) = DetachActiveResourcesLocked();
            TrackCapturesDisposeLocked(captures);
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
    }

    private static string? GetDefaultRenderId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            try { return device.ID; }
            finally { device.Dispose(); }
        }
        catch { return null; }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _aggregateEpoch++;
        }
        Stop();
    }
}
