namespace VoicePipe.Audio;

/// <summary>
/// 基于 normalized cross-correlation 的 render-to-microphone 延迟估计器。
///
/// 用途：估计参考信号（扬声器播放）到达麦克风成为回声的真实样本延迟。
/// 与 <c>webrtc_apm_set_stream_delay_ms</c> 配合：把估计延迟告诉 AEC3，
/// 让 AEC3 内部自适应滤波器在正确的时间窗内对齐参考与麦克风。
///
/// 算法：
///   - 维护参考环形历史缓冲（覆盖 maxDelaySamples）
///   - 每次估计时，对麦克风帧与参考历史的每个候选延迟位置计算 normalized cross-correlation
///   - 取相关系数最大的位置作为估计延迟
///   - 麦克风或参考静音时返回 0（表示无法估计）
///
/// 性能：在音频线程外的低频定时器上调用（默认每秒一次），不在逐帧路径运行。
/// 复杂度 O(maxDelaySamples × frameSize)，100ms 窗口 × 480 样本 ≈ 230K 乘加，<1ms。
/// </summary>
internal sealed class CrossCorrelationDelayEstimator
{
    private readonly int _maxDelay;
    private readonly float[] _refHistory;
    private int _refWritePos;
    private readonly float[] _micLatest;
    private bool _hasRefHistory;
    private bool _hasMic;

    internal CrossCorrelationDelayEstimator(int maxDelaySamples)
    {
        _maxDelay = Math.Max(maxDelaySamples, MicrophoneFrameProcessor.FrameSize);
        _refHistory = new float[_maxDelay];
        _micLatest = new float[MicrophoneFrameProcessor.FrameSize];
    }

    internal void Reset()
    {
        Array.Clear(_refHistory);
        Array.Clear(_micLatest);
        _refWritePos = 0;
        _hasRefHistory = false;
        _hasMic = false;
        LastCorrelation = 0f;
    }

    internal void PushReference(float[] frame)
    {
        int frameSize = MicrophoneFrameProcessor.FrameSize;
        if (frame.Length < frameSize) return;
        for (int i = 0; i < frameSize; i++)
        {
            _refHistory[_refWritePos] = frame[i];
            _refWritePos = (_refWritePos + 1) % _maxDelay;
        }
        _hasRefHistory = true;
    }

    internal void PushMicrophone(float[] frame)
    {
        int frameSize = MicrophoneFrameProcessor.FrameSize;
        if (frame.Length < frameSize) return;
        Array.Copy(frame, _micLatest, frameSize);
        _hasMic = true;
    }

    /// <summary>
    /// 估计麦克风当前帧相对于参考历史的延迟（样本数）。
    /// 返回 0 表示无法估计（静音或历史不足）。
    /// </summary>
    internal int EstimateDelaySamples()
    {
        int frameSize = MicrophoneFrameProcessor.FrameSize;
        if (!_hasRefHistory || !_hasMic) return 0;

        // 麦克风能量
        float micEnergy = 0f;
        for (int i = 0; i < frameSize; i++) micEnergy += _micLatest[i] * _micLatest[i];
        if (micEnergy < 1e-8f) return 0; // 麦克风静音

        float bestCorr = 0f;
        int bestDelay = 0;

        // 对每个候选延迟 D：从参考历史中读取 [writePos - D - frameSize, writePos - D) 这段，
        // 计算它与麦克风帧的 normalized cross-correlation。
        // normalized = sum(ref[i]*mic[i]) / sqrt(sum(ref[i]^2) * sum(mic[i]^2))
        // 对每个候选延迟 D：从参考历史中读取以 (_refWritePos - D) 结束的 frameSize 个样本，
        // 即最近 D 样本之前的那一帧参考。delay=frameSize 表示正好前一帧参考。
        for (int delay = MicrophoneFrameProcessor.FrameSize; delay <= _maxDelay - MicrophoneFrameProcessor.FrameSize; delay += 48)
        {
            // 参考区间 [endIdx - frameSize, endIdx)，endIdx = _refWritePos - delay
            int endIdx = (_refWritePos - delay + _maxDelay * 2) % _maxDelay;
            int startIdx = (endIdx - MicrophoneFrameProcessor.FrameSize + _maxDelay * 2) % _maxDelay;

            float refEnergy = 0f;
            float crossCorr = 0f;
            for (int i = 0; i < frameSize; i++)
            {
                float refSample = _refHistory[(startIdx + i) % _maxDelay];
                crossCorr += refSample * _micLatest[i];
                refEnergy += refSample * refSample;
            }

            if (refEnergy < 1e-8f) continue;

            float normalizedCorr = crossCorr / MathF.Sqrt(refEnergy * micEnergy);
            if (normalizedCorr > bestCorr)
            {
                bestCorr = normalizedCorr;
                bestDelay = delay;
            }
        }

        // 相关系数太低 -> 不可信，返回 0
        if (bestCorr < 0.3f)
        {
            LastCorrelation = bestCorr;
            return 0;
        }

        LastCorrelation = bestCorr;
        return bestDelay;
    }

    /// <summary>最近一次估计的归一化互相关系数 [0,1]，可用于双讲检测。</summary>
    internal float LastCorrelation { get; private set; }

    /// <summary>带相关系数输出的估计，供双讲检测使用。</summary>
    internal int EstimateDelaySamplesWithCorrelation(out float correlation)
    {
        int delay = EstimateDelaySamples();
        correlation = LastCorrelation;
        return delay;
    }
}
