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
    // ★ _appFallbackChannel 是"当前 fallback PID 绑定"的通道：切换 PID 时整体替换为新实例，
    //   旧实例被遗弃，旧 PID 的迟到 packet 通过 PID 身份守卫丢弃，绝不写进新 PID 的 FIFO。
    private volatile RenderReferenceChannel? _appFallbackChannel;
    // 当前唯一允许把进程级 loopback 喂入 App fallback 通道的 PID。
    // FeedAppReference 在回调线程上读这个 volatile 字段做身份守卫，不加锁。
    private volatile int _appFallbackPid;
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

    // ── 欠载 episode 追踪：每个 episode 只记开始/恢复各一条，不逐帧刷日志 ──
    private RenderReferenceChannel? _episodeSource;
    private long _episodeStartTick;
    private long _rebufferStartTick;
    private RenderReferenceReadStatus _lastReadStatus = RenderReferenceReadStatus.StartupBuffering;
    // _loggedFirstReadyForCurrentSource 在两种情况下重置：
    //   1) 主源 channel 实例变化（切源）；
    //   2) 同一 channel 读取到 explicit Discontinuity（新 reference timeline epoch）。
    // 短 HardUnderrun/Rebuffering 不重置，避免每次水位抖动都误判为新 AEC epoch。
    private bool _loggedFirstReadyForCurrentSource;
    // 测试用：first-ready 日志累计次数与最后一次记录时的 generation 快照。
    private int _firstReadyLogCount;
    private int _lastFirstReadyGeneration;

    public int ChannelCount => _channelCount;
    public int Generation => Volatile.Read(ref _generation);
    internal int FirstReadyLogCount => _firstReadyLogCount;
    internal int LastFirstReadyGeneration => _lastFirstReadyGeneration;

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
                // StartAsync 的真实顺序是先配置 fallback PID、后启用 manager。
                // 若 disabled 期间已经指定了 PID，首次启用时必须物化其绑定通道，
                // 否则 FeedAppReference 会因 null channel 丢掉整个会话的 fallback packet。
                // 这只是候选回退通道可接收数据，不是实际 AEC 主源切换，因此不增加 generation。
                if (_appFallbackPid != 0)
                    _appFallbackChannel = new RenderReferenceChannel("app-fallback", "App路径回退参考");
                _channelCount = 1;
                Serilog.Log.Information(
                    "AEC运行配置: ReferenceTargetMs=100 ReadyThresholdMs=110 DelayMode=NativeAuto FallbackMode=AggregateOnlyWithLegacyFallback");
            }
            else
            {
                _appFallbackChannel = null;
                _appFallbackPid = 0;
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
            // ★ 生命周期守卫：捕获创建时的 channel 实例，回调里用 ReferenceEquals(boundChannel, _aggregateChannel)
            //   判断这条回调是否仍属于当前生命周期。Stop()/HandleAggregateCaptureFailed 会替换 _aggregateChannel
            //   为新实例或置 null，旧 capturer 异步 Dispose 期间的迟到回调因此被自动丢弃，绝不写进新通道。
            //   每个聚合 capturer 独占一份 mono 下混缓冲（闭包捕获的局部变量，被闭包提升为字段，
            //   Array.Resize 直接改这个被捕获的变量，跨调用保持扩容结果），避免旧/新回调共享缓冲造成并发覆盖。
            var boundChannel = _aggregateChannel;
            float[] boundMono = new float[4096];
            capturer.SamplesAvailable += (_, args) =>
            {
                // 扩容在闭包内对被捕获的 boundMono 变量做，跨调用保持。
                int need = args.Count / 2;
                if (need > boundMono.Length) boundMono = new float[need];
                WriteAggregatePacket(boundChannel, boundMono, args);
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

    /// <summary>
    /// 测试专用：直接设置 _aggregateChannel 字段，模拟 Stop()/HandleAggregateCaptureFailed
    /// 替换通道实例后的生命周期边界。生产代码不调用。
    /// </summary>
    internal void SetAggregateChannelForTest(RenderReferenceChannel? channel)
    {
        lock (_sync)
        {
            _aggregateChannel = channel;
        }
    }

    internal void SetEndpointChannelsForTest(RenderReferenceChannel[] channels)
    {
        lock (_sync)
        {
            _endpointSnapshot = channels;
        }
    }

    /// <summary>
    /// 把聚合 capturer 的一包数据下混为单声道后写入其绑定的聚合参考通道。
    /// ★ 生命周期守卫：只有 boundChannel 仍是当前 _aggregateChannel 时才写入。
    ///   Stop()/HandleAggregateCaptureFailed 会把 _aggregateChannel 换成新实例或置 null，
    ///   旧 capturer 异步 Dispose 期间的迟到回调因此被自动丢弃，绝不污染新生命周期通道。
    ///   boundMono 是该 capturer 独占的下混缓冲（调用方闭包负责扩容），旧/新回调不共享，无并发覆盖。
    /// </summary>
    internal void WriteAggregatePacket(
        RenderReferenceChannel? boundChannel,
        float[] boundMono,
        LoopbackCapturePacket args)
    {
        // 聚合参考只供 AEC，绝不混入 VB-Cable 输出，也绝不本地监听。
        if (boundChannel == null) return;
        // 生命周期守卫：boundChannel 是创建 capturer 时捕获的；若 manager 已切到新通道，丢弃这条迟到回调。
        if (!ReferenceEquals(boundChannel, _aggregateChannel)) return;

        int frames = args.Count / 2;
        if (frames <= 0) return;
        var samples = args.Samples;
        int offset = 0;
        for (int i = 0; i < frames; i++)
        {
            boundMono[i] = (samples[offset] + samples[offset + 1]) * 0.5f;
            offset += 2;
        }
        boundChannel.Write(
            boundMono,
            frames,
            args.DevicePosition,
            args.QpcPosition100Ns,
            args.TimestampReliable && !args.HasDiscontinuity,
            args.HasDiscontinuity);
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
        if (now - Interlocked.Read(ref _lastStatsLogTick) < StatsLogIntervalMs) return;
        Interlocked.Exchange(ref _lastStatsLogTick, now);

        RenderReferenceChannel? aggregate;
        RenderReferenceChannel? appFallback;
        RenderReferenceChannel[] endpoints;
        RenderReferenceChannel? currentSource;
        lock (_sync)
        {
            aggregate = _aggregateChannel;
            appFallback = _appFallbackChannel;
            endpoints = _endpointSnapshot;
            currentSource = _currentSource;
        }

        if (aggregate != null) LogStats(aggregate, ReferenceEquals(aggregate, currentSource));
        if (appFallback != null) LogStats(appFallback, ReferenceEquals(appFallback, currentSource));
        foreach (var channel in endpoints) LogStats(channel, ReferenceEquals(channel, currentSource));

        Serilog.Log.Information("AEC参考主源: {Source}", _currentSourceName ?? "None");
    }

    private const long StatsLogIntervalMs = 10_000;

    private static void LogStats(RenderReferenceChannel channel, bool isCurrent)
    {
        RenderReferenceIntervalStats delta = channel.TakeIntervalStats();
        Serilog.Log.Information(
            "AEC参考连续性: Source={Source} Current={Current} Buffer={Buffered} Target={Target} " +
            "RepeatDelta={Repeated} DropDelta={Dropped} HardDelta={Hard} EpisodesDelta={Episodes} " +
            "MaxUnavailable={MaxUnavailable} MaxPacketGapMs={MaxGap} DiscontinuityDelta={Discontinuities} " +
            "UnderrunDelta={Underruns} OverrunDelta={Overruns} TrimmedDelta={Trimmed}",
            delta.DeviceName,
            isCurrent,
            delta.BufferedSamples,
            RenderReferenceChannel.TargetBufferedSamples,
            delta.DriftRepeatedSamples,
            delta.DriftDroppedSamples,
            delta.HardUnderrunFrames,
            delta.UnderrunEpisodes,
            delta.MaxConsecutiveUnavailableFrames,
            delta.MaxPacketGapMs,
            delta.Discontinuities,
            delta.UnderrunFrames,
            delta.OverrunSamples,
            delta.TrimmedSamples);
    }

    /// <summary>
    /// 将进程级 loopback 捕获的 App 音频喂入 AEC 参考回退通道。
    /// 当设备级 loopback 失效（如 USB 音箱驱动不支持）时，这是唯一的参考来源。
    /// 输入为交错立体声 float（与 FeedApp 相同格式），内部下混为单声道。
    /// ★ PID 身份守卫：只有 pid 等于当前 _appFallbackPid 的回调才允许写入。
    ///   boundMono 必须由调用方（每个 LoopbackCapturer 的闭包）独占提供，长度至少为 packet.Count / 2。
    ///   不能在 manager 级复用 scratch：旧/新 PID 的迟到回调可并发执行，若共享数组会在另一条 FIFO
    ///   复制期间覆盖样本，导致新 fallback reference 混入旧进程音频。
    ///   回调热路径只读 volatile 字段做比较，不加锁。
    /// </summary>
    internal void FeedAppReference(int pid, float[] boundMono, LoopbackCapturePacket packet, int offset = 0)
    {
        var appFallback = _appFallbackChannel;
        // 身份守卫：pid 必须与当前 fallback PID 一致，且回调取到的通道实例必须仍是当前绑定的实例。
        // 任一不满足直接丢弃--这是旧 PID 迟到包的唯一拦截点。
        if (pid != _appFallbackPid || packet.Count <= 0 || appFallback == null) return;
        // 聚合健康时不维护一个永远没人消费的备用 FIFO；否则会持续满载覆盖并产生巨量 Overrun。
        if (!AecReferenceSourceSelector.ShouldBufferAppFallback(_aggregateChannel)) return;

        // 下混立体声为单声道（考虑 offset）。boundMono 是调用方独占缓冲，长度由调用方保证。
        int frames = packet.Count / 2;
        if (boundMono.Length < frames)
            throw new ArgumentException("App fallback scratch buffer is shorter than the packet frame count.", nameof(boundMono));
        for (int i = 0; i < frames; i++)
        {
            int src = offset + i * 2;
            boundMono[i] = (packet.Samples[src] + packet.Samples[src + 1]) * 0.5f;
        }

        appFallback.Write(
            boundMono,
            frames,
            packet.DevicePosition,
            packet.QpcPosition100Ns,
            packet.TimestampReliable && !packet.HasDiscontinuity,
            packet.HasDiscontinuity);
    }

    /// <summary>
    /// 切换 App fallback PID：整体替换 fallback 通道为新实例（空 FIFO），并增 generation。
    /// 这是"真实切源"--旧 PID 的积压音频与新 PID 不是同一来源，AEC 必须重建自适应状态。
    /// 在 _sync 内执行字段替换；回调线程读 volatile 字段做身份守卫，不加锁。
    /// <summary>
    /// 切换 App fallback PID：整体替换 fallback 通道为新实例（空 FIFO）。
    /// 这只是"候选 fallback binding 改变"，不直接代表 AEC 实际主参考切换。
    /// generation 只在 manager 选中非空主源时由 UpdateCurrentSource 统一增加，
    /// 或在 read-side Discontinuity 时增加；这里不再无条件 Increment。
    /// 即使 PID 没变（重复调用），也强制重建以保证 FIFO 干净。
    /// </summary>
    internal void SwitchAppFallbackPid(int pid)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _appFallbackPid = pid;
            // 未启用时不创建通道：FeedAppReference 的 appFallback==null 守卫会丢弃一切写入。
            // 启用后通过 SetEnabled(true) 物化此前配置的 PID。
            if (!_enabled) return;
            // 整体替换：旧实例被遗弃，旧 PID 的迟到回调因 _appFallbackPid 不匹配被挡掉；
            // 即使有回调在替换前已读到旧实例引用，它写入的是已被 manager 遗弃的 FIFO，不影响新通道。
            _appFallbackChannel = new RenderReferenceChannel("app-fallback", "App路径回退参考");
        }
    }

    /// <summary>当前 App fallback 通道的缓冲样本数（测试用）。未启用时返回 0。</summary>
    internal int AppFallbackBufferedSamples => _appFallbackChannel?.BufferedSamples ?? 0;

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

        // 切源时只保留最新窗口，并按新的 readiness 水位重新缓冲，
        // 避免把未知年龄的积压样本当作对齐好的参考直接送入 AEC3。
        if (!ReferenceEquals(primary, _currentSource))
            primary.ResetToLatestWindow(RenderReferenceChannel.ReadyThresholdSamples);
        UpdateCurrentSource(primary);

        RenderReferenceReadResult result = primary.ReadFrameDetailed(interleaved, 0, frameSize, 0, 1);

        // 只有 WASAPI 明确报告时间线中断才让 AEC3 重建自适应状态。
        // 短暂重缓冲不 Reset：否则每次调度抖动都会丢掉已收敛的滤波器。
        // generation snapshot 传给 TrackReadStatus，使 first-ready 日志能携带对应 epoch 的 generation。
        int generationSnapshot;
        if (result.Status == RenderReferenceReadStatus.Discontinuity)
            generationSnapshot = Interlocked.Increment(ref _generation);
        else
            generationSnapshot = Volatile.Read(ref _generation);

        TrackReadStatus(primary, result, generationSnapshot);

        if (!result.IsReady)
        {
            Array.Clear(interleaved, 0, frameSize);
            return false;
        }
        return true;
    }

    /// <summary>
    /// 追踪 reference 读状态的 episode 边界，只在"进入欠载"和"恢复 Ready"各记一条日志。
    /// StartupBuffering 不算欠载（首次启动建立水位是正常行为）。
    /// 主源切换或同源 explicit Discontinuity 都会开启新的 AEC reference epoch：
    /// 重置 first-ready 标志，使新 epoch 的第一个 Ready 重新记录 AEC参考首次就绪。
    /// generationSnapshot 是本帧对应的 generation，写入日志便于和 processor 侧冷启动日志对齐。
    /// </summary>
    private void TrackReadStatus(RenderReferenceChannel source, RenderReferenceReadResult result, int generationSnapshot)
    {
        long now = Environment.TickCount64;

        // 主源切换：丢弃旧 episode，不产生跨源的恢复日志。
        if (!ReferenceEquals(_episodeSource, source))
        {
            _episodeSource = source;
            _episodeStartTick = 0;
            _rebufferStartTick = 0;
            _loggedFirstReadyForCurrentSource = false;
            _lastReadStatus = result.Status;
            LogFirstReadyIfNeeded(source, result, now, generationSnapshot);
            return;
        }

        // 同一 source 的 explicit Discontinuity：新 reference timeline epoch，
        // 重置 first-ready 标志（不重置 episode 统计，欠载恢复日志仍按现有逻辑）。
        if (result.Status == RenderReferenceReadStatus.Discontinuity)
            _loggedFirstReadyForCurrentSource = false;

        bool wasReady = _lastReadStatus == RenderReferenceReadStatus.Ready;
        bool isUnavailable = result.Status is RenderReferenceReadStatus.HardUnderrun
            or RenderReferenceReadStatus.Rebuffering
            or RenderReferenceReadStatus.Discontinuity;

        if (isUnavailable)
        {
            // 只有从 Ready 掉下来才是新 episode 的开始；重复的不可用帧不刷日志
            if (wasReady)
            {
                _episodeStartTick = now;
                _rebufferStartTick = 0;
                Serilog.Log.Information(
                    "AEC参考欠载开始: Source={Source} Generation={Generation} Buffer={Buffered} Required=479",
                    source.DeviceName, generationSnapshot, result.BufferedSamples);
            }
            // 记录重缓冲阶段的起点（HardUnderrun 之后第一个 Rebuffering 帧）
            if (result.Status == RenderReferenceReadStatus.Rebuffering && _rebufferStartTick == 0)
                _rebufferStartTick = now;
        }
        else if (result.Status == RenderReferenceReadStatus.Ready && _episodeStartTick != 0)
        {
            long durationMs = now - _episodeStartTick;
            long rebufferMs = _rebufferStartTick == 0 ? 0 : now - _rebufferStartTick;
            Serilog.Log.Information(
                "AEC参考欠载恢复: Source={Source} Generation={Generation} DurationMs={Duration} RebufferMs={Rebuffer} Switched=false",
                source.DeviceName, generationSnapshot, durationMs, rebufferMs);
            _episodeStartTick = 0;
            _rebufferStartTick = 0;
        }

        // first-ready 与"欠载恢复"可在同一首次 Ready 帧同时记录：
        // 恢复日志表示 episode 结束，first-ready 表示新 epoch 的首个可送 AEC 的参考帧。
        // 必须独立于上面的 else-if 链，否则会被推迟到下一帧。
        LogFirstReadyIfNeeded(source, result, now, generationSnapshot);

        _lastReadStatus = result.Status;
    }

    private void LogFirstReadyIfNeeded(
        RenderReferenceChannel source,
        RenderReferenceReadResult result,
        long now,
        int generationSnapshot)
    {
        if (result.Status != RenderReferenceReadStatus.Ready || _loggedFirstReadyForCurrentSource)
            return;

        _loggedFirstReadyForCurrentSource = true;
        _firstReadyLogCount++;
        _lastFirstReadyGeneration = generationSnapshot;
        long firstWrite = source.FirstWriteTick;
        long waitMs = firstWrite > 0 ? now - firstWrite : 0;
        Serilog.Log.Information(
            "AEC参考首次就绪: Source={Source} Generation={Generation} BufferedAfterRead={Buffered} WaitFromFirstPacketMs={Wait}",
            source.DeviceName, generationSnapshot, result.BufferedSamples, waitMs);
    }

    private void UpdateCurrentSource(RenderReferenceChannel? source)
    {
        // generation 只表示"实际被选中、会被送入 AEC 的非空主源"的切换。
        // null 表示本帧无可用参考、AEC fail-open，不是新 AEC epoch；
        // 否则 oldFallback->None->newFallback 会因 None 中间态产生两次 generation 增量。
        if (source != null && !ReferenceEquals(_currentSource, source))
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
            _appFallbackPid = 0;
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
