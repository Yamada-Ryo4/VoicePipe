using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace VoicePipe.Audio;

/// <summary>自动捕获全部真实播放端点的系统总声音，只作为 AEC 参考。</summary>
internal sealed class SystemRenderReferenceManager : IAecReferenceProvider, IDisposable
{
    private static readonly FieldInfo? MmDeviceCollectionField =
        typeof(MMDeviceCollection).GetField("mmDeviceCollection", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly string[] ExcludedMarkers =
    {
        "CABLE Input", "CABLE-A Input", "CABLE-B Input", "VB-Audio",
        "VoiceMeeter Input", "VoiceMeeter Aux Input", "VoiceMeeter VAIO",
        "Virtual Desktop Audio", "Virtual Audio Cable", "网易虚拟音频设备",
        // HyperX NGENUITY 虚拟音频路由设备（不是实体声学输出）
        "NGENUITY",
        // DeskIn 远程桌面虚拟音频设备
        "DeskIn"
    };

    private static readonly string[] ExcludedMetadataMarkers =
    {
        "NEVirtualDevice", "nevaudio", "VDVAD", "VBCable", "VB-Audio", "VoiceMeeter",
        // HyperX NGENUITY 虚拟驱动
        "NGENUITY",
        // DeskIn 虚拟驱动
        "DeskIn"
    };

    private readonly object _sync = new();
    private readonly Dictionary<string, (RenderReferenceChannel Channel, RenderReferenceCapturer Capturer)> _captures = new();
    // ★ 全系统聚合参考：用 PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE 捕获除 VoicePipe 自身以外
    //   的全部系统播放音频，不绑定任何物理端点。它是 AEC 的主参考源；设备级 loopback 与选中进程
    //   App 回退仅在聚合捕获失败时兜底，绝不能与聚合同时下混进同一个 AEC 帧。
    private RenderReferenceChannel? _aggregateChannel;
    private LoopbackCapturer? _aggregateCapturer;
    private readonly CaptureStartGate _aggregateStartGate = new();
    private int _aggregateTargetPid;
    // App 路径回退参考：当聚合 + 设备级 loopback 都拿不到数据时（如某些 USB 音箱驱动不支持 loopback），
    // 选中进程的进程级 loopback 音频作为 AEC 参考。这保证即使设备 loopback 失效，
    // 正在播放的音频仍能被 AEC 用作参考信号。
    private RenderReferenceChannel? _appFallbackChannel;
    private CancellationTokenSource? _cts;
    private Task? _refreshTask;
    private volatile RenderReferenceChannel[] _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
    // ★ ChannelCount 稳定为 1（启用且聚合/回退/端点至少一个可用时），避免参考端点增删导致
    //   SpeexDSP/WebRTC 反复 Configure/Reset，丢失预适应状态。
    private volatile int _channelCount;
    private int _generation;
    private RenderReferenceChannel? _currentSource;
    private string? _currentSourceName;
    private bool _enabled;
    private bool _disposed;
    private long _lastStatsLogTick;

    public int ChannelCount => _channelCount;
    public int Generation => Volatile.Read(ref _generation);

    public bool TryGetLastPacketTiming(out AudioPacketTiming timing)
    {
        var source = _currentSource;
        if (source != null) return source.TryGetLastReadFrameTiming(out timing);
        timing = default;
        return false;
    }

    public static bool IsExcludedEndpointName(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return true;
        foreach (string marker in ExcludedMarkers)
            if (friendlyName.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsExcludedEndpointMetadata(string metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return false;
        foreach (string marker in ExcludedMetadataMarkers)
            if (metadata.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsExcludedEndpoint(string friendlyName, string metadata)
        => IsExcludedEndpointName(friendlyName) || IsExcludedEndpointMetadata(metadata);

    public void SetEnabled(bool enabled)
    {
        CancellationTokenSource? startCts = null;
        lock (_sync)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (enabled)
            {
                startCts = new CancellationTokenSource();
                _cts = startCts;
                // App 回退参考通道：始终存在，只有被 FeedAppReference 喂入数据时才有内容。
                _appFallbackChannel ??= new RenderReferenceChannel("app-fallback", "App路径回退参考");
                _channelCount = 1;
            }
            else
            {
                _appFallbackChannel = null;
                _channelCount = 0;
                _currentSource = null;
                _currentSourceName = null;
            }
        }

        if (!enabled)
        {
            Stop();
            return;
        }

        // 端点枚举、WASAPI 创建和 StartRecording 都是慢 COM 操作，绝不在 UI/音频线程同步执行。
        var token = startCts!.Token;
        _refreshTask = Task.Run(async () =>
        {
            StartAggregateCapturer();
            RefreshEndpoints();
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(2000, token); }
                catch (OperationCanceledException) { break; }
                if (!token.IsCancellationRequested) RefreshEndpoints();
                if (!token.IsCancellationRequested) LogReferenceStatsIfDue();
            }
        }, token);
    }

    /// <summary>
    /// 设置聚合 Process Loopback 要排除的目标 PID（VoicePipe 自身）。
    /// 必须在 SetEnabled(true) 之前或刚启动后调用一次，聚合 Capturer 才会以 Exclude 模式工作。
    /// </summary>
    internal void SetAggregateTargetPid(int pid)
    {
        lock (_sync)
        {
            _aggregateTargetPid = pid;
        }
        // 若已启用且聚合 Capturer 还没起，立即尝试启动一次。
        if (_enabled && _aggregateCapturer == null && Volatile.Read(ref _aggregateTargetPid) == pid)
        {
            _ = Task.Run(StartAggregateCapturer);
        }
    }

    private void StartAggregateCapturer()
    {
        if (!_aggregateStartGate.TryClaim()) return;
        try
        {
            int pid;
            lock (_sync)
            {
                if (!_enabled || _disposed) return;
                pid = _aggregateTargetPid;
                if (pid == 0) return; // PipelineManager 还没设置 VoicePipe PID
                if (_aggregateCapturer != null) return;
                _aggregateChannel ??= new RenderReferenceChannel("aggregate", "全系统聚合参考");
            }

            var capturer = new LoopbackCapturer(ProcessLoopbackCaptureMode.ExcludeTargetProcessTree);
            capturer.SamplesAvailable += (_, args) =>
            {
                // 聚合参考只供 AEC，绝不混入 VB-Cable 输出，也绝不本地监听。
                var channel = _aggregateChannel;
                if (channel == null) return;
                int frames = args.Count / 2;
                if (frames <= 0) return;
                EnsureAggregateMonoBuffer(frames);
                var samples = args.Samples;
                int offset = 0;
                for (int i = 0; i < frames; i++)
                {
                    _aggregateMono[i] = (samples[offset] + samples[offset + 1]) * 0.5f;
                    offset += 2;
                }
                channel.Write(
                    _aggregateMono,
                    frames,
                    args.DevicePosition,
                    args.QpcPosition100Ns,
                    args.TimestampReliable && !args.HasDiscontinuity,
                    args.HasDiscontinuity);
            };
            capturer.CaptureFailed += (_, msg) => HandleAggregateCaptureFailed(capturer, msg);
            lock (_sync)
            {
                if (_disposed || !_enabled)
                {
                    _ = Task.Run(() => { try { capturer.Dispose(); } catch { } });
                    return;
                }
                // 在线程启动前先登记实例，确保它即使立即失败，CaptureFailed 也能识别并重建。
                _aggregateCapturer = capturer;
            }

            try
            {
                capturer.StartAsync(pid).GetAwaiter().GetResult();
            }
            catch
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_aggregateCapturer, capturer)) _aggregateCapturer = null;
                }
                throw;
            }
            Serilog.Log.Information("SystemRenderReferenceManager: 聚合 Process Loopback 启动 Exclude PID={Pid}", pid);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "SystemRenderReferenceManager: 聚合 Process Loopback 启动失败，回退到 App/设备级 loopback");
        }
        finally
        {
            _aggregateStartGate.Release();
        }
    }

    private void HandleAggregateCaptureFailed(LoopbackCapturer failedCapturer, string message)
    {
        bool restart;
        lock (_sync)
        {
            if (!ReferenceEquals(_aggregateCapturer, failedCapturer)) return;
            _aggregateCapturer = null;
            _aggregateChannel = new RenderReferenceChannel("aggregate", "全系统聚合参考");
            restart = _enabled && !_disposed;
        }

        Serilog.Log.Warning("SystemRenderReferenceManager: 聚合 Process Loopback 捕获失败 {Msg}，将重新创建", message);
        _ = Task.Run(() => { try { failedCapturer.Dispose(); } catch { } });
        if (restart) _ = Task.Run(StartAggregateCapturer);
    }

    private float[] _aggregateMono = new float[4096];
    private void EnsureAggregateMonoBuffer(int frames)
    {
        if (_aggregateMono.Length < frames)
            _aggregateMono = new float[frames];
    }

    private void RefreshEndpoints()
    {
        var found = new Dictionary<string, (MMDevice Device, string Name)>();
        MMDeviceCollection? collection = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            collection = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int i = 0; i < collection.Count; i++)
            {
                var device = collection[i];
                try
                {
                    string name = device.FriendlyName;
                    string metadata = EndpointMetadataReader.GetRenderEndpointMetadata(device.ID);
                    if (IsExcludedEndpoint(name, metadata))
                    {
                        device.Dispose();
                        continue;
                    }
                    found[device.ID] = (device, name);
                }
                catch
                {
                    try { device.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "SystemRenderReferenceManager: 枚举播放端点失败");
        }
        finally
        {
            if (collection != null) ReleaseCollection(collection);
        }

        List<RenderReferenceCapturer> toDispose = new();
        lock (_sync)
        {
            if (!_enabled || _disposed)
            {
                foreach (var item in found.Values) item.Device.Dispose();
                return;
            }

            foreach (string existing in _captures.Keys.Where(id => !found.ContainsKey(id)).ToList())
            {
                toDispose.Add(_captures[existing].Capturer);
                Serilog.Log.Information("AEC参考设备移除: {Name}", _captures[existing].Channel.DeviceName);
                _captures.Remove(existing);
            }

            foreach (var pair in found.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (_captures.ContainsKey(pair.Key))
                {
                    pair.Value.Device.Dispose();
                    continue;
                }

                var channel = new RenderReferenceChannel(pair.Key, pair.Value.Name);
                var capturer = new RenderReferenceCapturer(pair.Value.Device, channel);
                try
                {
                    capturer.Start();
                    _captures[pair.Key] = (channel, capturer);
                    Serilog.Log.Information("AEC参考设备加入: {Name}", pair.Value.Name);
                }
                catch (Exception ex)
                {
                    capturer.Dispose();
                    Serilog.Log.Warning(ex, "SystemRenderReferenceManager: 参考设备启动失败 {Name}", pair.Value.Name);
                }
            }
            RebuildChannelSnapshot();
        }

        foreach (var capturer in toDispose) _ = Task.Run(capturer.Dispose);
    }

    private void LogReferenceStatsIfDue()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastStatsLogTick) < 60_000) return;
        Interlocked.Exchange(ref _lastStatsLogTick, now);

        RenderReferenceChannel? aggregate;
        RenderReferenceChannel? appFallback;
        RenderReferenceChannel[] endpoints;
        lock (_sync)
        {
            aggregate = _aggregateChannel;
            appFallback = _appFallbackChannel;
            endpoints = _endpointSnapshot;
        }

        if (aggregate != null) LogStats(aggregate);
        if (appFallback != null) LogStats(appFallback);
        foreach (var channel in endpoints) LogStats(channel);

        Serilog.Log.Information("AEC参考主源: {Source}", _currentSourceName ?? "None");
    }

    private static void LogStats(RenderReferenceChannel channel)
    {
        RenderReferenceStats stats = channel.GetStats();
        Serilog.Log.Information(
            "AEC参考统计: Device={Device} Buffered={Buffered} Drop={Dropped} Repeat={Repeated} UnderrunFrames={Underruns} OverrunSamples={Overruns}",
            stats.DeviceName,
            stats.BufferedSamples,
            stats.DriftDroppedSamples,
            stats.DriftRepeatedSamples,
            stats.UnderrunFrames,
            stats.OverrunSamples);
    }

    /// <summary>
    /// 将进程级 loopback 捕获的 App 音频喂入 AEC 参考回退通道。
    /// 当设备级 loopback 失效（如 USB 音箱驱动不支持）时，这是唯一的参考来源。
    /// 输入为交错立体声 float（与 FeedApp 相同格式），内部下混为单声道。
    /// </summary>
    private float[] _appRefMono = new float[4096];
    public void FeedAppReference(LoopbackCapturePacket packet, int offset = 0)
    {
        var appFallback = _appFallbackChannel;
        if (packet.Count <= 0 || appFallback == null) return;
        // 聚合健康时不维护一个永远没人消费的备用 FIFO；否则会持续满载覆盖并产生巨量 Overrun。
        if (!AecReferenceSourceSelector.ShouldBufferAppFallback(_aggregateChannel)) return;

        // 下混立体声为单声道（考虑 offset）
        int frames = packet.Count / 2;
        if (_appRefMono.Length < frames)
            Array.Resize(ref _appRefMono, frames);
        for (int i = 0; i < frames; i++)
        {
            int src = offset + i * 2;
            _appRefMono[i] = (packet.Samples[src] + packet.Samples[src + 1]) * 0.5f;
        }

        appFallback.Write(
            _appRefMono,
            frames,
            packet.DevicePosition,
            packet.QpcPosition100Ns,
            packet.TimestampReliable && !packet.HasDiscontinuity,
            packet.HasDiscontinuity);
    }

    public bool TryReadFrame(float[] interleaved, int frameSize)
    {
        // ChannelCount 稳定为 1（启用时）。AEC 每帧只从选择器挑出的唯一主源读取，
        // 不再把多路参考同时下混——同一段声音以不同延迟叠加会让 AEC3 收敛变差。
        if (_channelCount <= 0 || interleaved.Length < frameSize) return false;

        RenderReferenceChannel? aggregate;
        RenderReferenceChannel? appFallback;
        RenderReferenceChannel[] endpoints;
        lock (_sync)
        {
            if (!_enabled) return false;
            aggregate = _aggregateChannel;
            appFallback = _appFallbackChannel;
            endpoints = _endpointSnapshot;
        }

        RenderReferenceChannel? primary = AecReferenceSourceSelector.Select(aggregate, appFallback, endpoints);
        if (primary == null)
        {
            UpdateCurrentSource(null);
            Array.Clear(interleaved, 0, frameSize);
            return false;
        }

        if (!ReferenceEquals(primary, _currentSource))
            primary.ResetToLatestWindow(RenderReferenceChannel.TargetBufferedSamples);
        UpdateCurrentSource(primary);
        if (primary.ConsumeLastWriteDiscontinuity())
            Interlocked.Increment(ref _generation);
        bool hadAudio = primary.ReadFrame(interleaved, 0, frameSize, 0, 1);
        if (!hadAudio) Array.Clear(interleaved, 0, frameSize);
        return hadAudio;
    }

    private void UpdateCurrentSource(RenderReferenceChannel? source)
    {
        if (!ReferenceEquals(_currentSource, source))
            Interlocked.Increment(ref _generation);
        _currentSource = source;
        string name = source?.DeviceName ?? "None";
        string current = _currentSourceName ?? "None";
        if (!string.Equals(current, name, StringComparison.Ordinal))
        {
            _currentSourceName = name;
            Serilog.Log.Information("AEC参考源切换: {Source}", name);
        }
    }

    private void RebuildChannelSnapshot()
    {
        // 快照现在只包含设备级 endpoint loopback 通道；聚合和 App 回退由 TryReadFrame
        // 直接经 AecReferenceSourceSelector 选择，不再混入这个数组。
        var channels = _captures.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Value.Channel)
            .ToArray();
        _endpointSnapshot = channels;
    }

    private void Stop()
    {
        CancellationTokenSource? cts;
        RenderReferenceCapturer[] captures;
        LoopbackCapturer? aggregateCapturer;
        lock (_sync)
        {
            cts = _cts;
            _cts = null;
            captures = _captures.Values.Select(x => x.Capturer).ToArray();
            _captures.Clear();
            _appFallbackChannel = null;
            _aggregateChannel = null;
            aggregateCapturer = _aggregateCapturer;
            _aggregateCapturer = null;
            _endpointSnapshot = Array.Empty<RenderReferenceChannel>();
            _channelCount = 0;
            _currentSource = null;
            _currentSourceName = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        foreach (var capture in captures) _ = Task.Run(capture.Dispose);
        if (aggregateCapturer != null) _ = Task.Run(() => { try { aggregateCapturer.Dispose(); } catch { } });
    }

    private static void ReleaseCollection(MMDeviceCollection collection)
    {
        if (MmDeviceCollectionField == null) return;
        try
        {
            if (MmDeviceCollectionField.GetValue(collection) is object com)
                Marshal.ReleaseComObject(com);
        }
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
