namespace VoicePipe.Audio;

/// <summary>
/// 基于 render-capture 互相关度的双讲检测器。
///
/// 原理：AEC3 的非线性处理（NLP）在压回声的同时可能误压近端人声（吞字）。
/// 旧方案用"AEC3 输出比原始麦克风低很多就补偿"做保护，但它无法区分
/// "正确消掉了大量回声"和"误伤了人声"，会把残余回声重新放大。
///
/// 本检测器用参考-麦克风的归一化互相关来判断：
///   - 高相干（≈1）：麦克风内容主要是参考的回声 -> 远端单讲 -> 不需要保护
///   - 低相干（<阈值）且麦克风有能量：麦克风有与参考不相关的成分 -> 可能是近端人声 -> 需要保护
///   - 参考静音但麦克风有能量：纯近端 -> 需要保护
///   - 全静音：不需要保护
///
/// 输出 DoubleTalkProbability [0,1]：1 表示高概率双讲，需要保护人声。
/// 用 EMA 平滑避免逐帧抖动。
/// </summary>
internal sealed class DoubleTalkDetector
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize; // 480
    private const float CoherenceThreshold = 0.7f; // 相干性低于此值且有能量 -> 疑似双讲
    private const float EnergyFloor = 1e-6f;
    private const float Smoothing = 0.7f; // EMA 平滑系数，越大越平滑

    private float _smoothedProbability;
    private float _refEnergyEma = 1e-6f;
    private float _micEnergyEma = 1e-6f;

    internal float DoubleTalkProbability => _smoothedProbability;

    internal void Update(float[] reference, float[] microphone)
    {
        if (reference.Length < FrameSize || microphone.Length < FrameSize) return;

        // 计算参考和麦克风的能量
        float refEnergy = 0f, micEnergy = 0f;
        for (int i = 0; i < FrameSize; i++)
        {
            refEnergy += reference[i] * reference[i];
            micEnergy += microphone[i] * microphone[i];
        }

        _refEnergyEma = _refEnergyEma * 0.9f + refEnergy * 0.1f;
        _micEnergyEma = _micEnergyEma * 0.9f + micEnergy * 0.1f;

        // 全静音 -> 不需要保护
        if (refEnergy < EnergyFloor && micEnergy < EnergyFloor)
        {
            _smoothedProbability = _smoothedProbability * Smoothing;
            return;
        }

        // 参考静音但麦克风有声音 -> 纯近端语音 -> 高双讲概率（需要保护）
        if (refEnergy < EnergyFloor && micEnergy > EnergyFloor)
        {
            _smoothedProbability = _smoothedProbability * Smoothing + 1f * (1f - Smoothing);
            return;
        }

        // 麦克风静音但参考有声音 -> 纯远端 -> 低双讲概率
        if (micEnergy < EnergyFloor)
        {
            _smoothedProbability = _smoothedProbability * Smoothing;
            return;
        }

        // 两端都有能量：计算归一化互相关
        float crossCorr = 0f;
        for (int i = 0; i < FrameSize; i++)
            crossCorr += reference[i] * microphone[i];

        float denom = MathF.Sqrt(refEnergy * micEnergy);
        float coherence = denom > EnergyFloor ? crossCorr / denom : 0f;

        // 相干性高 -> 麦克风主要是回声 -> 低双讲概率
        // 相干性低 -> 麦克风有不相关成分（近端语音）-> 高双讲概率
        float rawProbability;
        if (coherence >= CoherenceThreshold)
        {
            // 线性映射：coherence 1.0 -> prob 0, coherence 0.5 -> prob 0
            rawProbability = 0f;
        }
        else
        {
            // 线性映射：coherence 0.5 -> prob 0, coherence 0.0 -> prob 1
            rawProbability = (CoherenceThreshold - coherence) / CoherenceThreshold;
        }

        rawProbability = Math.Clamp(rawProbability, 0f, 1f);
        _smoothedProbability = Math.Clamp(
            _smoothedProbability * Smoothing + rawProbability * (1f - Smoothing),
            0f,
            1f);
    }

    internal void Reset()
    {
        _smoothedProbability = 0f;
        _refEnergyEma = 1e-6f;
        _micEnergyEma = 1e-6f;
    }
}
