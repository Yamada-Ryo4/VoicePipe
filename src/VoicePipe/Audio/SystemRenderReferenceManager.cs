using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace VoicePipe.Audio;

/// <summary>
/// Provides one causally ordered physical render reference. A broad process-loopback
/// reference is deliberately opt-in and is never mixed with an endpoint reference.
/// </summary>
internal sealed class SystemRenderReferenceManager : IAecReferenceProvider, IDisposable
{
    private static readonly FieldInfo? MmDeviceCollectionField =
        typeof(MMDeviceCollection).GetField("mmDeviceCollection", BindingFlags.Instance | BindingFlags.NonPublic);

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
    private bool _enabled;
    private bool _disposed;
    private int _generation;
    private long _pendingRouteChanges;
    private long _pendingSourceChanges;
    private AecReferenceReadDiagnostics _lastReadDiagnostics;
    private int _aggregateTargetPid;
    private string _referenceDeviceId = string.Empty;
    private string? _defaultRenderDeviceId;
    private string? _currentSourceName;
    private bool _allowAggregateFallback;
    private long _nextEndpointRecoveryTick;
    private int _routeRevision;
    private int _endpointFailures;
    private int _aggregateFailures;
    private long _endpointStartedTick;
    private long _aggregateStartedTick;
    private string? _endpointFailureReason;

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
                    // Revoking opt-in immediately clears publication and serially tears down native capture.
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
        lock (_sync)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (enabled)
            {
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
                _currentSource = null;
                _currentSourceName = null;
            }
        }
        if (!enabled) { Stop(); return; }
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
        _currentSource = null;
        _currentSourceName = null;
        Interlocked.Increment(ref _pendingRouteChanges);
        Interlocked.Increment(ref _generation);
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
            _endpointSnapshot = _captures.Values.Select(x => x.Channel).ToArray();
        }
        foreach (var capture in retired) _ = Task.Run(capture.Dispose);
        lock (_sync)
        {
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
                {
                    _endpointFailures++;
                    _nextEndpointRecoveryTick = Environment.TickCount64 + (1000L << Math.Min(_endpointFailures, 4));
                    _endpointFailureReason = ex is NotSupportedException ? "UnsupportedFormat" : "Recovering";
                    if (_endpointFailures >= 5) _endpointFailureReason = "Failed";
                }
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
            if (Environment.TickCount64 - _endpointStartedTick >= 30_000) _endpointFailures = 0;
            _endpointFailures++;
            recover = _enabled && !_disposed && _endpointFailures < 5;
            _nextEndpointRecoveryTick = Environment.TickCount64 + (1000L << Math.Min(_endpointFailures, 4));
            _endpointFailureReason = recover ? "Recovering" : "Failed";
        }
        _ = Task.Run(capturer.Dispose);
        if (recover) _ = Task.Run(async () => { await Task.Delay(250); RefreshEndpoints(); });
    }

    private void QueueAggregateStart() => ObserveAggregateTransition(_aggregateLifecycle.RunAsync(StartAggregateCapturerAsync));

    private void QueueAggregateStop(IAggregateCapturer capturer) =>
        ObserveAggregateTransition(_aggregateLifecycle.RunAsync(() => StopAggregateCapturerAsync(capturer)));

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
            RenderReferenceChannel channel;
            lock (_sync)
            {
                if (!_enabled || _disposed || !_allowAggregateFallback || _aggregateCapturer != null || _aggregateFailures >= 3 || _aggregateTeardownFailed) return;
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
                if (!_enabled || _disposed || !_allowAggregateFallback || _aggregateCapturer != null) return;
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
            _aggregateCapturer = null;
            _aggregateChannel = null;
            if (Environment.TickCount64 - _aggregateStartedTick > 30_000) _aggregateFailures = 0;
            _aggregateFailures++;
            restart = _enabled && !_disposed && _allowAggregateFallback && _aggregateFailures < 3;
            QueueAggregateStop(failed);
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
            _appFallbackPid = pid;
            if (_enabled) _appFallbackChannel = NewStereoChannel("app-fallback", "App fallback reference");
        }
    }

    public bool TryReadFrame(float[] interleaved, int frameSize)
    {
        _lastReadDiagnostics = default;
        if (!_enabled || _channelCount != 2 || interleaved.Length < frameSize * 2) return false;
        var source = SelectRoutedSource();
        if (source == null)
        {
            _lastReadDiagnostics = new(RouteChanges: Interlocked.Exchange(ref _pendingRouteChanges, 0));
            Array.Clear(interleaved, 0, frameSize * 2);
            return false;
        }
        if (!ReferenceEquals(source, _currentSource)) UpdateCurrentSource(source);
        var result = source.ReadInterleavedFrame(interleaved, 0, frameSize);
        if (result.Status == RenderReferenceReadStatus.Discontinuity) Interlocked.Increment(ref _generation);
        _lastReadDiagnostics = new(source.DeviceId, source.DeviceName, result.Events, result.BufferedSamples,
            Interlocked.Exchange(ref _pendingSourceChanges, 0), Interlocked.Exchange(ref _pendingRouteChanges, 0));
        if (!result.IsReady) { Array.Clear(interleaved, 0, frameSize * 2); return false; }
        return true;
    }

    private RenderReferenceChannel? SelectRoutedSource()
    {
        string requested;
        bool allowAggregate;
        lock (_sync) { requested = _referenceDeviceId; allowAggregate = _allowAggregateFallback; }
        string? wantedId = string.IsNullOrEmpty(requested) ? _defaultRenderDeviceId : requested;
        var primary = _endpointSnapshot.FirstOrDefault(x => string.Equals(x.DeviceId, wantedId, StringComparison.Ordinal));
        long now = Environment.TickCount64;
        if (AecReferenceSourceSelector.IsHealthy(primary, now)) return primary;
        if (!allowAggregate) return null;
        if (AecReferenceSourceSelector.IsHealthy(_aggregateChannel, now)) return _aggregateChannel;
        return AecReferenceSourceSelector.IsHealthy(_appFallbackChannel, now) ? _appFallbackChannel : null;
    }

    private void UpdateCurrentSource(RenderReferenceChannel source)
    {
        if (!ReferenceEquals(_currentSource, source))
        {
            // Never dump hundreds of milliseconds of stale standby audio when switching sources.
            if (source.BufferedSamples > MicrophoneFrameProcessor.FrameSize * 2)
                source.ResetToLatestWindow(MicrophoneFrameProcessor.FrameSize * 2);
            Interlocked.Increment(ref _generation);
            Interlocked.Increment(ref _pendingSourceChanges);
        }
        _currentSource = source;
        _currentSourceName = source.DeviceName;
    }

    private void Stop()
    {
        CancellationTokenSource? cts;
        RenderReferenceCapturer[] captures;
        IAggregateCapturer? aggregate;
        lock (_sync)
        {
            cts = _cts;
            _cts = null;
            captures = _captures.Values.Select(x => x.Capturer).ToArray();
            _captures.Clear();
            aggregate = _aggregateCapturer;
            _aggregateCapturer = null;
            _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
            _aggregateChannel = null;
            _appFallbackChannel = null;
            _currentSource = null;
            _appFallbackPid = 0;
            if (aggregate != null) QueueAggregateStop(aggregate);
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        foreach (var capture in captures) _ = Task.Run(capture.Dispose);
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

    private static void ReleaseCollection(MMDeviceCollection collection)
    {
        if (MmDeviceCollectionField == null) return;
        try { if (MmDeviceCollectionField.GetValue(collection) is object com) Marshal.ReleaseComObject(com); }
        catch { }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
        }
        Stop();
    }
}
