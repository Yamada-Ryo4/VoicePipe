namespace VoicePipe.Audio;

/// <summary>
/// 麦克风 Mic_Path 唯一的 48kHz/480-sample 分帧器。
/// 完整帧按 AEC（可选）→ RNNoise（可选）处理，RNNoise 干声与湿声统一延迟一帧。
/// </summary>
internal sealed class MicrophoneFrameProcessor : IDisposable
{
    public const int FrameSize = 480;

    private readonly IAudioFrameDenoiser _denoiser;
    private readonly IAudioFrameEchoCanceller _echoCanceller;
    private readonly float[] _inputAccum = new float[FrameSize];
    private readonly float[] _postAec = new float[FrameSize];
    private readonly float[] _denoised = new float[FrameSize];
    private readonly float[] _previousDry = new float[FrameSize];
    private readonly AecClockSynchronizer _clockSynchronizer = new();
    private readonly AecDelayStabilizer _delayStabilizer = new();
    private readonly DoubleTalkDetector _doubleTalkDetector = new();
    private readonly float[] _refMonoForDt = new float[FrameSize];
    // 仅诊断：不参与 delay、AEC reset 或音频输出控制。
    private readonly DelayedReferenceCorrelationAnalyzer _delayedCorrelationAnalyzer = new();
    private readonly AecDelayMode _delayMode;
    private long _lastDelayLogTick;
    private bool _loggedFirstStableDelay;
    private bool _loggedFirstAecFrame;
    private int _coldStartAecFrameLogCount;
    private int _coldStartStableDelayLogCount;
    // ── 双讲诊断累积器：每帧累加三路平方和，10s 日志时算平均 RMS + ERLE ──
    private long _lastDtDiagLogTick;
    private long _lastCorrelationDiagLogTick;
    private double _micSumSq;
    private double _refSumSq;
    private double _outSumSq;
    private int _dtDiagFrameCount;
    private float[] _reference = new float[FrameSize];
    private float[] _pending = new float[FrameSize * 4];
    private int _inputCount;
    private int _pendingCount;
    private ulong _inputDevicePosition;
    private ulong _inputQpcPosition100Ns;
    private bool _inputTimestampReliable;
    private int _referenceGeneration = int.MinValue;
    private bool _hasPreviousDry;
    private bool _disposed;

    public bool DenoiseEnabled { get; set; }
    public float DenoiseWetMix { get; set; } = 0.85f;
    public bool DenoiseAvailable => _denoiser.Available;
    public bool EchoCancellationEnabled { get; set; }
    public bool EchoCancellationAvailable => _echoCanceller.Available;
    public IAecReferenceProvider? ReferenceProvider { get; set; }
    internal AecDelayMode DelayMode => _delayMode;
    internal AecDelaySnapshot DelaySnapshot => _delayStabilizer.Snapshot;
    // 测试用：暴露冷启动日志状态，验证 generation 变化后日志被重新触发。
    internal bool LoggedFirstAecFrame => _loggedFirstAecFrame;
    internal bool LoggedFirstStableDelay => _loggedFirstStableDelay;
    // 测试用：累计冷启动日志触发次数，验证 generation 变化后日志被重新触发（每 epoch 各 +1）。
    internal int ColdStartAecFrameLogCount => _coldStartAecFrameLogCount;
    internal int ColdStartStableDelayLogCount => _coldStartStableDelayLogCount;
    // 测试用：双讲诊断累积器当前值，验证能量采集与 reset 清零。
    internal int DoubleTalkDiagFrameCount => _dtDiagFrameCount;
    internal double MicSumSq => _micSumSq;
    internal double RefSumSq => _refSumSq;
    internal double OutSumSq => _outSumSq;

    public MicrophoneFrameProcessor() : this(new RnnoiseFrameProcessor(), CreateEchoCanceller()) { }

    internal MicrophoneFrameProcessor(IAudioFrameDenoiser denoiser)
        : this(denoiser, CreateEchoCanceller()) { }

    /// <summary>
    /// 优先使用 WebRTC AEC3（收敛快、效果更好），不可用时回退到 SpeexDSP。
    /// </summary>
    private static IAudioFrameEchoCanceller CreateEchoCanceller()
    {
        try
        {
            var webrtc = new WebRtcAecProcessor();
            if (webrtc.Available)
            {
                Serilog.Log.Information("MicrophoneFrameProcessor: 使用 WebRTC AEC3");
                return webrtc;
            }
            webrtc.Dispose();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "MicrophoneFrameProcessor: WebRTC AEC3 不可用，回退到 SpeexDSP");
        }
        Serilog.Log.Information("MicrophoneFrameProcessor: 使用 SpeexDSP");
        return new SpeexAecProcessor();
    }

    internal MicrophoneFrameProcessor(
        IAudioFrameDenoiser denoiser,
        IAudioFrameEchoCanceller echoCanceller,
        AecDelayMode delayMode = AecDelayMode.NativeAuto)
    {
        _denoiser = denoiser;
        _echoCanceller = echoCanceller;
        _delayMode = delayMode;
    }

    public void ProcessStereo48k(float[] buffer, int len)
        => ProcessStereo48k(buffer, len, 0, 0, timestampReliable: false);

    internal void ProcessStereo48k(
        float[] buffer,
        int len,
        ulong devicePosition,
        ulong qpcPosition100Ns,
        bool timestampReliable)
    {
        if (_disposed || len <= 0 || !HasActiveProcessing()) return;

        int frames = len / 2;
        int inputIndex = 0;
        while (inputIndex < frames)
        {
            if (_inputCount == 0)
            {
                _inputDevicePosition = devicePosition + (ulong)inputIndex;
                _inputQpcPosition100Ns = qpcPosition100Ns +
                    (ulong)((long)inputIndex * 10_000_000 / AudioFormat.SampleRate);
                _inputTimestampReliable = timestampReliable;
            }
            else if (!timestampReliable)
            {
                _inputTimestampReliable = false;
            }

            int take = Math.Min(FrameSize - _inputCount, frames - inputIndex);
            for (int i = 0; i < take; i++)
            {
                int source = (inputIndex + i) * 2;
                _inputAccum[_inputCount + i] = (buffer[source] + buffer[source + 1]) * 0.5f;
            }
            _inputCount += take;
            inputIndex += take;

            if (_inputCount == FrameSize)
            {
                UpdateMicrophoneTiming(
                    _inputDevicePosition,
                    _inputQpcPosition100Ns,
                    _inputTimestampReliable);
                ProcessCompleteFrame();
                _inputCount = 0;
            }
        }

        int available = Math.Min(frames, _pendingCount);
        for (int i = 0; i < available; i++)
        {
            float sample = _pending[i];
            buffer[i * 2] = sample;
            buffer[i * 2 + 1] = sample;
        }
        for (int i = available; i < frames; i++)
        {
            buffer[i * 2] = 0f;
            buffer[i * 2 + 1] = 0f;
        }

        int remain = _pendingCount - available;
        if (remain > 0) Array.Copy(_pending, available, _pending, 0, remain);
        _pendingCount = remain;
    }

    internal void UpdateMicrophoneTiming(
        ulong devicePosition,
        ulong qpcPosition100Ns,
        bool timestampReliable)
    {
        _clockSynchronizer.UpdateMicrophoneTiming(
            new AudioPacketTiming(devicePosition, qpcPosition100Ns, 0),
            timestampReliable);
        // 麦克风 timestamp 本身不可靠时，本帧的 delay 估计无意义，清候选窗口（保留 Applied）。
        if (!timestampReliable)
            _delayStabilizer.InvalidateTiming();
    }

    private bool HasActiveProcessing()
        => DenoiseEnabled && _denoiser.Available ||
           _echoCanceller.Available && ReferenceProvider?.ChannelCount > 0;

    private void ProcessCompleteFrame()
    {
        bool aecApplied = TryApplyAec();
        if (!aecApplied) Array.Copy(_inputAccum, _postAec, FrameSize);

        if (DenoiseEnabled && _denoiser.Available)
        {
            _denoiser.ProcessFrame(_postAec, _denoised);
            EnsurePendingCapacity(_pendingCount + FrameSize);

            float wet = Math.Clamp(DenoiseWetMix, 0f, 1f);
            float dry = 1f - wet;
            for (int i = 0; i < FrameSize; i++)
            {
                float alignedDry = _hasPreviousDry ? _previousDry[i] : 0f;
                _pending[_pendingCount + i] = _denoised[i] * wet + alignedDry * dry;
            }
            _pendingCount += FrameSize;
            Array.Copy(_postAec, _previousDry, FrameSize);
            _hasPreviousDry = true;
        }
        else
        {
            EnsurePendingCapacity(_pendingCount + FrameSize);
            Array.Copy(_postAec, 0, _pending, _pendingCount, FrameSize);
            _pendingCount += FrameSize;
        }
    }

    private bool TryApplyAec()
    {
        var provider = ReferenceProvider;
        // AEC 滤波器始终后台运行（即使 EchoCancellationEnabled=false），保持持续适应状态。
        // 这样用户开/关 AEC 时是即时切换，不需要等待收敛。
        // EchoCancellationEnabled=false 时：仍跑 AEC 但丢弃输出（直通麦克风）
        // EchoCancellationEnabled=true 时：跑 AEC 并使用输出
        if (!_echoCanceller.Available || provider == null || provider.ChannelCount <= 0)
            return false;

        int generationBeforeRead = provider.Generation;
        int channels = provider.ChannelCount;
        int needed = FrameSize * channels;
        if (_reference.Length < needed) _reference = new float[needed];
        if (!provider.TryReadFrame(_reference, FrameSize)) return false;

        int generationAfterRead = provider.Generation;
        int generation = generationAfterRead != generationBeforeRead ? generationAfterRead : generationBeforeRead;
        if (_referenceGeneration == int.MinValue)
        {
            _referenceGeneration = generationBeforeRead;
            if (generationAfterRead != generationBeforeRead)
                ResetEchoCancellerForGeneration(generationAfterRead);
        }
        else if (_referenceGeneration != generation)
        {
            ResetEchoCancellerForGeneration(generation);
        }

        if (provider.TryGetLastPacketTiming(out var referenceTiming) &&
            _clockSynchronizer.TryEstimateDelayMs(referenceTiming, out int rawDelayMs))
        {
            // 注意：之前尝试在双讲时冻结 Applied（InvalidateTiming），但 DoubleTalkDetector
            // 在 VRChat+视频场景下全程误判为双讲，导致 Applied 永远无法 bootstrap，SetDelay=0。
            // 已回退：不再用双讲检测器冻结 delay。重锚水位异常仍是独立问题，
            // 但它不能解释 FIFO/时序稳定时的低 ERLE；本轮仅采集相关性证据，不改此控制路径。
            bool changed = _delayStabilizer.Observe(rawDelayMs, out int stableDelayMs);
            if (_delayMode == AecDelayMode.Stabilized)
            {
                if (changed)
                {
                    _echoCanceller.SetStreamDelayMs(stableDelayMs);
                    if (!_loggedFirstStableDelay)
                    {
                        _loggedFirstStableDelay = true;
                        _coldStartStableDelayLogCount++;
                        Serilog.Log.Information(
                            "AEC延迟首次稳定: Applied={Delay} BootstrapFrames=7 Generation={Generation}",
                            stableDelayMs, _referenceGeneration);
                    }
                }
            }
            else if (_delayMode == AecDelayMode.ObserveOnlyRaw)
            {
                // Phase A observe-only：仍把 raw delay 直接交给 AEC3，保留旧行为用于回归比较。
                _echoCanceller.SetStreamDelayMs(rawDelayMs);
            }
            // NativeAuto：仍保留 QPC 观测快照，但不调用 SetStreamDelayMs。
            // WebRTC AEC3 由内部 delay estimator 对齐 render/capture，避免持续注入未经声学验证的 QPC 差。
        }
        else
        {
            // UpdateMicrophoneTiming() has already invalidated this completed frame when
            // the microphone timestamp itself was unreliable. Only invalidate here when
            // mic timing was valid but reference timing was absent/invalid.
            if (_inputTimestampReliable)
                _delayStabilizer.InvalidateTiming();
        }
        LogDelayIfDue();
        LogDoubleTalkDiagIfDue();
        LogDelayedCorrelationDiagIfDue();

        if (_echoCanceller.ReferenceChannels != channels)
            _echoCanceller.Configure(channels);
        if (!_echoCanceller.Available || _echoCanceller.ReferenceChannels != channels) return false;

        // 始终跑 AEC 适应（后台保持收敛），但只有开关开着时才使用输出
        if (!_loggedFirstAecFrame)
        {
            _loggedFirstAecFrame = true;
            _coldStartAecFrameLogCount++;
            Serilog.Log.Information("AEC冷启动首帧: Generation={Generation} DelayMode={Mode}", _referenceGeneration, _delayMode);
        }
        if (EchoCancellationEnabled)
        {
            _echoCanceller.ProcessFrame(_inputAccum, _reference, channels, _postAec);
            CollectDoubleTalkDiagnostics(_inputAccum, _reference, _postAec, channels);
            return true;
        }
        else
        {
            // 后台空跑：喂同样的输入让滤波器持续适应，但丢弃输出
            _echoCanceller.ProcessFrame(_inputAccum, _reference, channels, _postAec);
            CollectDoubleTalkDiagnostics(_inputAccum, _reference, _postAec, channels);
            return false; // 返回 false -> 上层直通麦克风（_inputAccum -> _postAec）
        }
    }

    /// <summary>
    /// 参考源真正换代（切源或明确 discontinuity）时统一重置 AEC 相关状态。
    /// 必须同时清 clockSynchronizer 和 delayStabilizer：WebRtcAecProcessor.Reset()
    /// 会把 native _estimatedDelayMs 归零到 profile 默认值，若这里保留旧的
    /// median/applied 候选，稳定器会以为 native 仍在旧延迟上，从而长时间不下发修正。
    /// 短暂重缓冲（Rebuffering/HardUnderrun）不会走到这里——TryReadFrame 返回 false
    /// 时本方法不被调用，AEC3 保留已收敛的滤波器状态。
    /// </summary>
    private void ResetEchoCancellerForGeneration(int generation)
    {
        _referenceGeneration = generation;
        _clockSynchronizer.Reset();
        // 重新应用当前帧的麦克风时序：Reset 清掉了 _hasMicrophoneTiming，
        // 但本帧的 mic timestamp 已在 UpdateMicrophoneTiming 中设好且仍然有效。
        // 若不重新应用，TryEstimateDelayMs 会因 _hasMicrophoneTiming=false 走 InvalidateTiming，
        // 导致切源后第一帧被白白浪费为无效样本，延迟 bootstrap 多花一帧。
        if (_inputTimestampReliable)
            _clockSynchronizer.UpdateMicrophoneTiming(
                new AudioPacketTiming(_inputDevicePosition, _inputQpcPosition100Ns, 0),
                reliable: true);
        _delayStabilizer.Reset();
        _echoCanceller.Reset();
        // ★ 冷启动日志 per-generation：generation 变化代表新 AEC epoch（切源/discontinuity），
        //   上一 epoch 的"首次"日志不再适用，必须重置让新 epoch 的冷启动阶段重新可观测。
        //   _lastDelayLogTick 清零让新 epoch 立即输出一次延迟状态。
        _loggedFirstStableDelay = false;
        _loggedFirstAecFrame = false;
        _lastDelayLogTick = 0;
        // 双讲诊断累积器随 epoch 重置，避免把旧 epoch 的能量统计混入新 epoch。
        _lastDtDiagLogTick = 0;
        _micSumSq = 0;
        _refSumSq = 0;
        _outSumSq = 0;
        _dtDiagFrameCount = 0;
        _delayedCorrelationAnalyzer.Reset();
        _lastCorrelationDiagLogTick = 0;
        // 双讲检测器随 epoch 重置，新 epoch 从零开始积累互相关统计。
        _doubleTalkDetector.Reset();
    }

    private void EnsurePendingCapacity(int needed)
    {
        if (_pending.Length >= needed) return;
        int size = _pending.Length;
        while (size < needed) size *= 2;
        Array.Resize(ref _pending, size);
    }

    public void Reset()
    {
        _inputCount = 0;
        _pendingCount = 0;
        _inputDevicePosition = 0;
        _inputQpcPosition100Ns = 0;
        _inputTimestampReliable = false;
        _referenceGeneration = int.MinValue;
        _hasPreviousDry = false;
        Array.Clear(_inputAccum);
        Array.Clear(_postAec);
        Array.Clear(_denoised);
        Array.Clear(_previousDry);
        _clockSynchronizer.Reset();
        _delayStabilizer.Reset();
        _denoiser.Reset();
        _echoCanceller.Reset();
        // 同 ResetEchoCancellerForGeneration：Reset 也代表新 epoch（如切麦），冷启动日志状态必须重置。
        _loggedFirstStableDelay = false;
        _loggedFirstAecFrame = false;
        _lastDelayLogTick = 0;
        _lastDtDiagLogTick = 0;
        _micSumSq = 0;
        _refSumSq = 0;
        _outSumSq = 0;
        _dtDiagFrameCount = 0;
        _delayedCorrelationAnalyzer.Reset();
        _lastCorrelationDiagLogTick = 0;
        _doubleTalkDetector.Reset();
    }

    private void LogDelayIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _lastDelayLogTick < 10_000) return;
        _lastDelayLogTick = now;
        AecDelaySnapshot snapshot = _delayStabilizer.Snapshot;
        Serilog.Log.Information(
            "AEC延迟: Mode={Mode} Raw={Raw} Median={Median} Applied={Applied} Samples={Samples} Invalid={Invalid}",
            _delayMode,
            snapshot.RawDelayMs,
            snapshot.MedianDelayMs,
            snapshot.AppliedDelayMs,
            snapshot.ValidSamples,
            snapshot.InvalidSamples);
    }

    /// <summary>
    /// 双讲诊断：每 10s 输出近端/参考/AEC输出三路 RMS（dBFS）和 ERLE。
    /// ERLE = MicRmsDb - OutRmsDb，收敛良好时 >15dB，双讲发散时下降。
    /// 用 10s 窗口内所有帧的平均 RMS，避免单帧抖动。累积器在 reset/generation 变化时清零。
    /// </summary>
    private void LogDoubleTalkDiagIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _lastDtDiagLogTick < 10_000) return;
        _lastDtDiagLogTick = now;
        if (_dtDiagFrameCount == 0) return;

        double micRms = Math.Sqrt(_micSumSq / _dtDiagFrameCount / FrameSize);
        double refRms = Math.Sqrt(_refSumSq / _dtDiagFrameCount / FrameSize);
        double outRms = Math.Sqrt(_outSumSq / _dtDiagFrameCount / FrameSize);

        double micDb = RmsToDb(micRms);
        double refDb = RmsToDb(refRms);
        double outDb = RmsToDb(outRms);
        double erleDb = micDb - outDb; // 正值=压制，越大越好
        bool dt = micRms > 0.00316 && refRms > 0.00316;   // -50dBFS 双讲阈值
        bool refActive = refRms > 0.001;                    // -60dBFS 参考活跃阈值

        Serilog.Log.Information(
            "AEC双讲诊断: MicRmsDb={MicDb:F1} RefRmsDb={RefDb:F1} OutRmsDb={OutDb:F1} ErleDb={Erle:F1} DtFlag={Dt} RefActive={RefActive} Frames={Frames}",
            micDb, refDb, outDb, erleDb, dt, refActive, _dtDiagFrameCount);

        _micSumSq = 0;
        _refSumSq = 0;
        _outSumSq = 0;
        _dtDiagFrameCount = 0;
    }

    private static double RmsToDb(double rms)
        => rms > 0 ? 20 * Math.Log10(rms) : -120.0;

    /// <summary>
    /// 每 10 秒记录一次被动相关性快照。该值只用于判断 AEC 参考是否能预测麦克风，
    /// 不会写入 stream delay、重置 AEC 或改动任何音频样本。
    /// </summary>
    private void LogDelayedCorrelationDiagIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _lastCorrelationDiagLogTick < 10_000) return;
        _lastCorrelationDiagLogTick = now;

        DelayedReferenceCorrelationSnapshot correlation = _delayedCorrelationAnalyzer.Analyze();
        AecDelaySnapshot delay = _delayStabilizer.Snapshot;
        Serilog.Log.Information(
            "AEC延迟相关诊断: Valid={Valid} BestLagMs={LagMs:F1} BestLagSamples={LagSamples} BestCorrelation={Correlation:F3} BestAbsoluteCorrelation={AbsoluteCorrelation:F3} RefRmsDb={RefDb:F1} MicRmsDb={MicDb:F1} Raw={Raw} Median={Median} Applied={Applied} Generation={Generation} Channels={Channels} AecEnabled={AecEnabled}",
            correlation.Valid,
            correlation.BestLagMs,
            correlation.BestLagSamples,
            correlation.BestCorrelation,
            correlation.BestAbsoluteCorrelation,
            correlation.ReferenceRmsDb,
            correlation.MicrophoneRmsDb,
            delay.RawDelayMs,
            delay.MedianDelayMs,
            delay.AppliedDelayMs,
            _referenceGeneration,
            ReferenceProvider?.ChannelCount ?? 0,
            EchoCancellationEnabled);
    }

    /// <summary>
    /// 累积一帧的近端/参考/AEC输出三路平方和，供 10s 窗口平均 RMS + ERLE 计算。
    /// 参考下混逻辑与 WebRtcAecProcessor.ProcessFrame 内部一致（多通道求平均）。
    /// mic 和 postAec 已是单声道 480 样本。
    /// </summary>
    private void CollectDoubleTalkDiagnostics(float[] mic, float[] referenceInterleaved, float[] postAec, int channels)
    {
        // 下混参考为单声道并更新双讲检测器（检测器需要单声道 float[480]）
        for (int i = 0; i < FrameSize; i++)
        {
            float m = mic[i];
            _micSumSq += m * m;

            float r = 0;
            for (int c = 0; c < channels; c++)
                r += referenceInterleaved[i * channels + c];
            r /= channels;
            _refMonoForDt[i] = r;
            _refSumSq += r * r;

            float o = postAec[i];
            _outSumSq += o * o;
        }
        _dtDiagFrameCount++;
        // 仅收集证据：传入的是与 WebRTC 完全相同算术平均下混的 reference，
        // 以及 AEC 前的麦克风帧；结果不反馈到任何处理控制路径。
        _delayedCorrelationAnalyzer.PushFrame(_refMonoForDt, mic);

        // 更新双讲检测器：用下混后的参考和麦克风单声道计算互相关。
        // 当前仅用于诊断；不得将它用于冻结或修改 delay。
        _doubleTalkDetector.Update(_refMonoForDt, mic);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _echoCanceller.Dispose();
        _denoiser.Dispose();
    }
}
