namespace VoicePipe.Audio;

/// <summary>一个播放端点的有界 48kHz 单声道参考 FIFO。</summary>
/// <remarks>
/// 当捕获时钟与管线时钟存在漂移时，FIFO 水位会缓慢偏离目标。旧实现直接 drop/repeat
/// 单个 sample 修正水位，但每次 drop/repeat 都在参考信号中产生硬不连续，AEC 自适应
/// 滤波器无法稳定收敛。本实现改为帧内线性插值：当 drift 超过阈值时，将 1 sample 的
/// 修正平滑分布到整个 480-sample 帧（步长 = 479/480 或 481/480），输出仍是连续的。
/// </remarks>
internal sealed class RenderReferenceChannel
{
    private const int DefaultCapacity = AudioFormat.SampleRate / 2; // 500ms
    private readonly int _capacity; // 可配置容量，默认 500ms
    // 目标缓冲 100ms：读后保留 100ms reference 历史。100ms 只增加 AEC 参考历史年龄，
    // 不增加 VB-Cable 麦克风输出延迟；实际年龄由读出帧 QPC 进入 stream_delay_ms 补偿。
    internal const int TargetBufferedSamples = MicrophoneFrameProcessor.FrameSize * 10; // 100ms (4800 samples)
    // readiness 阈值：100ms 保留水位 + 当前要读的 10ms 帧 = 110ms (5280 samples)
    internal const int ReadyThresholdSamples = TargetBufferedSamples + MicrophoneFrameProcessor.FrameSize; // 110ms
    // 滞后带 20ms：只有水位偏离目标超过 20ms 才触发 drift 修正，避免突发抖动引起的震荡。
    internal const int DriftHysteresisSamples = MicrophoneFrameProcessor.FrameSize * 2; // 20ms (960 samples)
    private const int MinimumValidSourceSamples = MicrophoneFrameProcessor.FrameSize - 1; // 479
    private const int MaximumValidSourceSamples = MicrophoneFrameProcessor.FrameSize + 1; // 481
    private readonly float[] _buffer;
    private readonly object _sync = new();
    private int _read;
    private int _write;
    private int _available;
    // 状态机：替代旧的 _startupDelaySamples 计数器。
    // _isBuffering=true 时不消费数据，等待 FIFO 达到 ReadyThresholdSamples。
    // _hasStarted 区分首次启动（StartupBuffering）和欠载后重缓冲（Rebuffering）。
    private bool _isBuffering = true;
    private bool _hasStarted;
    private bool _pendingReadDiscontinuity;
    private long _lastWriteTick;
    private ulong _nextReadDevicePosition;
    private ulong _nextReadQpcPosition100Ns;
    private AudioPacketTiming _lastPacketTiming;
    private AudioPacketTiming _lastReadFrameTiming;
    private bool _hasReliablePacketTiming;
    private bool _hasReliableReadTiming;
    private bool _lastReadFrameTimingReliable;
    private bool _lastWriteHadDiscontinuity;
    private long _firstWriteTick;
    /// <summary>
    /// 当前 reference timeline epoch 的首个非空 packet 写入 tick。
    /// 普通 packet 只在首次（_firstWriteTick==0）设置；explicit discontinuity packet 重设为新 epoch 起点。
    /// 这样 manager 的 AEC参考首次就绪 日志中的 WaitFromFirstPacketMs 反映的是本 epoch 首包到就绪的时长，
    /// 而不是 channel 创建后的永久首包时间。HardUnderrun/Rebuffering/ResetToLatestWindow 不重设，
    /// 避免把短暂调度抖动误判为新 AEC epoch。
    /// </summary>
    internal long FirstWriteTick => Interlocked.Read(ref _firstWriteTick);

    // ── Phase A 连续性诊断：累计值 + 10秒区间值 ──
    // 累计值用于长时趋势和测试；区间值由 TakeIntervalStats() 取走并清零，
    // 用于周期日志区分"正常时钟漂移"与"成簇断流"。
    private long _hardUnderrunFrames;
    private long _underrunEpisodes;
    private long _currentConsecutiveUnavailableFrames;
    private long _maxConsecutiveUnavailableFrames;
    private long _maxPacketGapMs;
    private long _discontinuities;
    private long _trimmedSamples;
    private ulong _lastReliablePacketEndQpc100Ns;

    private long _intervalOverrunSamples;
    private long _intervalUnderrunFrames;
    private long _intervalDriftDroppedSamples;
    private long _intervalDriftRepeatedSamples;
    private long _intervalHardUnderrunFrames;
    private long _intervalUnderrunEpisodes;
    private long _intervalMaxConsecutiveUnavailableFrames;
    private long _intervalMaxPacketGapMs;
    private long _intervalDiscontinuities;
    private long _intervalTrimmedSamples;

    public string DeviceId { get; }
    public string DeviceName { get; }
    internal int BufferedSamples { get { lock (_sync) return _available; } }
    internal long LastWriteTick => Interlocked.Read(ref _lastWriteTick);
    internal long OverrunSamples { get; private set; }
    internal long UnderrunFrames { get; private set; }
    internal long DriftDroppedSamples { get; private set; }
    internal long DriftRepeatedSamples { get; private set; }

    public RenderReferenceChannel(string deviceId, string deviceName, int capacitySamples = 0)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        _capacity = capacitySamples > 0 ? capacitySamples : DefaultCapacity;
        _buffer = new float[_capacity];
    }

    public void Write(float[] samples, int count)
        => Write(samples, count, 0, 0, timestampReliable: false, hasDiscontinuity: false);

    internal void Write(
        float[] samples,
        int count,
        ulong devicePosition,
        ulong qpcPosition100Ns,
        bool timestampReliable,
        bool hasDiscontinuity = false)
    {
        if (count <= 0) return;
        // 保存原始 count 用于 packet-duration 计算；下方 count 可能被 capacity 裁剪。
        int originalCount = count;
        lock (_sync)
        {
            long nowTick = Environment.TickCount64;
            Interlocked.Exchange(ref _lastWriteTick, nowTick);
            _lastWriteHadDiscontinuity |= hasDiscontinuity;
            if (hasDiscontinuity)
            {
                _discontinuities++;
                _intervalDiscontinuities++;
                _lastReliablePacketEndQpc100Ns = 0;
                ClearQueuedDataLocked();
                _pendingReadDiscontinuity = true;
                _isBuffering = true;
                _hasStarted = true;
                // 新 reference timeline epoch：重设首包 tick，使下游 first-ready 日志的
                // WaitFromFirstPacketMs 反映本 epoch 而非 channel 创建以来的首包。
                Interlocked.Exchange(ref _firstWriteTick, nowTick);
            }
            else
            {
                // 普通 packet 仅在首次（_firstWriteTick==0）设置 epoch 起点。
                Interlocked.CompareExchange(ref _firstWriteTick, nowTick, 0);
            }
            // packet gap：只在可靠 packet 之间，按"上一 packet 末尾 -> 当前 packet 开头"
            // 计算真实空洞。绝不用 packet-start 间距，否则每个正常 10ms packet 周期都会被
            // 误记为 10ms gap。
            if (timestampReliable)
            {
                if (_lastReliablePacketEndQpc100Ns != 0 &&
                    qpcPosition100Ns > _lastReliablePacketEndQpc100Ns)
                {
                    long gapMs = (long)((qpcPosition100Ns - _lastReliablePacketEndQpc100Ns) / 10_000UL);
                    _maxPacketGapMs = Math.Max(_maxPacketGapMs, gapMs);
                    _intervalMaxPacketGapMs = Math.Max(_intervalMaxPacketGapMs, gapMs);
                }

                ulong packetDuration100Ns = (ulong)((long)originalCount * 10_000_000 / AudioFormat.SampleRate);
                _lastReliablePacketEndQpc100Ns = qpcPosition100Ns + packetDuration100Ns;
            }
            else
            {
                _lastReliablePacketEndQpc100Ns = 0;
            }
            _hasReliablePacketTiming = timestampReliable;
            if (timestampReliable)
            {
                _lastPacketTiming = new AudioPacketTiming(devicePosition, qpcPosition100Ns, count);
                // ★ 重锚水位守卫：只在 _available 极端偏离 TargetBufferedSamples 时才跳过重锚。
                //   正常漂移波动（479/481 修正导致 _available 在 3360-5760 间波动）不影响重锚精度，
                //   因为 queuedDuration 仍然近似正确（±1 sample 误差可忽略）。
                //   只有 packet gap 排空后突发填入（_available 接近 0 或远超 Target*1.5）时，
                //   queuedDuration 才严重失真，需要跳过重锚防止 raw delay 跳变。
                //   阈值：TargetBufferedSamples 的 50%-150%（2400-7200），远超正常漂移范围。
                bool waterLevelExtreme = _available < TargetBufferedSamples / 2
                                      || _available > TargetBufferedSamples * 3 / 2;
                if (!waterLevelExtreme || !_hasReliableReadTiming)
                {
                    // 水位正常或首次锚定时执行重锚。
                    _nextReadDevicePosition = devicePosition - (ulong)Math.Min(_available, (int)Math.Min(devicePosition, int.MaxValue));
                    long queued100Ns = (long)_available * 10_000_000 / AudioFormat.SampleRate;
                    _nextReadQpcPosition100Ns = qpcPosition100Ns > (ulong)queued100Ns
                        ? qpcPosition100Ns - (ulong)queued100Ns
                        : 0;
                    _hasReliableReadTiming = _nextReadQpcPosition100Ns != 0;
                }
                // 水位极端且已有可靠读头时间线时：跳过重锚，AdvanceReadTimingLocked 继续按名义 48000Hz 递推。
                // 正常漂移范围内仍然每包重锚，防止单调漂移回归。
            }
            else
            {
                _hasReliableReadTiming = false;
            }
            int start = 0;
            if (count > _capacity)
            {
                start = count - _capacity;
                OverrunSamples += start;
                _intervalOverrunSamples += start;
                count = _capacity;
                AdvanceReadTimingLocked(start);
            }
            for (int i = 0; i < count; i++)
            {
                float sample = samples[start + i];
                _buffer[_write] = sample;
                _write = (_write + 1) % _capacity;
                if (_available == _capacity)
                {
                    _read = (_read + 1) % _capacity;
                    OverrunSamples++;
                    _intervalOverrunSamples++;
                    AdvanceReadTimingLocked(1);
                }
                else
                {
                    _available++;
                }
            }
        }
    }

    internal bool TryGetLastPacketTiming(out AudioPacketTiming timing)
    {
        lock (_sync)
        {
            timing = _lastPacketTiming;
            return _hasReliablePacketTiming;
        }
    }

    internal bool ConsumeLastWriteDiscontinuity()
    {
        lock (_sync)
        {
            bool discontinuity = _lastWriteHadDiscontinuity;
            _lastWriteHadDiscontinuity = false;
            return discontinuity;
        }
    }

    internal bool TryGetLastReadFrameTiming(out AudioPacketTiming timing)
    {
        lock (_sync)
        {
            timing = _lastReadFrameTiming;
            return _lastReadFrameTimingReliable && timing.FrameCount > 0;
        }
    }

    internal RenderReferenceStats GetStats()
    {
        lock (_sync)
        {
            return new RenderReferenceStats(
                DeviceId,
                DeviceName,
                _available,
                OverrunSamples,
                UnderrunFrames,
                DriftDroppedSamples,
                DriftRepeatedSamples,
                _hardUnderrunFrames,
                _underrunEpisodes,
                _maxConsecutiveUnavailableFrames,
                _maxPacketGapMs,
                _discontinuities,
                _trimmedSamples);
        }
    }

    /// <summary>
    /// 取走最近 10 秒的区间统计快照并清零区间计数器（累计值保留）。
    /// 必须在同一个 _sync 锁内返回并清零，避免 manager 在多线程间用两个生命周期快照
    /// 相减时出现竞态，也确保 MaxPacketGapMs 表示最近区间而不是生命周期峰值。
    /// </summary>
    internal RenderReferenceIntervalStats TakeIntervalStats()
    {
        lock (_sync)
        {
            var snapshot = new RenderReferenceIntervalStats(
                DeviceId,
                DeviceName,
                _available,
                _intervalOverrunSamples,
                _intervalUnderrunFrames,
                _intervalDriftDroppedSamples,
                _intervalDriftRepeatedSamples,
                _intervalHardUnderrunFrames,
                _intervalUnderrunEpisodes,
                _intervalMaxConsecutiveUnavailableFrames,
                _intervalMaxPacketGapMs,
                _intervalDiscontinuities,
                _intervalTrimmedSamples);

            _intervalOverrunSamples = 0;
            _intervalUnderrunFrames = 0;
            _intervalDriftDroppedSamples = 0;
            _intervalDriftRepeatedSamples = 0;
            _intervalHardUnderrunFrames = 0;
            _intervalUnderrunEpisodes = 0;
            _intervalMaxConsecutiveUnavailableFrames = 0;
            _intervalMaxPacketGapMs = 0;
            _intervalDiscontinuities = 0;
            _intervalTrimmedSamples = 0;
            return snapshot;
        }
    }

    private void RecordHardUnderrunLocked()
    {
        _hardUnderrunFrames++;
        _intervalHardUnderrunFrames++;
    }

    /// <summary>
    /// 记录本帧 reference 是否"不可用"，并维护连续不可用帧数 / episode 计数。
    /// Phase B：少于 479 个源样本时不消费、不合成伪参考，进入 HardUnderrun/Rebuffering；
    /// 本方法只用于诊断分类（连续不可用帧数 / episode），不改变听感行为。
    /// </summary>
    private void RecordReferenceAvailabilityLocked(bool unavailable)
    {
        if (!unavailable)
        {
            _currentConsecutiveUnavailableFrames = 0;
            return;
        }

        if (_currentConsecutiveUnavailableFrames == 0)
        {
            _underrunEpisodes++;
            _intervalUnderrunEpisodes++;
        }

        _currentConsecutiveUnavailableFrames++;
        _maxConsecutiveUnavailableFrames = Math.Max(
            _maxConsecutiveUnavailableFrames,
            _currentConsecutiveUnavailableFrames);
        _intervalMaxConsecutiveUnavailableFrames = Math.Max(
            _intervalMaxConsecutiveUnavailableFrames,
            _currentConsecutiveUnavailableFrames);
    }

    /// <summary>
    /// 切换到该通道作为主参考前，丢弃长期未消费造成的旧积压，只保留最新窗口。
    /// 同时进入 buffering 状态，等待重新达到 readiness 阈值后才恢复读取。
    /// </summary>
    internal void ResetToLatestWindow(int samplesToKeep)
    {
        lock (_sync)
        {
            int keep = Math.Clamp(samplesToKeep, 0, _available);
            int drop = _available - keep;
            _read = (_read + drop) % _capacity;
            _available = keep;
            AdvanceReadTimingLocked(drop);
            _trimmedSamples += drop;
            _intervalTrimmedSamples += drop;
            _isBuffering = true;
            _hasStarted = true;
        }
    }

    public bool ReadFrame(float[] destination, int destinationOffset, int frameSize, int channelIndex, int channelCount)
        => ReadFrameDetailed(destination, destinationOffset, frameSize, channelIndex, channelCount).IsReady;

    /// <summary>
    /// Phase B 状态机读取：只允许 479/480/481 个连续源样本生成 480 个输出。
    /// 少于 479 时不消费残片、不生成伪参考，进入重缓冲。短重缓冲不 Reset AEC。
    /// 只有明确 discontinuity 才增加 generation。
    /// </summary>
    internal RenderReferenceReadResult ReadFrameDetailed(
        float[] destination,
        int destinationOffset,
        int frameSize,
        int channelIndex,
        int channelCount)
    {
        lock (_sync)
        {
            ClearDestination(destination, destinationOffset, frameSize, channelIndex, channelCount);
            _lastReadFrameTimingReliable = false;

            if (_pendingReadDiscontinuity)
            {
                _pendingReadDiscontinuity = false;
                _isBuffering = true;
                _hasStarted = true;
                return new(RenderReferenceReadStatus.Discontinuity, 0, _available);
            }

            if (_isBuffering)
            {
                if (_available < ReadyThresholdSamples)
                {
                    if (_hasStarted)
                    {
                        // 启动后水位类不可用帧：Rebuffering 计入 UnderrunFrames（启动期 StartupBuffering 不计）。
                        // 语义层次：UnderrunFrames ⊇ HardUnderrunFrames；前者覆盖"等水位"，后者仅 <479 硬断流。
                        UnderrunFrames++;
                        _intervalUnderrunFrames++;
                        RecordReferenceAvailabilityLocked(unavailable: true);
                    }
                    return new(
                        _hasStarted ? RenderReferenceReadStatus.Rebuffering : RenderReferenceReadStatus.StartupBuffering,
                        0,
                        _available);
                }

                _isBuffering = false;
                _hasStarted = true;
            }

            if (_available < MinimumValidSourceSamples)
            {
                _isBuffering = true;
                RecordHardUnderrunLocked();
                // HardUnderrun 也属于"启动后水位类不可用帧"，计入 UnderrunFrames（与 HardUnderrunFrames 并列）。
                UnderrunFrames++;
                _intervalUnderrunFrames++;
                RecordReferenceAvailabilityLocked(unavailable: true);
                return new(RenderReferenceReadStatus.HardUnderrun, 0, _available);
            }

            int sourceCount = frameSize;
            if (_available > TargetBufferedSamples + DriftHysteresisSamples)
                sourceCount = MaximumValidSourceSamples;
            else if (_available < TargetBufferedSamples - DriftHysteresisSamples)
                sourceCount = MinimumValidSourceSamples;

            if (_hasReliableReadTiming)
            {
                _lastReadFrameTiming = new AudioPacketTiming(
                    _nextReadDevicePosition,
                    _nextReadQpcPosition100Ns,
                    frameSize);
                _lastReadFrameTimingReliable = true;
            }

            WriteInterpolatedFrameLocked(
                destination, destinationOffset, frameSize, channelIndex, channelCount, sourceCount);

            if (sourceCount > frameSize)
            {
                DriftDroppedSamples += sourceCount - frameSize;
                _intervalDriftDroppedSamples += sourceCount - frameSize;
            }
            else if (sourceCount < frameSize)
            {
                DriftRepeatedSamples += frameSize - sourceCount;
                _intervalDriftRepeatedSamples += frameSize - sourceCount;
            }

            RecordReferenceAvailabilityLocked(unavailable: false);
            return new(RenderReferenceReadStatus.Ready, sourceCount, _available);
        }
    }

    /// <summary>
    /// 从 sourceCount 个真实连续源样本线性插值生成 frameSize 个输出样本。
    /// sourceCount 只允许 479、480 或 481。不再允许任意残片被拉伸成完整帧。
    /// </summary>
    private void WriteInterpolatedFrameLocked(
        float[] destination,
        int destinationOffset,
        int frameSize,
        int channelIndex,
        int channelCount,
        int sourceCount)
    {
        if (sourceCount is < MinimumValidSourceSamples or > MaximumValidSourceSamples)
            throw new InvalidOperationException($"Unexpected reference source count: {sourceCount}");

        Span<float> source = stackalloc float[MaximumValidSourceSamples];
        for (int i = 0; i < sourceCount; i++)
            source[i] = ReadOneSampleLocked();

        double step = frameSize <= 1 ? 0d : (double)(sourceCount - 1) / (frameSize - 1);
        for (int i = 0; i < frameSize; i++)
        {
            double position = i * step;
            int left = Math.Min((int)position, sourceCount - 1);
            int right = Math.Min(left + 1, sourceCount - 1);
            float fraction = (float)(position - left);
            float sample = source[left] + (source[right] - source[left]) * fraction;
            destination[destinationOffset + i * channelCount + channelIndex] = sample;
        }
    }

    private static void ClearDestination(
        float[] destination,
        int destinationOffset,
        int frameSize,
        int channelIndex,
        int channelCount)
    {
        for (int i = 0; i < frameSize; i++)
            destination[destinationOffset + i * channelCount + channelIndex] = 0f;
    }

    private float ReadOneSampleLocked()
    {
        float sample = _buffer[_read];
        _read = (_read + 1) % _capacity;
        _available--;
        AdvanceReadTimingLocked(1);
        return sample;
    }

    private void AdvanceReadTimingLocked(int samples)
    {
        if (!_hasReliableReadTiming || samples <= 0) return;
        _nextReadDevicePosition += (ulong)samples;
        _nextReadQpcPosition100Ns += (ulong)((long)samples * 10_000_000 / AudioFormat.SampleRate);
    }

    private void ClearQueuedDataLocked()
    {
        _read = 0;
        _write = 0;
        _available = 0;
        _hasReliableReadTiming = false;
        _lastReadFrameTimingReliable = false;
    }
}
