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
    private const int SilenceDropDelayFrames = 30; // 300 ms silence before reclaiming 30 ms delay when OFF/0%
    private const float SilenceDropRmsThreshold = 0.001f; // ~ -60 dBFS
    private const long MicDiscontinuityCoalesceMs = 200;
    /// <summary>Matches WPF {0:P0} formatting: strengths below 0.5% display as 0% and bypass native denoising.</summary>
    internal const float NativeDenoiseBypassThreshold = 0.005f;
    // 闲置播放设备底噪门限（带 0 ms 开启、300 ms 尾音保持与滞回）：
    // 防止声卡/后台音频持续输出的 -45 dBFS 闲置底噪唤醒 WebRTC AEC3 盲压器，
    // 在无真实外放时把低电平耳机麦克风（-55~-65 dBFS）压死至 -82 dB 长达 30~46 秒；
    // 一旦出现真实可听外放（>= -40 dBFS），0 ms 立即全量放行并保持 300 ms 房间混响尾音。
    internal const double RenderGateOpenMeanSquare = 1e-4;  // -40.0 dBFS (RMS = 0.01)
    internal const double RenderGateCloseMeanSquare = 5e-5; // -43.0 dBFS (RMS ≈ 0.00707)
    internal const int RenderGateHangoverFrames = 30;       // 300 ms 混响尾音保持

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
    private bool _renderGateOpen;
    private int _renderGateHoldFrames;
    private string _referenceState = "Missing";
    private bool _aecOutputSelected;
    private readonly object _stateLock = new();
    private readonly IAudioFrameDenoiser _denoiser;
    private volatile IAudioFrameEchoCanceller _echoCanceller;
    private readonly Func<IAudioFrameEchoCanceller>? _recoveryFactory;
    private readonly float[] _inputAccum = new float[FrameSize];
    private readonly float[] _inputAccumL = new float[FrameSize];
    private readonly float[] _inputAccumR = new float[FrameSize];
    private readonly float[] _postAec = new float[FrameSize];
    private readonly float[] _denoised = new float[FrameSize];
    private readonly float[] _alignedDry = new float[FrameSize];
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
    private readonly (AudioPacketTiming Timing, bool Reliable)[] _renderTimingQueue = new (AudioPacketTiming, bool)[MaxRenderFramesPerDrain];
    private int _renderTimingHead;
    private int _renderTimingCount;
    private float[] _pendingL = new float[FrameSize * 4];
    private float[] _pendingR = new float[FrameSize * 4];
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
    private int _syntheticSilentRenderFrames;
    private int _renderFrameCredits;
    private AudioPacketTiming _latestRenderTiming;
    private bool _latestRenderTimingReliable;
    private bool _wasProcessing;

    // Denoiser timeline & smooth crossfade state (prevents 30 ms timeline skips / clicks / stale playback).
    private bool _wasWantDenoise;
    private bool _denoiseTimelineActive;
    private bool _denoiseTimelineCommitted; // true once at least one frame has been emitted on the delayed timeline
    private int _denoiseTimelineDelaySamples;
    private float _denoiseWetFade;
    private bool _denoiserHasProcessedFrames;
    private bool _awaitingDenoiserReset;
    private int _denoiserResetFromGeneration;
    private int _denoiserWarmupRemaining;
    private int _denoiseSilentFrames;

    // Packet-latched atomic parameter snapshot (read once in PreparePacket).
    private volatile bool _denoiseEnabled;
    private volatile float _denoiseWetMix = DeepFilterNetFrameProcessor.DefaultStrength;
    private volatile bool _echoCancellationEnabled;
    private bool _packetDenoiseEnabled;
    private float _packetDenoiseStrength;
    private bool _packetWantDenoise;
    private bool _packetEchoCancellationEnabled;

    private int _micDiscontinuityBurstCount;
    private int _cleanMicPacketsSinceDiscontinuity;
    private long _lastMicDiscontinuityResetTick;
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

    public bool DenoiseEnabled
    {
        get => _denoiseEnabled;
        set => _denoiseEnabled = value;
    }

    public float DenoiseWetMix
    {
        get => _denoiseWetMix;
        set => _denoiseWetMix = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
    }

    public bool DenoiseInitializing => _denoiser.IsInitializing;
    public bool DenoiseAvailable => _denoiser.Available;
    public bool DenoiseHasFailed => _denoiser.HasFailed;
    public string ActiveDenoiserName => _denoiser is DeepFilterNetFrameProcessor ? "DeepFilterNet3" : _denoiser.GetType().Name;

    public bool EchoCancellationEnabled
    {
        get => _echoCancellationEnabled;
        set => _echoCancellationEnabled = value;
    }

    public bool EchoCancellationAvailable => _echoCanceller.Available;
    public IAecReferenceProvider? ReferenceProvider { get; set; }
    public string EchoCancellationStatus
    {
        get
        {
            if (!_echoCancellationEnabled) return "Disabled";
            if (_disposed) return "Failed";
            string status = Volatile.Read(ref _status);
            return status is "Active" or "WarmingUp" && Environment.TickCount64 - Interlocked.Read(ref _lastAecTick) > 1000
                ? "NoReference" : status;
        }
    }
    public string EchoCancellationBackend
    {
        get
        {
            var aec = _echoCanceller;
            return aec is WebRtcAecProcessor ? "WebRTC AEC3" :
                aec is SpeexAecProcessor ? "SpeexDSP" : aec.GetType().Name;
        }
    }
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
        : this(new DeepFilterNetFrameProcessor(asyncInit: true), CreateEchoCanceller(), AecDelayMode.NativeAuto, CreateEchoCanceller) { }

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
            if (!PreparePacket(buffer, len, hasDiscontinuity))
            {
                SanitizeBufferInPlace(buffer, len);
                return;
            }
            ConsumePacket(buffer, len, devicePosition, qpcPosition100Ns, timestampReliable);
            int frames = len / 2;
            int available = Math.Min(frames, _pendingCount);
            for (int i = 0; i < available; i++)
            {
                buffer[i * 2] = _pendingL[i];
                buffer[i * 2 + 1] = _pendingR[i];
            }
            Array.Clear(buffer, available * 2, (frames - available) * 2);
            int remain = _pendingCount - available;
            if (remain > 0)
            {
                Array.Copy(_pendingL, available, _pendingL, 0, remain);
                Array.Copy(_pendingR, available, _pendingR, 0, remain);
            }
            _pendingCount = remain;
        }
    }

    internal (float[] Samples, int Count) ProcessPacket(float[] buffer, int len,
        ulong devicePosition = 0, ulong qpcPosition100Ns = 0, bool timestampReliable = false, bool hasDiscontinuity = false)
    {
        lock (_stateLock)
        {
            if (!PreparePacket(buffer, len, hasDiscontinuity))
            {
                SanitizeBufferInPlace(buffer, len);
                return (buffer, len);
            }
            ConsumePacket(buffer, len, devicePosition, qpcPosition100Ns, timestampReliable);
            int count = _pendingCount * 2;
            if (_packetOutput.Length < count) Array.Resize(ref _packetOutput, count);
            for (int i = 0; i < _pendingCount; i++)
            {
                _packetOutput[i * 2] = _pendingL[i];
                _packetOutput[i * 2 + 1] = _pendingR[i];
            }
            _pendingCount = 0;
            return (_packetOutput, count);
        }
    }

    private static void SanitizeBufferInPlace(float[] buffer, int len)
    {
        for (int i = 0; i < len; i++)
        {
            float s = buffer[i];
            if (!float.IsFinite(s)) buffer[i] = 0f;
        }
    }

    private bool PreparePacket(float[] buffer, int len, bool hasDiscontinuity)
    {
        if (len < 0 || len > buffer.Length) throw new ArgumentOutOfRangeException(nameof(len));
        if (_disposed || len == 0) return false;

        // Latch UI/pipeline parameters once per packet for atomic framing consistency.
        _packetDenoiseEnabled = _denoiseEnabled;
        float strength = _denoiseWetMix;
        _packetDenoiseStrength = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0f;
        _packetEchoCancellationEnabled = _echoCancellationEnabled;

        ObserveRecovery();

        bool wantDenoise = _packetDenoiseEnabled && !_denoiser.HasFailed &&
            (!_denoiser.SupportsNativeStrength || _packetDenoiseStrength >= NativeDenoiseBypassThreshold);
        _packetWantDenoise = wantDenoise;

        // Only collapse an inactive denoiser timeline immediately when ZERO frames have been
        // committed to that delayed timeline (prevents jumping 30 ms during warmup or hot 0%->pos->0%).
        if (!wantDenoise && !_denoiseTimelineCommitted)
        {
            _denoiseTimelineActive = false;
            _denoiseTimelineDelaySamples = 0;
            _denoiseWetFade = 0f;
            _denoiseSilentFrames = 0;
        }

        // Keep processing active while either effect is wanted, denoiser timeline is still draining/fading,
        // or an AEC reference is available for background adaptation.
        bool active = wantDenoise || _denoiseTimelineActive || _denoiseWetFade > 0f ||
            (ReferenceProvider?.ChannelCount > 0 && (_echoCanceller.Available || _packetEchoCancellationEnabled));

        if (hasDiscontinuity)
        {
            _cleanMicPacketsSinceDiscontinuity = 0;
            HandleMicDiscontinuityLocked(active);
        }
        else if (_micDiscontinuityBurstCount > 0)
        {
            _cleanMicPacketsSinceDiscontinuity++;
            if (_cleanMicPacketsSinceDiscontinuity >= 20)
            {
                _micDiscontinuityBurstCount = 0;
                _cleanMicPacketsSinceDiscontinuity = 0;
            }
        }
        if (active != _wasProcessing)
        {
            ClearFrameState();
            if (_wasProcessing) ResetReferenceState(resetNative: true);
            else _aecTransition.Reset(startWet: _packetEchoCancellationEnabled && _echoCanceller.Available);
            _wasProcessing = active;
        }

        if (wantDenoise && !_wasWantDenoise)
        {
            _denoiseSilentFrames = 0;
            if (!_denoiseTimelineActive)
            {
                _denoiseTimelineDelaySamples = Math.Clamp(_denoiser.DelaySamples, 0, MaxDryDelaySamples - 1);
                _denoiseTimelineActive = true;
                if (_denoiserHasProcessedFrames)
                {
                    TriggerDenoiserAsyncResetLocked();
                }
                else if (_denoiser.Available && !_denoiser.IsInitializing)
                {
                    // Cold start with a brand-new untouched denoiser: enter wet immediately at exact delay.
                    _awaitingDenoiserReset = false;
                    _denoiserWarmupRemaining = 0;
                    _denoiseWetFade = 1f;
                }
                else
                {
                    // Still warming up asynchronously in background: deliver aligned dry until ready.
                    _awaitingDenoiserReset = false;
                    _denoiserWarmupRemaining = _denoiseTimelineDelaySamples;
                    _denoiseWetFade = 0f;
                }
            }
            else if (_denoiserHasProcessedFrames)
            {
                // Timeline stayed active after recent OFF / 0%: rebuild fresh denoiser off-thread
                // while continuing aligned dry output so no stale pre-OFF audio ever leaks.
                TriggerDenoiserAsyncResetLocked();
            }
        }
        _wasWantDenoise = wantDenoise;

        if (!active)
        {
            _referenceRecovery.OnMissingReference();
            Volatile.Write(ref _status, _echoCanceller.Available ? "NoReference" : "Failed");
        }
        return active;
    }

    private void TriggerDenoiserAsyncResetLocked()
    {
        int genBefore = _denoiser.SessionGeneration;
        _denoiser.BeginAsyncReset();
        _denoiserHasProcessedFrames = false;
        _denoiserResetFromGeneration = genBefore;
        _awaitingDenoiserReset = _denoiser.IsInitializing;
        _denoiserWarmupRemaining = _denoiseTimelineDelaySamples;
        _denoiseWetFade = 0f;
    }

    private void ConsumePacket(float[] buffer, int len, ulong devicePosition, ulong qpcPosition100Ns, bool timestampReliable)
    {
        int frames = len / 2;
        int completeFramesInPacket = Math.Max(1, (_inputCount + frames) / FrameSize);
        // Capture packets can contain several 10 ms frames. Drain current render once per packet,
        // passing THIS packet's actual QPC/reliability so live-vs-late render comparison never uses a stale previous frame.
        if (_echoCanceller is IStreamingAudioEchoCanceller)
            DrainRenderFrames(completeFramesInPacket, qpcPosition100Ns, timestampReliable);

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
            {
                float l = buffer[(index + i) * 2];
                float r = buffer[(index + i) * 2 + 1];
                l = float.IsFinite(l) ? Math.Clamp(l, -1f, 1f) : 0f;
                r = float.IsFinite(r) ? Math.Clamp(r, -1f, 1f) : 0f;
                _inputAccumL[_inputCount + i] = l;
                _inputAccumR[_inputCount + i] = r;
                _inputAccum[_inputCount + i] = (l + r) * 0.5f;
            }
            _inputCount += take;
            index += take;
            if (_inputCount != FrameSize) continue;
            // In multi-frame capture packets (e.g. 20 ms buffers), check for newly arrived
            // render frames before subsequent frames so recovery/streaming does not falsely starve.
            if (index > take && _echoCanceller is IStreamingAudioEchoCanceller && _receivedReferenceCredits == 0)
                DrainRenderFrames(1, _inputQpcPosition100Ns, _inputTimestampReliable);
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
        else
        {
            // Keep Speex/legacy AEC wet state synchronized so turning AEC OFF restores pureStereoDry.
            _aecTransition.Reset(startWet: _aecOutputSelected);
            if (!_aecOutputSelected)
                Array.Copy(_inputAccum, _postAec, FrameSize);
        }

        EnsurePendingCapacity(_pendingCount + FrameSize);

        // Preserve original stereo capture untouched when neither AEC output nor denoising/fading is active.
        bool pureStereoDry = !_aecOutputSelected && _aecTransition.Wet <= 1e-6f &&
                             !_packetWantDenoise && !_denoiseTimelineActive && _denoiseWetFade <= 1e-6f;
        if (pureStereoDry)
        {
            Array.Copy(_inputAccumL, 0, _pendingL, _pendingCount, FrameSize);
            Array.Copy(_inputAccumR, 0, _pendingR, _pendingCount, FrameSize);
            _diagnostics.PushPipeline(_inputAccum, _postAec, _pendingL, _pendingCount,
                _referenceGeneration, _referenceState, _captureFramesWithoutRender, _aecOutputSelected,
                _aecTransition.Wet, false);
            _pendingCount += FrameSize;
            return;
        }

        bool denoiseActiveOutput = ApplyTimelineContinuousDenoiseLocked();
        _diagnostics.PushPipeline(_inputAccum, _postAec, _pendingL, _pendingCount,
            _referenceGeneration, _referenceState, _captureFramesWithoutRender, _aecOutputSelected,
            _aecTransition.Wet, denoiseActiveOutput);
        _pendingCount += FrameSize;
    }

    private bool ApplyTimelineContinuousDenoiseLocked()
    {
        if (!_denoiseTimelineActive)
        {
            WriteMonoPendingLocked(_postAec);
            return false;
        }

        // Advance time-aligned dry delay line on every frame while the denoiser timeline is active.
        _denoiseTimelineCommitted = true;
        int delay = _denoiseTimelineDelaySamples;
        double stereoAndOutSumSq = 0d;
        if (delay == 0)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                float s = float.IsFinite(_postAec[i]) ? Math.Clamp(_postAec[i], -1f, 1f) : 0f;
                _alignedDry[i] = s;
                stereoAndOutSumSq += s * s + _inputAccumL[i] * _inputAccumL[i] + _inputAccumR[i] * _inputAccumR[i];
            }
        }
        else
        {
            for (int i = 0; i < FrameSize; i++)
            {
                float s = float.IsFinite(_postAec[i]) ? Math.Clamp(_postAec[i], -1f, 1f) : 0f;
                float d = _dryDelayFilled >= delay
                    ? _dryDelayRing[(_dryDelayWritePos - delay + MaxDryDelaySamples) % MaxDryDelaySamples]
                    : 0f;
                _alignedDry[i] = d;
                _dryDelayRing[_dryDelayWritePos] = s;
                _dryDelayWritePos = (_dryDelayWritePos + 1) % MaxDryDelaySamples;
                if (_dryDelayFilled < MaxDryDelaySamples) _dryDelayFilled++;
                stereoAndOutSumSq += s * s + d * d + _inputAccumL[i] * _inputAccumL[i] + _inputAccumR[i] * _inputAccumR[i];
            }
        }

        // Check whether an in-flight background reset has installed a fresh session.
        if (_awaitingDenoiserReset && !_denoiser.IsInitializing)
        {
            if (_denoiser.Available &&
                (_denoiser.SessionGeneration != _denoiserResetFromGeneration || _denoiser is not DeepFilterNetFrameProcessor))
            {
                _awaitingDenoiserReset = false;
            }
            else if (_denoiser.HasFailed)
            {
                _awaitingDenoiserReset = false;
            }
        }

        bool canRunWet = !_awaitingDenoiserReset && _denoiser.Available && !_denoiser.IsInitializing;
        bool needWetFrame = (_packetWantDenoise || _denoiseWetFade > 0f) && canRunWet;
        bool wetProduced = false;

        if (needWetFrame)
        {
            if (_denoiser.SupportsNativeStrength && _packetWantDenoise)
                _denoiser.SetStrength(_packetDenoiseStrength);
            wetProduced = _denoiser.TryProcessFrame(_postAec, _denoised);
            if (wetProduced)
                _denoiserHasProcessedFrames = true;
        }

        if (!wetProduced)
        {
            // Warming, rebuilding, failed, or fully bypassed: stay on exact aligned dry timeline!
            _denoiseWetFade = 0f;
            WriteMonoPendingLocked(_alignedDry);
            MaybeDropInactiveTimelineOnSilenceLocked(stereoAndOutSumSq);
            return false;
        }

        if (_denoiserWarmupRemaining > 0)
        {
            // Freshly reset/warmed denoiser is still filling its algorithmic delay pipeline;
            // output aligned dry so listeners experience zero silence gap or skipped words.
            _denoiserWarmupRemaining = Math.Max(0, _denoiserWarmupRemaining - FrameSize);
            _denoiseWetFade = 0f;
            WriteMonoPendingLocked(_alignedDry);
            return false;
        }

        float targetFade = _packetWantDenoise ? 1f : 0f;
        float wetScale = _denoiser.SupportsNativeStrength ? 1f : _packetDenoiseStrength;
        float step = 1f / FrameSize; // 10 ms smooth crossfade
        for (int i = 0; i < FrameSize; i++)
        {
            if (_denoiseWetFade < targetFade)
                _denoiseWetFade = MathF.Min(targetFade, _denoiseWetFade + step);
            else if (_denoiseWetFade > targetFade)
                _denoiseWetFade = MathF.Max(targetFade, _denoiseWetFade - step);

            float effectiveWet = _denoiseWetFade * wetScale;
            float wetSample = float.IsFinite(_denoised[i]) ? Math.Clamp(_denoised[i], -1f, 1f) : _alignedDry[i];
            float mixed = wetSample * effectiveWet + _alignedDry[i] * (1f - effectiveWet);
            _pendingL[_pendingCount + i] = mixed;
            _pendingR[_pendingCount + i] = mixed;
        }

        if (!_packetWantDenoise && _denoiseWetFade <= 1e-6f)
        {
            _denoiseWetFade = 0f;
            MaybeDropInactiveTimelineOnSilenceLocked(stereoAndOutSumSq);
        }

        return _packetWantDenoise || _denoiseWetFade > 0f;
    }

    private void MaybeDropInactiveTimelineOnSilenceLocked(double stereoAndOutSumSq)
    {
        if (_packetWantDenoise || _denoiseWetFade > 1e-6f)
        {
            _denoiseSilentFrames = 0;
            return;
        }
        float rms = MathF.Sqrt((float)(stereoAndOutSumSq / FrameSize));
        if (rms < SilenceDropRmsThreshold)
        {
            _denoiseSilentFrames++;
            if (_denoiseSilentFrames >= SilenceDropDelayFrames)
            {
                _denoiseTimelineActive = false;
                _denoiseTimelineCommitted = false;
                _denoiseTimelineDelaySamples = 0;
                _denoiseSilentFrames = 0;
                ClearDryDelayLocked();
            }
        }
        else
        {
            _denoiseSilentFrames = 0;
        }
    }

    private void WriteMonoPendingLocked(float[] monoFrame)
    {
        for (int i = 0; i < FrameSize; i++)
        {
            float s = float.IsFinite(monoFrame[i]) ? Math.Clamp(monoFrame[i], -1f, 1f) : 0f;
            _pendingL[_pendingCount + i] = s;
            _pendingR[_pendingCount + i] = s;
        }
    }

    private void DrainRenderFrames(int maxRecoverySlots = 1, ulong currentMicQpc100Ns = 0, bool currentMicTimestampReliable = false)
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
        int recoverySlotsUsed = 0;
        int recoveryCreditsGranted = 0;
        int recoveryCreditCap = Math.Max(maxRecoverySlots, 2);
        for (int i = 0; i < limit; i++)
        {
            if (!ReadReferenceFrame(provider)) break;
            if (_referenceRecovery.IsRecovering)
            {
                if (recoveryCreditsGranted < recoveryCreditCap)
                {
                    _receivedReferenceCredits = Math.Min(recoveryCreditCap, _receivedReferenceCredits + 1);
                    recoveryCreditsGranted++;
                }
                if (_referenceChangedThisPacket) continue;
                int slotOffset = Math.Min(recoverySlotsUsed, Math.Max(0, maxRecoverySlots - 1));
                recoverySlotsUsed++;
                if (!_referenceRecovery.OnReferenceFrame(_captureFrameSerial + slotOffset)) continue;
                ResetReferenceState(resetNative: true, reason: "ReferenceRecovered");
                if (_echoCanceller.ReferenceChannels != _referenceChannels) _echoCanceller.Configure(_referenceChannels);
            }
            else
            {
                _receivedReferenceCredits = Math.Min(MaxRenderFramesPerDrain, _receivedReferenceCredits + 1);
            }
            if (_reprimeAfterReferenceGap)
            {
                // Unknown render loss is not a known silent timeline. Re-anchor only when real reference resumes.
                ResetNativeEchoCanceller("MissingReferenceResumed");
                _reprimeAfterReferenceGap = false;
                _syntheticSilentRenderFrames = 0;
                _renderFrameCredits = 0;
                _processedAecFrames = 0;
            }
            else if (_syntheticSilentRenderFrames > 0)
            {
                // Compare against the CURRENT capture packet's QPC (not previous frame's stale QPC):
                // if the incoming render frame is already live/current (within 15 ms of this mic frame),
                // keep it and re-sync instead of dropping live audio.
                bool confirmedLiveCurrent = _latestRenderTimingReliable && currentMicTimestampReliable &&
                    currentMicQpc100Ns != 0 &&
                    _latestRenderTiming.QpcPosition100Ns + 150_000UL >= currentMicQpc100Ns;
                if (confirmedLiveCurrent)
                {
                    _syntheticSilentRenderFrames = 0;
                }
                else
                {
                    _syntheticSilentRenderFrames--;
                    _hasRenderHistory = true;
                    continue;
                }
            }
            double renderEnergy = 0;
            for (int sample = 0; sample < FrameSize * _referenceChannels; sample++)
                renderEnergy += _reference[sample] * _reference[sample];
            double meanSquare = renderEnergy / (FrameSize * _referenceChannels);
            _renderPacketSilent = meanSquare < 1e-12;
            float[] effectiveRender = SelectEffectiveRenderFrame(meanSquare);
            ((IStreamingAudioEchoCanceller)_echoCanceller).ProcessRenderFrame(effectiveRender, _referenceChannels);
            if (!_echoCanceller.Available) { RequestRecovery(); break; }
            EnqueueRenderTiming(_latestRenderTiming, _latestRenderTimingReliable);
            _hasRenderHistory = true;
            _renderFramesDrained++;
            _renderFrameCredits = Math.Min(MaxRenderFramesPerDrain, _renderFrameCredits + 1);
            _captureFramesWithoutRender = 0;
        }
    }

    private void EnqueueRenderTiming(AudioPacketTiming timing, bool reliable)
    {
        if (_renderTimingCount == _renderTimingQueue.Length)
        {
            _renderTimingHead = (_renderTimingHead + 1) % _renderTimingQueue.Length;
            _renderTimingCount--;
        }
        int tail = (_renderTimingHead + _renderTimingCount) % _renderTimingQueue.Length;
        _renderTimingQueue[tail] = (timing, reliable);
        _renderTimingCount++;
    }

    private bool TryDequeueRenderTiming(out AudioPacketTiming timing, out bool reliable)
    {
        if (_renderTimingCount > 0)
        {
            (timing, reliable) = _renderTimingQueue[_renderTimingHead];
            _renderTimingHead = (_renderTimingHead + 1) % _renderTimingQueue.Length;
            _renderTimingCount--;
            return true;
        }
        timing = _latestRenderTiming;
        reliable = _latestRenderTimingReliable;
        return false;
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
        int sampleCount = FrameSize * channels;
        for (int i = 0; i < sampleCount; i++)
        {
            float s = _readReference[i];
            _reference[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
        }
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
                // frames into AEC3's render FIFO. Beyond grace, track synthetic frames so late
                // historical packets are deduplicated instead of double-fed.
                if (_captureFramesWithoutRender > RenderJitterGraceFrames)
                {
                    streaming.ProcessRenderFrame(_silentRender, _referenceChannels);
                    _syntheticSilentRenderFrames++;
                }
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
            double meanSquare = energy / (FrameSize * _referenceChannels);
            _referenceState = meanSquare < 1e-12 ? "Silent" : "Active";
            _captureFramesWithoutRender = 0;
            float[] effectiveLegacyRef = SelectEffectiveRenderFrame(meanSquare);
            Array.Copy(effectiveLegacyRef, _legacyReference, FrameSize * _referenceChannels);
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
        return _packetEchoCancellationEnabled;
    }

    private void SetReferenceRecovering()
    {
        _referenceState = "Recovering";
        _captureFramesWithoutRender = Math.Min(_captureFramesWithoutRender + 1, 10000);
        Volatile.Write(ref _status, "Recovering");
    }

    private void ObserveDelay(IAecReferenceProvider provider)
    {
        AudioPacketTiming timing;
        bool hasTiming;
        if (_echoCanceller is IStreamingAudioEchoCanceller)
        {
            TryDequeueRenderTiming(out timing, out hasTiming);
        }
        else
        {
            hasTiming = provider.TryGetLastPacketTiming(out timing);
        }
        if (hasTiming && _clockSynchronizer.TryEstimateDelayMs(timing, out int raw))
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
        _renderTimingHead = _renderTimingCount = 0;
        _syntheticSilentRenderFrames = 0;
        _echoCanceller.Reset();
    }

    private float[] SelectEffectiveRenderFrame(double meanSquare)
    {
        if (meanSquare >= RenderGateOpenMeanSquare)
        {
            _renderGateOpen = true;
            _renderGateHoldFrames = RenderGateHangoverFrames;
            return _reference;
        }
        if (_renderGateOpen)
        {
            if (meanSquare >= RenderGateCloseMeanSquare)
            {
                _renderGateHoldFrames = RenderGateHangoverFrames;
                return _reference;
            }
            if (_renderGateHoldFrames > 0)
            {
                _renderGateHoldFrames--;
                return _reference;
            }
            _renderGateOpen = false;
        }
        return _silentRender;
    }

    private void ResetReferenceState(bool resetNative, string reason = "ProcessorReset")
    {
        _clockSynchronizer.Reset();
        _delayStabilizer.Reset();
        if (resetNative) ResetNativeEchoCanceller(reason);
        _hasRenderHistory = false;
        _reprimeAfterReferenceGap = false;
        _syntheticSilentRenderFrames = 0;
        _renderTimingHead = _renderTimingCount = 0;
        _renderFramesDrained = 0;
        _renderPacketSilent = false;
        _renderGateOpen = false;
        _renderGateHoldFrames = 0;
        _referenceState = "Unavailable";
        _healthyAecOutput = false;
        _aecTransition.Reset(startWet: _packetEchoCancellationEnabled && _echoCanceller.Available);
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
        if (_pendingL.Length < needed)
        {
            int nextSize = Math.Max(needed, _pendingL.Length * 2);
            Array.Resize(ref _pendingL, nextSize);
            Array.Resize(ref _pendingR, nextSize);
        }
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
        Array.Clear(_inputAccumL);
        Array.Clear(_inputAccumR);
        ClearDryDelayLocked();
    }

    private void HandleMicDiscontinuityLocked(bool active)
    {
        bool hasAecState = _hasRenderHistory || _processedAecFrames > 0 ||
                           _referenceGeneration != int.MinValue || _renderFrameCredits > 0;
        bool hasAnyState = hasAecState || _inputCount > 0 || _pendingCount > 0 ||
                           (_denoiseTimelineActive && _denoiserHasProcessedFrames);
        if (!active || !hasAnyState)
            return;

        long now = Environment.TickCount64;
        _micDiscontinuityBurstCount++;
        bool firstOrOutsideCooldown = _micDiscontinuityBurstCount == 1 ||
                                      now - _lastMicDiscontinuityResetTick >= MicDiscontinuityCoalesceMs;
        if (!firstOrOutsideCooldown)
            return;

        _lastMicDiscontinuityResetTick = now;

        // Discard partial incomplete capture frame and dry delay across a real hardware gap,
        // while coalesced discontinuity storms preserve frame accumulation and AEC FIFO credits.
        _inputCount = _pendingCount = 0;
        _inputTimestampReliable = false;
        Array.Clear(_inputAccum);
        Array.Clear(_inputAccumL);
        Array.Clear(_inputAccumR);
        _inputDevicePosition = _inputQpcPosition100Ns = 0;
        _referenceGeneration = int.MinValue;
        _referenceRecovery.Reset();
        _captureFrameSerial = 0;
        _referenceChangedThisPacket = false;

        ClearDryDelayLocked();
        // Quarantine any pre-discontinuity audio still inside DeepFilterNet3's 30 ms buffer
        // using a non-blocking background rebuild so the WASAPI capture thread never stalls
        // and stale pre-gap speech is never replayed.
        if (_denoiseTimelineActive && _denoiserHasProcessedFrames)
            TriggerDenoiserAsyncResetLocked();

        if (hasAecState)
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
        _wasProcessing = _wasWantDenoise = false;
        _denoiseTimelineActive = false;
        _denoiseTimelineCommitted = false;
        _denoiseTimelineDelaySamples = 0;
        _denoiseWetFade = 0f;
        _denoiserWarmupRemaining = 0;
        _denoiseSilentFrames = 0;
        _micDiscontinuityBurstCount = 0;
        _cleanMicPacketsSinceDiscontinuity = 0;
        if (_denoiserHasProcessedFrames)
        {
            _denoiser.BeginAsyncReset();
            _denoiserHasProcessedFrames = false;
        }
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
