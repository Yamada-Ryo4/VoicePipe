namespace VoicePipe.Audio;

/// <summary>Mic_Path 的 48 kHz 分帧器；AEC → DeepFilterNet3，生产路径仅输出完整帧。</summary>
internal sealed class MicrophoneFrameProcessor : IDisposable
{
    public const int FrameSize = 480;
    private const int MaxRenderFramesPerDrain = 32;
    private const int MaxRenderLeadFrames = 16;
    internal const int RenderJitterGraceFrames = 2; // tolerate 20 ms async callback jitter without injecting fake silence
    internal const int MissingReferenceTailFrames = 30; // 300 ms, including a short acoustic tail
    private const int MaxDryDelaySamples = FrameSize * 8;
    private readonly AecOutputTransition _aecTransition = new();
    private readonly AecReferenceRecoveryGate _referenceRecovery = new();
    private long _captureFrameSerial;
    private bool _referenceChangedThisPacket;
    private int _receivedReferenceCredits;
    private readonly float[] _transitionedAec = new float[FrameSize];
    private readonly float[] _silentRender = new float[FrameSize * 2];
    private bool _healthyAecOutput;
    private bool _reprimeAfterReferenceGap;
    private int _renderFramesDrained;
    private bool _renderPacketSilent;
    private string _referenceState = "Missing";
    private bool _aecOutputSelected;
    private readonly object _stateLock = new();
    private readonly IAudioFrameDenoiser _denoiser;
    private IAudioFrameEchoCanceller _echoCanceller;
    private readonly Func<IAudioFrameEchoCanceller>? _recoveryFactory;
    private readonly float[] _inputAccum = new float[FrameSize];
    private readonly float[] _postAec = new float[FrameSize];
    private readonly float[] _denoised = new float[FrameSize];
    private readonly float[] _dryDelayRing = new float[MaxDryDelaySamples];
    private int _dryDelayWritePos;
    private int _dryDelayFilled;
    private readonly AecClockSynchronizer _clockSynchronizer = new();
    private readonly AecDelayStabilizer _delayStabilizer = new();
    private readonly AecDiagnostics _diagnostics;
    private readonly AecDelayMode _delayMode;
    private readonly float[] _reference = new float[FrameSize * 2];
    private readonly float[] _readReference = new float[FrameSize * 2];
    private readonly float[] _legacyReference = new float[FrameSize * 2];
    private float[] _pending = new float[FrameSize * 4];
    private float[] _packetOutput = new float[FrameSize * 8];
    private int _inputCount;
    private int _pendingCount;
    private ulong _inputDevicePosition;
    private ulong _inputQpcPosition100Ns;
    private bool _inputTimestampReliable;
    private int _referenceGeneration = int.MinValue;
    private int _referenceChannels;
    private bool _hasRenderHistory;
    private int _captureFramesWithoutRender;
    private int _renderFrameCredits;
    private AudioPacketTiming _latestRenderTiming;
    private bool _latestRenderTimingReliable;
    private bool _wasProcessing;
    private bool _wasDenoising;
    private int _processedAecFrames;
    private long _lastAecTick;
    private string _status = "NoReference";
    private bool _disposed;
    private Task<IAudioFrameEchoCanceller>? _recoveryTask;
    private int _recoveryAttempts;
    private long _nextRecoveryTick;
    private bool _loggedFirstAecFrame;
    private bool _loggedFirstStableDelay;
    private int _coldStartAecFrameLogCount;
    private int _coldStartStableDelayLogCount;
    private double _micSumSq;
    private double _refSumSq;
    private double _outSumSq;
    private int _dtDiagFrameCount;

    public bool DenoiseEnabled { get; set; }
    public float DenoiseWetMix { get; set; } = 1.0f;
    public bool DenoiseInitializing => _denoiser.IsInitializing;
    public bool DenoiseAvailable => _denoiser.Available;
    public string ActiveDenoiserName => _denoiser is DeepFilterNetFrameProcessor ? "DeepFilterNet3" : _denoiser.GetType().Name;
    public bool EchoCancellationEnabled { get; set; }
    public bool EchoCancellationAvailable => _echoCanceller.Available;
    public IAecReferenceProvider? ReferenceProvider { get; set; }
    public string EchoCancellationStatus
    {
        get
        {
            if (!EchoCancellationEnabled) return "Disabled";
            if (_disposed) return "Failed";
            string status = Volatile.Read(ref _status);
            return status is "Active" or "WarmingUp" && Environment.TickCount64 - Interlocked.Read(ref _lastAecTick) > 1000
                ? "NoReference" : status;
        }
    }
    public string EchoCancellationBackend => _echoCanceller is WebRtcAecProcessor ? "WebRTC AEC3" :
        _echoCanceller is SpeexAecProcessor ? "SpeexDSP" : _echoCanceller.GetType().Name;
    internal AecDelayMode DelayMode => _delayMode;
    internal AecDelaySnapshot DelaySnapshot => _delayStabilizer.Snapshot;
    internal bool LoggedFirstAecFrame => _loggedFirstAecFrame;
    internal bool LoggedFirstStableDelay => _loggedFirstStableDelay;
    internal int ColdStartAecFrameLogCount => _coldStartAecFrameLogCount;
    internal int ColdStartStableDelayLogCount => _coldStartStableDelayLogCount;
    internal int DoubleTalkDiagFrameCount => _dtDiagFrameCount;
    internal double MicSumSq => _micSumSq;
    internal double RefSumSq => _refSumSq;
    internal double OutSumSq => _outSumSq;

    public MicrophoneFrameProcessor()
        : this(new DeepFilterNetFrameProcessor(), CreateEchoCanceller(), AecDelayMode.NativeAuto, CreateEchoCanceller) { }

    internal MicrophoneFrameProcessor(IAudioFrameDenoiser denoiser)
        : this(denoiser, CreateEchoCanceller(), AecDelayMode.NativeAuto, CreateEchoCanceller) { }

    internal MicrophoneFrameProcessor(IAudioFrameDenoiser denoiser, IAudioFrameEchoCanceller echoCanceller,
        AecDelayMode delayMode = AecDelayMode.NativeAuto, Func<IAudioFrameEchoCanceller>? recoveryFactory = null,
        AecDiagnostics? diagnostics = null)
    {
        _diagnostics = diagnostics ?? new AecDiagnostics();
        _denoiser = denoiser;
        _echoCanceller = echoCanceller;
        _delayMode = delayMode;
        _recoveryFactory = recoveryFactory;
    }

    private static IAudioFrameEchoCanceller CreateEchoCanceller()
    {
        var webrtc = new WebRtcAecProcessor();
        if (webrtc.Available) return webrtc;
        webrtc.Dispose();
        return new SpeexAecProcessor();
    }

    public void ProcessStereo48k(float[] buffer, int len)
        => ProcessStereo48k(buffer, len, 0, 0, false);

    internal void ProcessStereo48k(float[] buffer, int len, ulong devicePosition, ulong qpcPosition100Ns,
        bool timestampReliable, bool hasDiscontinuity = false)
    {
        lock (_stateLock)
        {
            if (!PreparePacket(buffer, len, hasDiscontinuity)) return;
            ConsumePacket(buffer, len, devicePosition, qpcPosition100Ns, timestampReliable);
            int frames = len / 2;
            int available = Math.Min(frames, _pendingCount);
            for (int i = 0; i < available; i++)
                buffer[i * 2] = buffer[i * 2 + 1] = _pending[i];
            Array.Clear(buffer, available * 2, (frames - available) * 2);
            int remain = _pendingCount - available;
            if (remain > 0) Array.Copy(_pending, available, _pending, 0, remain);
            _pendingCount = remain;
        }
    }

    internal (float[] Samples, int Count) ProcessPacket(float[] buffer, int len,
        ulong devicePosition = 0, ulong qpcPosition100Ns = 0, bool timestampReliable = false, bool hasDiscontinuity = false)
    {
        lock (_stateLock)
        {
            if (!PreparePacket(buffer, len, hasDiscontinuity)) return (buffer, len);
            ConsumePacket(buffer, len, devicePosition, qpcPosition100Ns, timestampReliable);
            int count = _pendingCount * 2;
            if (_packetOutput.Length < count) Array.Resize(ref _packetOutput, count);
            for (int i = 0; i < _pendingCount; i++)
                _packetOutput[i * 2] = _packetOutput[i * 2 + 1] = _pending[i];
            _pendingCount = 0;
            return (_packetOutput, count);
        }
    }

    private bool PreparePacket(float[] buffer, int len, bool hasDiscontinuity)
    {
        if (len < 0 || len > buffer.Length) throw new ArgumentOutOfRangeException(nameof(len));
        if (_disposed || len == 0) return false;
        if (hasDiscontinuity) HandleMicDiscontinuityLocked();
        ObserveRecovery();
        bool active = DenoiseEnabled && _denoiser.Available ||
            ReferenceProvider?.ChannelCount > 0 && (_echoCanceller.Available || EchoCancellationEnabled);
        if (active != _wasProcessing)
        {
            ClearFrameState();
            if (_wasProcessing) ResetReferenceState(resetNative: true);
            _wasProcessing = active;
        }
        bool denoising = DenoiseEnabled && _denoiser.Available;
        if (denoising != _wasDenoising)
        {
            _denoiser.Reset();
            ClearDryDelayLocked();
            _wasDenoising = denoising;
        }
        if (!active)
        {
            _referenceRecovery.OnMissingReference();
            Volatile.Write(ref _status, _echoCanceller.Available ? "NoReference" : "Failed");
        }
        return active;
    }

    private void ConsumePacket(float[] buffer, int len, ulong devicePosition, ulong qpcPosition100Ns, bool timestampReliable)
    {
        // Capture packets can contain several 10 ms frames. Drain current render once, not once per queued capture frame.
        if (_echoCanceller is IStreamingAudioEchoCanceller) DrainRenderFrames();
        int frames = len / 2;
        int index = 0;
        while (index < frames)
        {
            if (_inputCount == 0)
            {
                _inputDevicePosition = devicePosition + (ulong)index;
                _inputQpcPosition100Ns = timestampReliable
                    ? qpcPosition100Ns + (ulong)((long)index * 10_000_000 / AudioFormat.SampleRate) : 0;
                _inputTimestampReliable = timestampReliable;
            }
            else if (!timestampReliable) _inputTimestampReliable = false;
            int take = Math.Min(FrameSize - _inputCount, frames - index);
            for (int i = 0; i < take; i++)
                _inputAccum[_inputCount + i] = (buffer[(index + i) * 2] + buffer[(index + i) * 2 + 1]) * 0.5f;
            _inputCount += take;
            index += take;
            if (_inputCount != FrameSize) continue;
            // In multi-frame capture packets (e.g. 20 ms buffers), check for newly arrived
            // render frames before subsequent frames so recovery/streaming does not falsely starve.
            if (index > take && _echoCanceller is IStreamingAudioEchoCanceller && _receivedReferenceCredits == 0)
                DrainRenderFrames();
            UpdateMicrophoneTiming(_inputDevicePosition, _inputQpcPosition100Ns, _inputTimestampReliable);
            ProcessCompleteFrame();
            _inputCount = 0;
        }
    }

    internal void UpdateMicrophoneTiming(ulong devicePosition, ulong qpcPosition100Ns, bool timestampReliable)
    {
        _clockSynchronizer.UpdateMicrophoneTiming(new AudioPacketTiming(devicePosition, qpcPosition100Ns, 0), timestampReliable);
        if (!timestampReliable) _delayStabilizer.InvalidateTiming();
    }

    private void ProcessCompleteFrame()
    {
        if (_echoCanceller is IStreamingAudioEchoCanceller)
        {
            if (_receivedReferenceCredits > 0) _receivedReferenceCredits--;
            else if (_referenceRecovery.IsRecovering) _referenceRecovery.OnMissingReference();
        }
        _captureFrameSerial++;
        _healthyAecOutput = false;
        _aecOutputSelected = TryApplyAec();
        if (_echoCanceller is IStreamingAudioEchoCanceller)
        {
            _aecTransition.Process(_inputAccum, _postAec, _transitionedAec,
                _aecOutputSelected, _healthyAecOutput);
            Array.Copy(_transitionedAec, _postAec, FrameSize);
        }
        else if (!_aecOutputSelected) Array.Copy(_inputAccum, _postAec, FrameSize);
        EnsurePendingCapacity(_pendingCount + FrameSize);
        if (DenoiseEnabled && _denoiser.Available)
        {
            _denoiser.ProcessFrame(_postAec, _denoised);
            float wet = _denoiser.Available ? Math.Clamp(DenoiseWetMix, 0, 1) : 0;
            int delay = Math.Clamp(_denoiser.DelaySamples, 0, MaxDryDelaySamples - 1);
            if (delay == 0)
            {
                for (int i = 0; i < FrameSize; i++)
                    _pending[_pendingCount + i] = _denoised[i] * wet + _postAec[i] * (1 - wet);
            }
            else
            {
                for (int i = 0; i < FrameSize; i++)
                {
                    float dry = _dryDelayFilled >= delay
                        ? _dryDelayRing[(_dryDelayWritePos - delay + MaxDryDelaySamples) % MaxDryDelaySamples]
                        : 0f;
                    _pending[_pendingCount + i] = _denoised[i] * wet + dry * (1 - wet);
                    _dryDelayRing[_dryDelayWritePos] = _postAec[i];
                    _dryDelayWritePos = (_dryDelayWritePos + 1) % MaxDryDelaySamples;
                    if (_dryDelayFilled < MaxDryDelaySamples) _dryDelayFilled++;
                }
            }
        }
        else Array.Copy(_postAec, 0, _pending, _pendingCount, FrameSize);
        _diagnostics.PushPipeline(_inputAccum, _postAec, _pending, _pendingCount,
            _referenceGeneration, _referenceState, _captureFramesWithoutRender, _aecOutputSelected,
            _aecTransition.Wet, DenoiseEnabled && _denoiser.Available);
        _pendingCount += FrameSize;
    }

    private void DrainRenderFrames()
    {
        _renderFramesDrained = 0;
        _referenceChangedThisPacket = false;
        var provider = ReferenceProvider;
        if (provider == null || provider.ChannelCount <= 0 || !_echoCanceller.Available)
        {
            _referenceRecovery.OnMissingReference();
            return;
        }
        int limit = Math.Clamp(provider.MaxFramesPerRead, 1, MaxRenderFramesPerDrain);
        if (!_referenceRecovery.IsRecovering)
            limit = Math.Min(limit, Math.Max(0, MaxRenderLeadFrames - _renderFrameCredits));
        for (int i = 0; i < limit; i++)
        {
            if (!ReadReferenceFrame(provider)) break;
            _receivedReferenceCredits = Math.Min(MaxRenderFramesPerDrain, _receivedReferenceCredits + 1);
            if (_referenceRecovery.IsRecovering)
            {
                if (_referenceChangedThisPacket || !_referenceRecovery.OnReferenceFrame(_captureFrameSerial)) continue;
                ResetReferenceState(resetNative: true, reason: "ReferenceRecovered");
                if (_echoCanceller.ReferenceChannels != _referenceChannels) _echoCanceller.Configure(_referenceChannels);
            }
            if (_reprimeAfterReferenceGap)
            {
                // Unknown render loss is not a known silent timeline. Re-anchor only when real reference resumes.
                ResetNativeEchoCanceller("MissingReferenceResumed");
                _reprimeAfterReferenceGap = false;
                _renderFrameCredits = 0;
                _processedAecFrames = 0;
            }
            double renderEnergy = 0;
            for (int sample = 0; sample < FrameSize * _referenceChannels; sample++)
                renderEnergy += _reference[sample] * _reference[sample];
            _renderPacketSilent = renderEnergy / (FrameSize * _referenceChannels) < 1e-12;
            ((IStreamingAudioEchoCanceller)_echoCanceller).ProcessRenderFrame(_reference, _referenceChannels);
            if (!_echoCanceller.Available) { RequestRecovery(); break; }
            _hasRenderHistory = true;
            _renderFramesDrained++;
            _renderFrameCredits = Math.Min(MaxRenderFramesPerDrain, _renderFrameCredits + 1);
            _captureFramesWithoutRender = 0;
        }
    }

    private bool ReadReferenceFrame(IAecReferenceProvider provider)
    {
        int before = provider.Generation;
        int channels = provider.ChannelCount;
        if (channels is < 1 or > 2) return false;
        bool ready = provider.TryReadFrame(_readReference, FrameSize);
        _diagnostics.RecordReferenceRead(provider.LastReadDiagnostics);
        if (!ready)
        {
            int afterEmptyRead = provider.Generation;
            if (_referenceGeneration != int.MinValue && afterEmptyRead != _referenceGeneration)
                ResetEchoCancellerForGeneration(afterEmptyRead);
            return false;
        }
        channels = provider.ChannelCount;
        if (channels is < 1 or > 2) return false;
        int generation = provider.Generation;
        if (_referenceGeneration == int.MinValue)
        {
            _referenceGeneration = before;
            if (generation != before) ResetEchoCancellerForGeneration(generation, initial: true);
        }
        else if (_referenceGeneration != generation) ResetEchoCancellerForGeneration(generation);
        _referenceChannels = channels;
        Array.Copy(_readReference, _reference, FrameSize * channels);
        _latestRenderTimingReliable = provider.TryGetLastPacketTiming(out _latestRenderTiming);
        if (!_referenceRecovery.IsRecovering && _echoCanceller.ReferenceChannels != channels) _echoCanceller.Configure(channels);
        return _echoCanceller.Available && (_referenceRecovery.IsRecovering || _echoCanceller.ReferenceChannels == channels);
    }

    private bool TryApplyAec()
    {
        var provider = ReferenceProvider;
        if (!_echoCanceller.Available)
        {
            RequestRecovery();
            return false;
        }
        if (provider == null || provider.ChannelCount <= 0)
        {
            _hasRenderHistory = false;
            _referenceState = "Unavailable";
            Volatile.Write(ref _status, "NoReference");
            return false;
        }
        if (_referenceRecovery.IsRecovering && _echoCanceller is IStreamingAudioEchoCanceller)
        {
            SetReferenceRecovering();
            return false;
        }
        if (_echoCanceller is IStreamingAudioEchoCanceller streaming)
        {
            bool currentGeneration = _referenceGeneration == provider.Generation;
            bool hasRenderFrame = _renderFrameCredits > 0;
            if (hasRenderFrame) _renderFrameCredits--;
            else _captureFramesWithoutRender = Math.Min(_captureFramesWithoutRender + 1, 10000);
            if (!_hasRenderHistory || !currentGeneration)
            {
                _referenceState = "Unavailable";
                Volatile.Write(ref _status, "NoReference");
                return false;
            }
            bool retainTail = _captureFramesWithoutRender <= MissingReferenceTailFrames;
            if (!hasRenderFrame)
            {
                // Tolerate brief 1-2 frame async callback jitter without injecting fake zero
                // frames into AEC3's render FIFO (which would permanently shift its timeline
                // once the late real render packet arrives). Pad silence only beyond jitter grace.
                if (_captureFramesWithoutRender > RenderJitterGraceFrames)
                    streaming.ProcessRenderFrame(_silentRender, _referenceChannels);
                _referenceState = retainTail ? "MissingTail" : "MissingBypass";
                if (!retainTail) _reprimeAfterReferenceGap = true;
            }
            else _referenceState = _renderPacketSilent ? "Silent" : "Active";
            ObserveDelay(provider);
            streaming.ProcessCaptureFrame(_inputAccum, _postAec);
            _healthyAecOutput = _echoCanceller.Available;
            if (!retainTail)
            {
                Volatile.Write(ref _status, "NoReference");
                return false;
            }
        }
        else
        {
            _referenceChangedThisPacket = false;
            if (!ReadReferenceFrame(provider))
            {
                _referenceRecovery.OnMissingReference();
                if (_referenceRecovery.IsRecovering) SetReferenceRecovering();
                else
                {
                    _referenceState = "Unavailable";
                    _captureFramesWithoutRender = Math.Min(_captureFramesWithoutRender + 1, 10000);
                    Volatile.Write(ref _status, "NoReference");
                }
                return false;
            }
            if (_referenceRecovery.IsRecovering)
            {
                if (_referenceChangedThisPacket || !_referenceRecovery.OnReferenceFrame(_captureFrameSerial))
                {
                    SetReferenceRecovering();
                    return false;
                }
                ResetReferenceState(resetNative: true, reason: "ReferenceRecovered");
                if (_echoCanceller.ReferenceChannels != _referenceChannels) _echoCanceller.Configure(_referenceChannels);
            }
            double energy = 0;
            for (int i = 0; i < FrameSize * _referenceChannels; i++) energy += _reference[i] * _reference[i];
            _referenceState = energy / (FrameSize * _referenceChannels) < 1e-12 ? "Silent" : "Active";
            _captureFramesWithoutRender = 0;
            Array.Copy(_reference, _legacyReference, FrameSize * _referenceChannels);
            ObserveDelay(provider);
            _echoCanceller.ProcessFrame(_inputAccum, _legacyReference, _referenceChannels, _postAec);
        }
        if (!_echoCanceller.Available)
        {
            RequestRecovery();
            return false;
        }
        if (!_loggedFirstAecFrame)
        {
            _loggedFirstAecFrame = true;
            _coldStartAecFrameLogCount++;
        }
        _processedAecFrames++;
        if (_processedAecFrames >= 500) _recoveryAttempts = 0;
        Interlocked.Exchange(ref _lastAecTick, Environment.TickCount64);
        Volatile.Write(ref _status, _processedAecFrames < 50 ? "WarmingUp" : "Active");
        CollectDiagnostics(_inputAccum, _reference, _postAec, _referenceChannels);
        return EchoCancellationEnabled;
    }

    private void SetReferenceRecovering()
    {
        _referenceState = "Recovering";
        _captureFramesWithoutRender = Math.Min(_captureFramesWithoutRender + 1, 10000);
        Volatile.Write(ref _status, "Recovering");
    }

    private void ObserveDelay(IAecReferenceProvider provider)
    {
        bool hasTiming = _echoCanceller is IStreamingAudioEchoCanceller
            ? _latestRenderTimingReliable
            : provider.TryGetLastPacketTiming(out _latestRenderTiming);
        if (hasTiming && _clockSynchronizer.TryEstimateDelayMs(_latestRenderTiming, out int raw))
        {
            bool changed = _delayStabilizer.Observe(raw, out int stable);
            if (_delayMode == AecDelayMode.Stabilized && changed)
            {
                _echoCanceller.SetStreamDelayMs(stable);
                if (!_loggedFirstStableDelay)
                {
                    _loggedFirstStableDelay = true;
                    _coldStartStableDelayLogCount++;
                }
            }
            else if (_delayMode == AecDelayMode.ObserveOnlyRaw) _echoCanceller.SetStreamDelayMs(raw);
        }
        else if (_inputTimestampReliable) _delayStabilizer.InvalidateTiming();
    }

    private void CollectDiagnostics(float[] mic, float[] reference, float[] output, int channels)
    {
        for (int i = 0; i < FrameSize; i++)
        {
            _micSumSq += mic[i] * mic[i];
            _outSumSq += output[i] * output[i];
            for (int c = 0; c < channels; c++)
            {
                float r = reference[i * channels + c];
                _refSumSq += r * r / channels;
            }
        }
        _dtDiagFrameCount++;
        _diagnostics.Push(mic, reference, output, channels, _referenceGeneration);
    }

    private void ResetEchoCancellerForGeneration(int generation, bool initial = false)
    {
        _referenceGeneration = generation;
        _referenceChangedThisPacket = true;
        bool resetNative = initial || _referenceRecovery.OnDiscontinuity(_captureFrameSerial);
        ResetReferenceState(resetNative, "ReferenceDiscontinuity");
        if (_inputTimestampReliable)
            _clockSynchronizer.UpdateMicrophoneTiming(new AudioPacketTiming(_inputDevicePosition, _inputQpcPosition100Ns, 0), true);
    }

    private void ResetNativeEchoCanceller(string reason)
    {
        _diagnostics.RecordAecReset(reason);
        _echoCanceller.Reset();
    }

    private void ResetReferenceState(bool resetNative, string reason = "ProcessorReset")
    {
        _clockSynchronizer.Reset();
        _delayStabilizer.Reset();
        if (resetNative) ResetNativeEchoCanceller(reason);
        _hasRenderHistory = false;
        _reprimeAfterReferenceGap = false;
        _renderFramesDrained = 0;
        _renderPacketSilent = false;
        _referenceState = "Unavailable";
        _healthyAecOutput = false;
        _aecTransition.Reset();
        _renderFrameCredits = 0;
        _receivedReferenceCredits = 0;
        _latestRenderTimingReliable = false;
        _captureFramesWithoutRender = 0;
        _processedAecFrames = 0;
        _loggedFirstAecFrame = _loggedFirstStableDelay = false;
        _micSumSq = _refSumSq = _outSumSq = 0;
        _dtDiagFrameCount = 0;
        _diagnostics.Reset(_referenceGeneration);
        Volatile.Write(ref _status, "WarmingUp");
    }

    private void RequestRecovery()
    {
        if (_recoveryTask != null) { Volatile.Write(ref _status, "Recovering"); return; }
        if (_recoveryFactory == null || _recoveryAttempts >= 3)
        {
            Volatile.Write(ref _status, "Failed");
            return;
        }
        Volatile.Write(ref _status, "Recovering");
        if (Environment.TickCount64 < _nextRecoveryTick) return;
        _recoveryAttempts++;
        var factory = _recoveryFactory;
        _recoveryTask = Task.Run(factory);
    }

    private void ObserveRecovery()
    {
        if (_recoveryTask is { IsCompleted: true } task)
        {
            _recoveryTask = null;
            IAudioFrameEchoCanceller? replacement = null;
            try { replacement = task.GetAwaiter().GetResult(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "AEC recovery failed"); }
            if (replacement?.Available == true)
            {
                var old = _echoCanceller;
                _echoCanceller = replacement;
                _ = Task.Run(old.Dispose);
                _referenceGeneration = int.MinValue;
                _referenceRecovery.Reset();
                ResetReferenceState(resetNative: false);
            }
            else
            {
                replacement?.Dispose();
                _nextRecoveryTick = Environment.TickCount64 + (1000L << Math.Min(_recoveryAttempts, 3));
            }
        }
        if (!_echoCanceller.Available) RequestRecovery();
    }

    private void EnsurePendingCapacity(int needed)
    {
        if (_pending.Length < needed) Array.Resize(ref _pending, Math.Max(needed, _pending.Length * 2));
    }

    private void ClearDryDelayLocked()
    {
        _dryDelayWritePos = 0;
        _dryDelayFilled = 0;
        Array.Clear(_dryDelayRing);
    }

    private void ClearFrameState()
    {
        _inputCount = _pendingCount = 0;
        _inputTimestampReliable = false;
        Array.Clear(_inputAccum);
        ClearDryDelayLocked();
    }

    private void HandleMicDiscontinuityLocked()
    {
        ClearFrameState();
        _inputDevicePosition = _inputQpcPosition100Ns = 0;
        _referenceGeneration = int.MinValue;
        _referenceRecovery.Reset();
        _captureFrameSerial = 0;
        _referenceChangedThisPacket = false;
        // Keep _wasProcessing/_wasDenoising and RNNoise GRU state intact so a brief
        // mic packet glitch does not trigger 3x native denoiser resets on the audio thread.
        ResetReferenceState(resetNative: true, reason: "MicDiscontinuity");
    }

    private void ResetLocked()
    {
        ClearFrameState();
        _inputDevicePosition = _inputQpcPosition100Ns = 0;
        _referenceGeneration = int.MinValue;
        _referenceRecovery.Reset();
        _captureFrameSerial = 0;
        _referenceChangedThisPacket = false;
        _wasProcessing = _wasDenoising = false;
        _denoiser.Reset();
        ResetReferenceState(resetNative: true);
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _recoveryAttempts = 0;
            _nextRecoveryTick = 0;
            ResetLocked();
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _echoCanceller.Dispose();
            _denoiser.Dispose();
            _diagnostics.Dispose();
            if (_recoveryTask != null)
                _ = _recoveryTask.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        }
    }
}
