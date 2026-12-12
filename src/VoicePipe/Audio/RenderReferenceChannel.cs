namespace VoicePipe.Audio;

/// <summary>Bounded chronological 48 kHz render FIFO; storage remains interleaved through delivery.</summary>
internal sealed class RenderReferenceChannel
{
    private const int DefaultCapacityFrames = AudioFormat.SampleRate / 2;
    internal const int TargetBufferedSamples = 0;
    internal const int ReadyThresholdSamples = MicrophoneFrameProcessor.FrameSize;
    internal const int DriftHysteresisSamples = 0;
    private const int ReliablePacketsToRecoverTiming = 3;

    private readonly object _sync = new();
    private readonly int _capacityFrames;
    private readonly float[] _buffer;
    private int _readFrame;
    private int _writeFrame;
    private int _availableFrames;
    private bool _pendingReadDiscontinuity;
    private bool _hasStarted;
    private long _lastWriteTick;
    private long _firstWriteTick;
    private AudioPacketTiming _lastPacketTiming;
    private AudioPacketTiming _lastReadFrameTiming;
    private bool _hasReliablePacketTiming;
    private bool _lastReadFrameTimingReliable;
    private bool _hasReliableReadTiming;
    private ulong _nextReadDevicePosition;
    private ulong _nextReadQpcPosition100Ns;
    private ulong _qpcRemainder;
    private int _unreliableFramesRemaining;
    private bool _hasPendingReliableAnchor;
    private int _pendingAnchorOffsetFrames;
    private ulong _pendingAnchorDevicePosition;
    private ulong _pendingAnchorQpc100Ns;
    private ulong _pendingAnchorQpcRemainder;
    private RenderPacketContinuity _packetContinuity;
    private RenderReferenceEvents _pendingEvents;
    private bool _recoveringTiming;
    private int _consecutiveReliablePackets;
    private long _hardUnderrunFrames;
    private long _underrunEpisodes;
    private long _currentConsecutiveUnavailableFrames;
    private long _maxConsecutiveUnavailableFrames;
    private long _maxPacketGapMs;
    private long _discontinuities;
    private long _trimmedSamples;
    private long _intervalOverrunSamples;
    private long _intervalUnderrunFrames;
    private long _intervalHardUnderrunFrames;
    private long _intervalUnderrunEpisodes;
    private long _intervalMaxConsecutiveUnavailableFrames;
    private long _intervalMaxPacketGapMs;
    private long _intervalDiscontinuities;
    private long _intervalTrimmedSamples;

    public string DeviceId { get; }
    public string DeviceName { get; }
    public int ChannelCount { get; }
    internal int BufferedSamples { get { lock (_sync) return _availableFrames; } }
    internal long LastWriteTick => Interlocked.Read(ref _lastWriteTick);
    internal long FirstWriteTick => Interlocked.Read(ref _firstWriteTick);
    internal long OverrunSamples { get; private set; }
    internal long UnderrunFrames { get; private set; }
    internal long DriftDroppedSamples => 0;
    internal long DriftRepeatedSamples => 0;

    public RenderReferenceChannel(string deviceId, string deviceName, int capacitySamples = 0, int channelCount = 1)
    {
        if (channelCount is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channelCount));
        DeviceId = deviceId;
        DeviceName = deviceName;
        ChannelCount = channelCount;
        _capacityFrames = capacitySamples > 0 ? capacitySamples : DefaultCapacityFrames;
        _buffer = new float[_capacityFrames * channelCount];
    }

    public void Write(float[] samples, int count) => Write(samples, count, 0, 0, false);

    internal void Write(float[] samples, int count, ulong devicePosition, ulong qpcPosition100Ns, bool timestampReliable, bool hasDiscontinuity = false) =>
        WriteInterleaved(samples, count, 1, devicePosition, qpcPosition100Ns, timestampReliable, hasDiscontinuity);

    internal void WriteInterleaved(float[] samples, int sampleCount, int inputChannels, ulong devicePosition = 0, ulong qpcPosition100Ns = 0, bool timestampReliable = false, bool hasDiscontinuity = false, RenderReferenceEvents? sourceEvents = null)
    {
        if (inputChannels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(inputChannels));
        if (sampleCount < 0 || sampleCount > samples.Length || sampleCount % inputChannels != 0)
            throw new ArgumentOutOfRangeException(nameof(sampleCount));
        int frames = sampleCount / inputChannels;
        if (frames == 0) return;
        lock (_sync)
        {
            long now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastWriteTick, now);
            // Resampled packets supply native-rate events: the synthetic output counter
            // must neither hide source gaps nor turn a counter reset into a second gap.
            var events = sourceEvents ?? _packetContinuity.Observe(frames, AudioFormat.SampleRate,
                devicePosition, qpcPosition100Ns, timestampReliable, hasDiscontinuity);
            timestampReliable &= qpcPosition100Ns != 0;
            bool realGap = events.NativeDiscontinuities > 0 || events.PositionGaps > 0;
            long droppedFrames = 0;
            if (realGap)
            {
                droppedFrames = _availableFrames;
                MarkDiscontinuityLocked(now, clearQueue: true);
            }
            else Interlocked.CompareExchange(ref _firstWriteTick, now, 0);

            long gapMs = Math.Max(0, events.QpcDelta100Ns / 10_000);
            _maxPacketGapMs = Math.Max(_maxPacketGapMs, gapMs);
            _intervalMaxPacketGapMs = Math.Max(_intervalMaxPacketGapMs, gapMs);
            if (!timestampReliable || events.TimestampAnomalies > 0 || events.UnreliableTimestamps > 0)
            {
                _recoveringTiming = true;
                _consecutiveReliablePackets = 0;
                _hasReliableReadTiming = false;
                _lastReadFrameTimingReliable = false;
                _hasPendingReliableAnchor = false;
                _pendingAnchorOffsetFrames = 0;
            }
            else if (_recoveringTiming)
            {
                // An unstable sequence cannot bootstrap recovery by repeatedly starting
                // new audio epochs. The next three consecutive good packets can.
                _consecutiveReliablePackets = realGap ? 0 : _consecutiveReliablePackets + 1;
                if (_consecutiveReliablePackets >= ReliablePacketsToRecoverTiming)
                    _recoveringTiming = false;
            }
            _lastPacketTiming = new(devicePosition, qpcPosition100Ns, frames);
            _hasReliablePacketTiming = timestampReliable && !_recoveringTiming;

            // Keep the newest capacity window, counting both discarded queued history
            // and the prefix of an oversized packet exactly once.
            int sourceStart = Math.Max(0, frames - _capacityFrames);
            int incoming = frames - sourceStart;
            int discardQueued = Math.Max(0, _availableFrames - (_capacityFrames - incoming));
            long overflowFrames = (long)sourceStart + discardQueued;
            if (overflowFrames > 0)
            {
                DropOldestLocked(discardQueued);
                RecordOverrunLocked(overflowFrames);
                droppedFrames += overflowFrames;
                if (!realGap) MarkDiscontinuityLocked(now, clearQueue: false);
                events = events with
                {
                    Overflows = RenderPacketContinuity.AddCount(events.Overflows, 1),
                    LastIssue = events.LastIssue | RenderReferenceIssue.BufferOverflow
                };
            }
            events = events with { DroppedFrames = RenderPacketContinuity.AddCount(events.DroppedFrames, droppedFrames) };
            _pendingEvents = RenderPacketContinuity.Accumulate(_pendingEvents, events);

            // Only an empty queue acquires an immediate timing anchor; never retimestamp older
            // queued samples. When reliable packet timing has recovered and all prior unreliable
            // frames have drained from a non-empty queue, record a pending anchor at the write
            // boundary so read timing recovers once those older reliable frames finish draining.
            if (!_hasReliablePacketTiming)
            {
                _hasReliableReadTiming = false;
                _hasPendingReliableAnchor = false;
                _pendingAnchorOffsetFrames = 0;
                _unreliableFramesRemaining = _availableFrames + incoming;
            }
            else if (_availableFrames == 0)
            {
                _hasReliableReadTiming = true;
                _hasPendingReliableAnchor = false;
                _pendingAnchorOffsetFrames = 0;
                _unreliableFramesRemaining = 0;
                _nextReadDevicePosition = RenderPacketContinuity.AddSaturating(devicePosition, (ulong)sourceStart);
                ulong skippedUnits = (ulong)sourceStart * 10_000_000;
                _nextReadQpcPosition100Ns = RenderPacketContinuity.AddSaturating(qpcPosition100Ns, skippedUnits / AudioFormat.SampleRate);
                _qpcRemainder = skippedUnits % AudioFormat.SampleRate;
            }
            else if (!_hasReliableReadTiming && !_hasPendingReliableAnchor && _unreliableFramesRemaining == 0)
            {
                _hasPendingReliableAnchor = true;
                _pendingAnchorOffsetFrames = _availableFrames;
                _pendingAnchorDevicePosition = RenderPacketContinuity.AddSaturating(devicePosition, (ulong)sourceStart);
                ulong skippedUnits = (ulong)sourceStart * 10_000_000;
                _pendingAnchorQpc100Ns = RenderPacketContinuity.AddSaturating(qpcPosition100Ns, skippedUnits / AudioFormat.SampleRate);
                _pendingAnchorQpcRemainder = skippedUnits % AudioFormat.SampleRate;
            }

            for (int frame = sourceStart; frame < frames; frame++)
            {
                for (int channel = 0; channel < ChannelCount; channel++)
                {
                    float sample = samples[frame * inputChannels + Math.Min(channel, inputChannels - 1)];
                    _buffer[_writeFrame * ChannelCount + channel] = float.IsFinite(sample) ? sample : 0f;
                }
                _writeFrame = (_writeFrame + 1) % _capacityFrames;
                _availableFrames++;
            }
        }
    }

    private void MarkDiscontinuityLocked(long now, bool clearQueue)
    {
        _discontinuities++;
        _intervalDiscontinuities++;
        if (clearQueue) ClearQueuedDataLocked();
        _pendingReadDiscontinuity = true;
        _hasStarted = true;
        Interlocked.Exchange(ref _firstWriteTick, now);
    }

    private void DropOldestLocked(int frames)
    {
        if (frames <= 0) return;
        _readFrame = (_readFrame + frames) % _capacityFrames;
        _availableFrames -= frames;
        ConsumeReadTimingLocked(frames);
    }

    private void RecordOverrunLocked(long frames) { OverrunSamples += frames; _intervalOverrunSamples += frames; }
    private RenderReferenceEvents TakeEventsLocked() { var events = _pendingEvents; _pendingEvents = default; return events; }
    internal bool TryGetLastPacketTiming(out AudioPacketTiming timing) { lock (_sync) { timing = _lastPacketTiming; return _hasReliablePacketTiming; } }
    internal bool ConsumeLastWriteDiscontinuity() { lock (_sync) return _pendingReadDiscontinuity; }
    internal bool TryGetLastReadFrameTiming(out AudioPacketTiming timing) { lock (_sync) { timing = _lastReadFrameTiming; return _lastReadFrameTimingReliable; } }
    public bool ReadFrame(float[] destination, int destinationOffset, int frameSize, int channelIndex, int channelCount) => ReadFrameDetailed(destination, destinationOffset, frameSize, channelIndex, channelCount).IsReady;

    internal RenderReferenceReadResult ReadInterleavedFrame(float[] destination, int destinationOffset, int frameSize)
    {
        lock (_sync)
        {
            Array.Clear(destination, destinationOffset, frameSize * ChannelCount);
            var events = TakeEventsLocked();
            if (!TryBeginReadLocked(frameSize, out var status)) return new(status, 0, _availableFrames, events);
            if (_hasReliableReadTiming) { _lastReadFrameTiming = new(_nextReadDevicePosition, _nextReadQpcPosition100Ns, frameSize); _lastReadFrameTimingReliable = true; }
            for (int i = 0; i < frameSize; i++) { Array.Copy(_buffer, _readFrame * ChannelCount, destination, destinationOffset + i * ChannelCount, ChannelCount); _readFrame = (_readFrame + 1) % _capacityFrames; }
            _availableFrames -= frameSize;
            ConsumeReadTimingLocked(frameSize);
            _currentConsecutiveUnavailableFrames = 0;
            return new(status, frameSize, _availableFrames, events);
        }
    }

    internal RenderReferenceReadResult ReadFrameDetailed(float[] destination, int destinationOffset, int frameSize, int channelIndex, int channelCount)
    {
        lock (_sync)
        {
            for (int i = 0; i < frameSize; i++) destination[destinationOffset + i * channelCount + channelIndex] = 0;
            var events = TakeEventsLocked();
            if (!TryBeginReadLocked(frameSize, out var status)) return new(status, 0, _availableFrames, events);
            if (_hasReliableReadTiming) { _lastReadFrameTiming = new(_nextReadDevicePosition, _nextReadQpcPosition100Ns, frameSize); _lastReadFrameTimingReliable = true; }
            for (int i = 0; i < frameSize; i++) { destination[destinationOffset + i * channelCount + channelIndex] = _buffer[_readFrame * ChannelCount + Math.Min(channelIndex, ChannelCount - 1)]; _readFrame = (_readFrame + 1) % _capacityFrames; }
            _availableFrames -= frameSize;
            ConsumeReadTimingLocked(frameSize);
            _currentConsecutiveUnavailableFrames = 0;
            return new(status, frameSize, _availableFrames, events);
        }
    }

    private bool TryBeginReadLocked(int frameSize, out RenderReferenceReadStatus status)
    {
        _lastReadFrameTimingReliable = false;
        if (_pendingReadDiscontinuity)
        {
            _pendingReadDiscontinuity = false;
            status = RenderReferenceReadStatus.Discontinuity;
            return _availableFrames >= frameSize;
        }
        if (_availableFrames >= frameSize) { _hasStarted = true; status = RenderReferenceReadStatus.Ready; return true; }
        status = _hasStarted ? RenderReferenceReadStatus.Rebuffering : RenderReferenceReadStatus.StartupBuffering;
        _hasStarted = true;
        if (status != RenderReferenceReadStatus.StartupBuffering)
        {
            UnderrunFrames++; _intervalUnderrunFrames++; _hardUnderrunFrames++; _intervalHardUnderrunFrames++;
            if (_currentConsecutiveUnavailableFrames++ == 0) { _underrunEpisodes++; _intervalUnderrunEpisodes++; }
            _maxConsecutiveUnavailableFrames = Math.Max(_maxConsecutiveUnavailableFrames, _currentConsecutiveUnavailableFrames);
            _intervalMaxConsecutiveUnavailableFrames = Math.Max(_intervalMaxConsecutiveUnavailableFrames, _currentConsecutiveUnavailableFrames);
        }
        return false;
    }

    private void ConsumeReadTimingLocked(int frames)
    {
        if (frames <= 0) return;
        AdvanceReadTimingLocked(frames);
        if (_unreliableFramesRemaining > 0)
            _unreliableFramesRemaining = Math.Max(0, _unreliableFramesRemaining - frames);
        if (_hasPendingReliableAnchor)
        {
            _pendingAnchorOffsetFrames -= frames;
            if (_pendingAnchorOffsetFrames <= 0)
            {
                int overshoot = -_pendingAnchorOffsetFrames;
                _hasPendingReliableAnchor = false;
                _pendingAnchorOffsetFrames = 0;
                _hasReliableReadTiming = true;
                _nextReadDevicePosition = _pendingAnchorDevicePosition;
                _nextReadQpcPosition100Ns = _pendingAnchorQpc100Ns;
                _qpcRemainder = _pendingAnchorQpcRemainder;
                if (overshoot > 0) AdvanceReadTimingLocked(overshoot);
            }
        }
    }

    private void AdvanceReadTimingLocked(int frames)
    {
        if (!_hasReliableReadTiming || frames <= 0) return;
        _nextReadDevicePosition = RenderPacketContinuity.AddSaturating(_nextReadDevicePosition, (ulong)frames);
        ulong units = (ulong)frames * 10_000_000 + _qpcRemainder;
        _nextReadQpcPosition100Ns = RenderPacketContinuity.AddSaturating(_nextReadQpcPosition100Ns, units / AudioFormat.SampleRate);
        _qpcRemainder = units % AudioFormat.SampleRate;
    }

    private void ClearQueuedDataLocked()
    {
        _readFrame = _writeFrame = _availableFrames = 0;
        _hasReliableReadTiming = false;
        _lastReadFrameTimingReliable = false;
        _unreliableFramesRemaining = 0;
        _hasPendingReliableAnchor = false;
        _pendingAnchorOffsetFrames = 0;
    }

    internal void ResetToLatestWindow(int samplesToKeep) { lock (_sync) { int keep = Math.Clamp(samplesToKeep, 0, _availableFrames); int drop = _availableFrames - keep; DropOldestLocked(drop); _trimmedSamples += drop; _intervalTrimmedSamples += drop; } }
    internal RenderReferenceStats GetStats() { lock (_sync) return new(DeviceId, DeviceName, _availableFrames, OverrunSamples, UnderrunFrames, 0, 0, _hardUnderrunFrames, _underrunEpisodes, _maxConsecutiveUnavailableFrames, _maxPacketGapMs, _discontinuities, _trimmedSamples); }
    internal RenderReferenceIntervalStats TakeIntervalStats() { lock (_sync) { var value = new RenderReferenceIntervalStats(DeviceId, DeviceName, _availableFrames, _intervalOverrunSamples, _intervalUnderrunFrames, 0, 0, _intervalHardUnderrunFrames, _intervalUnderrunEpisodes, _intervalMaxConsecutiveUnavailableFrames, _intervalMaxPacketGapMs, _intervalDiscontinuities, _intervalTrimmedSamples); _intervalOverrunSamples = _intervalUnderrunFrames = _intervalHardUnderrunFrames = _intervalUnderrunEpisodes = _intervalMaxConsecutiveUnavailableFrames = _intervalMaxPacketGapMs = _intervalDiscontinuities = _intervalTrimmedSamples = 0; return value; } }
}
