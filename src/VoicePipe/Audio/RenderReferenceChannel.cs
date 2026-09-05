namespace VoicePipe.Audio;

/// <summary>Bounded chronological 48 kHz render FIFO; storage remains interleaved through delivery.</summary>
internal sealed class RenderReferenceChannel
{
    private const int DefaultCapacityFrames = AudioFormat.SampleRate / 2;
    internal const int TargetBufferedSamples = 0;
    internal const int ReadyThresholdSamples = MicrophoneFrameProcessor.FrameSize;
    internal const int DriftHysteresisSamples = 0;
    private const ulong QpcGapTolerance100Ns = 10_000; // one millisecond beyond expected packet end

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
    private ulong _lastPacketEndPosition;
    private ulong _lastPacketEndQpc;
    private bool _hasLastPacket;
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

    internal void WriteInterleaved(float[] samples, int sampleCount, int inputChannels, ulong devicePosition = 0, ulong qpcPosition100Ns = 0, bool timestampReliable = false, bool hasDiscontinuity = false)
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
            bool gap = IsTrueTimestampGapLocked(devicePosition, qpcPosition100Ns, timestampReliable);
            if (hasDiscontinuity || gap) MarkDiscontinuityLocked(now, clearQueue: true);
            else Interlocked.CompareExchange(ref _firstWriteTick, now, 0);

            if (!timestampReliable)
            {
                _hasReliablePacketTiming = false;
                _hasLastPacket = false;
                _hasReliableReadTiming = false;
            }
            else
            {
                if (_hasLastPacket && qpcPosition100Ns > _lastPacketEndQpc)
                {
                    long gapMs = (long)((qpcPosition100Ns - _lastPacketEndQpc) / 10_000);
                    _maxPacketGapMs = Math.Max(_maxPacketGapMs, gapMs);
                    _intervalMaxPacketGapMs = Math.Max(_intervalMaxPacketGapMs, gapMs);
                }
                _lastPacketTiming = new(devicePosition, qpcPosition100Ns, frames);
                _hasReliablePacketTiming = true;
                _lastPacketEndPosition = devicePosition + (ulong)frames;
                _lastPacketEndQpc = qpcPosition100Ns + Duration100Ns(frames);
                _hasLastPacket = true;
            }

            // Keep the newest capacity window in one batch and establish a discontinuity for dropped history.
            int sourceStart = Math.Max(0, frames - _capacityFrames);
            if (sourceStart > 0)
            {
                RecordOverrunLocked(sourceStart + _availableFrames);
                MarkDiscontinuityLocked(now, clearQueue: true);
            }
            int incoming = frames - sourceStart;
            int discardQueued = Math.Max(0, _availableFrames + incoming - _capacityFrames);
            if (discardQueued > 0)
            {
                DropOldestLocked(discardQueued);
                RecordOverrunLocked(discardQueued);
                // Retained recent tail is internally contiguous, but it is a new reference epoch.
                MarkDiscontinuityLocked(now, clearQueue: false);
            }

            for (int frame = sourceStart; frame < frames; frame++)
            {
                for (int channel = 0; channel < ChannelCount; channel++)
                    _buffer[_writeFrame * ChannelCount + channel] = samples[frame * inputChannels + Math.Min(channel, inputChannels - 1)];
                _writeFrame = (_writeFrame + 1) % _capacityFrames;
                _availableFrames++;
            }

            if (timestampReliable)
            {
                ulong endPosition = devicePosition + (ulong)frames;
                ulong endQpc = qpcPosition100Ns + Duration100Ns(frames);
                ulong queuedDuration = Duration100Ns(_availableFrames);
                _nextReadDevicePosition = endPosition >= (ulong)_availableFrames ? endPosition - (ulong)_availableFrames : 0;
                _nextReadQpcPosition100Ns = endQpc >= queuedDuration ? endQpc - queuedDuration : 0;
                _qpcRemainder = 0;
                _hasReliableReadTiming = true;
            }
        }
    }

    private bool IsTrueTimestampGapLocked(ulong position, ulong qpc, bool reliable)
    {
        if (!reliable || !_hasLastPacket) return false;
        if (position < _lastPacketEndPosition || position > _lastPacketEndPosition + 1) return true;
        return qpc > _lastPacketEndQpc + QpcGapTolerance100Ns ||
            qpc + QpcGapTolerance100Ns < _lastPacketEndQpc;
    }

    private static ulong Duration100Ns(int frames) => (ulong)((long)frames * 10_000_000 / AudioFormat.SampleRate);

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
        _readFrame = (_readFrame + frames) % _capacityFrames;
        _availableFrames -= frames;
        AdvanceReadTimingLocked(frames);
    }

    private void RecordOverrunLocked(int frames) { OverrunSamples += frames; _intervalOverrunSamples += frames; }
    internal bool TryGetLastPacketTiming(out AudioPacketTiming timing) { lock (_sync) { timing = _lastPacketTiming; return _hasReliablePacketTiming; } }
    internal bool ConsumeLastWriteDiscontinuity() { lock (_sync) return _pendingReadDiscontinuity; }
    internal bool TryGetLastReadFrameTiming(out AudioPacketTiming timing) { lock (_sync) { timing = _lastReadFrameTiming; return _lastReadFrameTimingReliable; } }
    public bool ReadFrame(float[] destination, int destinationOffset, int frameSize, int channelIndex, int channelCount) => ReadFrameDetailed(destination, destinationOffset, frameSize, channelIndex, channelCount).IsReady;

    internal RenderReferenceReadResult ReadInterleavedFrame(float[] destination, int destinationOffset, int frameSize)
    {
        lock (_sync)
        {
            Array.Clear(destination, destinationOffset, frameSize * ChannelCount);
            if (!TryBeginReadLocked(frameSize, out var status)) return new(status, 0, _availableFrames);
            if (_hasReliableReadTiming) { _lastReadFrameTiming = new(_nextReadDevicePosition, _nextReadQpcPosition100Ns, frameSize); _lastReadFrameTimingReliable = true; }
            for (int i = 0; i < frameSize; i++) { Array.Copy(_buffer, _readFrame * ChannelCount, destination, destinationOffset + i * ChannelCount, ChannelCount); _readFrame = (_readFrame + 1) % _capacityFrames; }
            _availableFrames -= frameSize;
            AdvanceReadTimingLocked(frameSize);
            _currentConsecutiveUnavailableFrames = 0;
            return new(RenderReferenceReadStatus.Ready, frameSize, _availableFrames);
        }
    }

    internal RenderReferenceReadResult ReadFrameDetailed(float[] destination, int destinationOffset, int frameSize, int channelIndex, int channelCount)
    {
        lock (_sync)
        {
            for (int i = 0; i < frameSize; i++) destination[destinationOffset + i * channelCount + channelIndex] = 0;
            if (!TryBeginReadLocked(frameSize, out var status)) return new(status, 0, _availableFrames);
            if (_hasReliableReadTiming) { _lastReadFrameTiming = new(_nextReadDevicePosition, _nextReadQpcPosition100Ns, frameSize); _lastReadFrameTimingReliable = true; }
            for (int i = 0; i < frameSize; i++) { destination[destinationOffset + i * channelCount + channelIndex] = _buffer[_readFrame * ChannelCount + Math.Min(channelIndex, ChannelCount - 1)]; _readFrame = (_readFrame + 1) % _capacityFrames; }
            _availableFrames -= frameSize;
            AdvanceReadTimingLocked(frameSize);
            _currentConsecutiveUnavailableFrames = 0;
            return new(RenderReferenceReadStatus.Ready, frameSize, _availableFrames);
        }
    }

    private bool TryBeginReadLocked(int frameSize, out RenderReferenceReadStatus status)
    {
        _lastReadFrameTimingReliable = false;
        if (_pendingReadDiscontinuity) { _pendingReadDiscontinuity = false; status = RenderReferenceReadStatus.Discontinuity; return false; }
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

    private void AdvanceReadTimingLocked(int frames)
    {
        if (!_hasReliableReadTiming || frames <= 0) return;
        _nextReadDevicePosition += (ulong)frames;
        ulong units = (ulong)frames * 10_000_000 + _qpcRemainder;
        _nextReadQpcPosition100Ns += units / AudioFormat.SampleRate;
        _qpcRemainder = units % AudioFormat.SampleRate;
    }

    private void ClearQueuedDataLocked()
    {
        _readFrame = _writeFrame = _availableFrames = 0;
        _hasReliableReadTiming = false;
        _lastReadFrameTimingReliable = false;
    }

    internal void ResetToLatestWindow(int samplesToKeep) { lock (_sync) { int keep = Math.Clamp(samplesToKeep, 0, _availableFrames); int drop = _availableFrames - keep; DropOldestLocked(drop); _trimmedSamples += drop; _intervalTrimmedSamples += drop; } }
    internal RenderReferenceStats GetStats() { lock (_sync) return new(DeviceId, DeviceName, _availableFrames, OverrunSamples, UnderrunFrames, 0, 0, _hardUnderrunFrames, _underrunEpisodes, _maxConsecutiveUnavailableFrames, _maxPacketGapMs, _discontinuities, _trimmedSamples); }
    internal RenderReferenceIntervalStats TakeIntervalStats() { lock (_sync) { var value = new RenderReferenceIntervalStats(DeviceId, DeviceName, _availableFrames, _intervalOverrunSamples, _intervalUnderrunFrames, 0, 0, _intervalHardUnderrunFrames, _intervalUnderrunEpisodes, _intervalMaxConsecutiveUnavailableFrames, _intervalMaxPacketGapMs, _intervalDiscontinuities, _intervalTrimmedSamples); _intervalOverrunSamples = _intervalUnderrunFrames = _intervalHardUnderrunFrames = _intervalUnderrunEpisodes = _intervalMaxConsecutiveUnavailableFrames = _intervalMaxPacketGapMs = _intervalDiscontinuities = _intervalTrimmedSamples = 0; return value; } }
}
