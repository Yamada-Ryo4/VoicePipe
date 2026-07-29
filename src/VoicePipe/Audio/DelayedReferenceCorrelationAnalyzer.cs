namespace VoicePipe.Audio;

/// <summary>
/// 被动分析送入 AEC 的参考与 AEC 前麦克风之间的延迟相关性。
/// 该类只保留音频历史并生成诊断快照，绝不参与 delay、AEC reset 或音频输出控制。
/// </summary>
internal readonly record struct DelayedReferenceCorrelationSnapshot(
    bool Valid,
    int BestLagSamples,
    double BestLagMs,
    float BestCorrelation,
    float BestAbsoluteCorrelation,
    double ReferenceRmsDb,
    double MicrophoneRmsDb)
{
    internal static DelayedReferenceCorrelationSnapshot Invalid => new(
        Valid: false,
        BestLagSamples: 0,
        BestLagMs: 0,
        BestCorrelation: 0f,
        BestAbsoluteCorrelation: 0f,
        ReferenceRmsDb: -120d,
        MicrophoneRmsDb: -120d);
}

internal sealed class DelayedReferenceCorrelationAnalyzer
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private const double MinimumRms = 0.001d; // -60 dBFS
    private const double MinimumCenteredEnergy = 1e-12d;

    private readonly int _maxLagSamples;
    private readonly int _historySamples;
    private readonly float[] _referenceHistory;
    private readonly float[] _microphoneHistory;
    private int _writePosition;
    private int _sampleCount;

    internal DelayedReferenceCorrelationAnalyzer(int maxLagSamples = AudioFormat.SampleRate / 2)
    {
        _maxLagSamples = Math.Max(0, maxLagSamples);
        _historySamples = _maxLagSamples + FrameSize;
        _referenceHistory = new float[_historySamples];
        _microphoneHistory = new float[_historySamples];
    }

    internal void PushFrame(float[] reference, float[] microphone)
    {
        if (reference.Length < FrameSize || microphone.Length < FrameSize)
            throw new ArgumentException("Correlation inputs must contain a complete 480-sample frame.");

        for (int i = 0; i < FrameSize; i++)
        {
            _referenceHistory[_writePosition] = reference[i];
            _microphoneHistory[_writePosition] = microphone[i];
            _writePosition = (_writePosition + 1) % _historySamples;
        }

        _sampleCount = Math.Min(_historySamples, _sampleCount + FrameSize);
    }

    internal DelayedReferenceCorrelationSnapshot Analyze()
    {
        if (_sampleCount < _historySamples)
            return DelayedReferenceCorrelationSnapshot.Invalid;

        CalculateLatestRms(out double referenceRms, out double microphoneRms);
        if (referenceRms < MinimumRms || microphoneRms < MinimumRms)
            return DelayedReferenceCorrelationSnapshot.Invalid;

        int bestLag = 0;
        float bestCorrelation = 0f;
        float bestAbsoluteCorrelation = -1f;
        for (int lag = 0; lag <= _maxLagSamples; lag += 48)
            ConsiderCandidate(lag, ref bestLag, ref bestCorrelation, ref bestAbsoluteCorrelation);

        int fineStart = Math.Max(0, bestLag - 48);
        int fineEnd = Math.Min(_maxLagSamples, bestLag + 48);
        for (int lag = fineStart; lag <= fineEnd; lag++)
            ConsiderCandidate(lag, ref bestLag, ref bestCorrelation, ref bestAbsoluteCorrelation);

        if (bestAbsoluteCorrelation < 0f)
            return DelayedReferenceCorrelationSnapshot.Invalid;

        return new DelayedReferenceCorrelationSnapshot(
            Valid: true,
            BestLagSamples: bestLag,
            BestLagMs: bestLag * 1000d / AudioFormat.SampleRate,
            BestCorrelation: bestCorrelation,
            BestAbsoluteCorrelation: bestAbsoluteCorrelation,
            ReferenceRmsDb: RmsToDb(referenceRms),
            MicrophoneRmsDb: RmsToDb(microphoneRms));
    }

    internal void Reset()
    {
        Array.Clear(_referenceHistory);
        Array.Clear(_microphoneHistory);
        _writePosition = 0;
        _sampleCount = 0;
    }

    private void ConsiderCandidate(
        int lag,
        ref int bestLag,
        ref float bestCorrelation,
        ref float bestAbsoluteCorrelation)
    {
        if (!TryCalculateCorrelation(lag, out float correlation))
            return;

        float absoluteCorrelation = MathF.Abs(correlation);
        if (absoluteCorrelation <= bestAbsoluteCorrelation)
            return;

        bestLag = lag;
        bestCorrelation = correlation;
        bestAbsoluteCorrelation = absoluteCorrelation;
    }

    private bool TryCalculateCorrelation(int lag, out float correlation)
    {
        int referenceStart = Wrap(_writePosition - lag - FrameSize);
        int microphoneStart = Wrap(_writePosition - FrameSize);
        double referenceMean = 0;
        double microphoneMean = 0;
        for (int i = 0; i < FrameSize; i++)
        {
            referenceMean += _referenceHistory[Wrap(referenceStart + i)];
            microphoneMean += _microphoneHistory[Wrap(microphoneStart + i)];
        }
        referenceMean /= FrameSize;
        microphoneMean /= FrameSize;

        double cross = 0;
        double referenceEnergy = 0;
        double microphoneEnergy = 0;
        for (int i = 0; i < FrameSize; i++)
        {
            double reference = _referenceHistory[Wrap(referenceStart + i)] - referenceMean;
            double microphone = _microphoneHistory[Wrap(microphoneStart + i)] - microphoneMean;
            cross += reference * microphone;
            referenceEnergy += reference * reference;
            microphoneEnergy += microphone * microphone;
        }

        if (referenceEnergy < MinimumCenteredEnergy || microphoneEnergy < MinimumCenteredEnergy)
        {
            correlation = 0f;
            return false;
        }

        correlation = (float)(cross / Math.Sqrt(referenceEnergy * microphoneEnergy));
        return float.IsFinite(correlation);
    }

    private void CalculateLatestRms(out double referenceRms, out double microphoneRms)
    {
        int start = Wrap(_writePosition - FrameSize);
        double referenceSumSq = 0;
        double microphoneSumSq = 0;
        for (int i = 0; i < FrameSize; i++)
        {
            double reference = _referenceHistory[Wrap(start + i)];
            double microphone = _microphoneHistory[Wrap(start + i)];
            referenceSumSq += reference * reference;
            microphoneSumSq += microphone * microphone;
        }

        referenceRms = Math.Sqrt(referenceSumSq / FrameSize);
        microphoneRms = Math.Sqrt(microphoneSumSq / FrameSize);
    }

    private int Wrap(int index)
    {
        index %= _historySamples;
        return index < 0 ? index + _historySamples : index;
    }

    private static double RmsToDb(double rms)
        => rms > 0 ? 20d * Math.Log10(rms) : -120d;
}
