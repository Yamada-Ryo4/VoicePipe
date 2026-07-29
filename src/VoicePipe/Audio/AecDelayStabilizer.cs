namespace VoicePipe.Audio;

/// <summary>
/// Delay 应用模式：
/// - ObserveOnlyRaw：Phase A 诊断模式，仍把 raw QPC delay 直接交给 AEC3，听感行为不变。
/// - Stabilized：旧生产模式，只把稳定后的 median/slew delay 交给 AEC3。
/// - NativeAuto：记录 QPC delay 供诊断，但不向 AEC3 注入 external stream delay，
///   让 desktop AEC3 的内部 estimator 自己对齐 render/capture。
/// </summary>
internal enum AecDelayMode
{
    ObserveOnlyRaw,
    Stabilized,
    NativeAuto
}

internal readonly record struct AecDelaySnapshot(
    int? RawDelayMs,
    int? MedianDelayMs,
    int? AppliedDelayMs,
    int ValidSamples,
    long InvalidSamples);

/// <summary>
/// QPC stream-delay 稳定器：把逐帧抖动的 raw delay（mic frame first-sample QPC -
/// reference frame first-sample QPC）稳定为 AEC3 可靠的 stream_delay_ms。
///
/// 算法：
/// - 101-sample 滚动窗口（约 1 秒），求中位数。
/// - 首次至少 7 个有效样本后才应用中位数（bootstrap）。
/// - 之后每 10 帧（约 100ms）重算一次中位数。
/// - 新中位数与 Applied 相差不超过 2ms：每次最多移动 1ms（小变化 slew）。
/// - 大于 2ms 的变化：要求 5 次连续中位数方向一致且目标相近，然后每次最多移动 5ms（大变化 slew）。
/// - 单个离群值不能移动 Applied。
/// - timestamp invalidation：清候选窗口和 median，保留 Applied；重新收集 7 个样本后继续。
/// - source generation/discontinuity：清全部状态（Reset）。
///
/// 性能：仅使用两个预分配的 101 元素数组，Observe() 中无堆分配。
/// </summary>
internal sealed class AecDelayStabilizer
{
    internal const int Capacity = 101;
    internal const int BootstrapSamples = 7;
    internal const int UpdateIntervalSamples = 10;
    internal const int LargeConfirmations = 5;
    private const int SmallChangeThresholdMs = 2;
    private const int LargeTargetToleranceMs = 3;
    private const int SmallSlewMs = 1;
    private const int LargeSlewMs = 5;

    private readonly int[] _samples = new int[Capacity];
    private readonly int[] _scratch = new int[Capacity];
    private int _writeIndex;
    private int _sampleCount;
    private int _samplesSinceEvaluation;
    private int? _raw;
    private int? _median;
    private int? _applied;
    private long _invalidSamples;
    private int _largeDirection;
    private int _largeTarget;
    private int _largeConfirmationCount;
    private bool _largeConfirmed;

    internal AecDelaySnapshot Snapshot => new(
        _raw, _median, _applied, _sampleCount, _invalidSamples);

    /// <summary>
    /// 观察一个 raw delay 样本。返回 true 表示 Applied 已首次建立或本次发生变化，
    /// 调用方应在此时把新的 Applied 写入 AEC3。
    /// </summary>
    internal bool Observe(int rawDelayMs, out int appliedDelayMs)
    {
        appliedDelayMs = _applied.GetValueOrDefault();
        if (rawDelayMs is < 0 or > 500)
        {
            InvalidateTiming();
            return false;
        }

        _raw = rawDelayMs;
        _samples[_writeIndex] = rawDelayMs;
        _writeIndex = (_writeIndex + 1) % Capacity;
        _sampleCount = Math.Min(_sampleCount + 1, Capacity);
        _samplesSinceEvaluation++;

        bool bootstrap = !_median.HasValue && _sampleCount >= BootstrapSamples;
        if (!bootstrap && _samplesSinceEvaluation < UpdateIntervalSamples)
            return false;

        _samplesSinceEvaluation = 0;
        int median = CalculateMedian();
        _median = median;

        if (!_applied.HasValue)
        {
            _applied = median;
            ResetLargeCandidate();
            appliedDelayMs = median;
            return true;
        }

        int diff = median - _applied.Value;
        if (diff == 0)
        {
            ResetLargeCandidate();
            return false;
        }

        if (Math.Abs(diff) <= SmallChangeThresholdMs)
        {
            _applied += Math.Sign(diff) * Math.Min(SmallSlewMs, Math.Abs(diff));
            ResetLargeCandidate();
            appliedDelayMs = _applied.Value;
            return true;
        }

        // 大变化路径
        int direction = Math.Sign(diff);
        // 已确认的大变化方向反转时，需要重新积累确认
        if (_largeConfirmed && direction != _largeDirection)
            ResetLargeCandidate();

        if (!_largeConfirmed)
        {
            if (_largeDirection == direction && Math.Abs(median - _largeTarget) <= LargeTargetToleranceMs)
            {
                _largeConfirmationCount++;
            }
            else
            {
                _largeDirection = direction;
                _largeTarget = median;
                _largeConfirmationCount = 1;
            }

            if (_largeConfirmationCount < LargeConfirmations)
                return false;
            _largeConfirmed = true;
        }

        _applied += direction * Math.Min(LargeSlewMs, Math.Abs(diff));
        appliedDelayMs = _applied.Value;
        return true;
    }

    /// <summary>
    /// 单次 timestamp error：清候选窗口和 median，保留最近 Applied。
    /// WebRTC 内已应用的 delay 保持不变，直到重新收集 7 个可靠样本后才继续更新。
    /// </summary>
    internal void InvalidateTiming()
    {
        _invalidSamples++;
        ClearCandidateHistory(preserveApplied: true);
    }

    /// <summary>
    /// source generation/discontinuity：清全部状态，包括 Applied。
    /// AEC3 Reset 后从 profile 默认 delay 重新 bootstrap。
    /// </summary>
    internal void Reset()
    {
        _raw = null;
        _median = null;
        _applied = null;
        _invalidSamples = 0;
        ClearCandidateHistory(preserveApplied: false);
    }

    private int CalculateMedian()
    {
        Array.Copy(_samples, _scratch, _sampleCount);
        Array.Sort(_scratch, 0, _sampleCount);
        return _scratch[_sampleCount / 2];
    }

    private void ClearCandidateHistory(bool preserveApplied)
    {
        _writeIndex = 0;
        _sampleCount = 0;
        _samplesSinceEvaluation = 0;
        _raw = null;
        _median = null;
        if (!preserveApplied) _applied = null;
        ResetLargeCandidate();
    }

    private void ResetLargeCandidate()
    {
        _largeDirection = 0;
        _largeTarget = 0;
        _largeConfirmationCount = 0;
        _largeConfirmed = false;
    }
}
