using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class DelayedReferenceCorrelationAnalyzerTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private const int MaxLagSamples = AudioFormat.SampleRate / 2;

    [Fact]
    public void Analyze_FindsPositiveDelayedEcho()
    {
        const int lagSamples = 5_760; // 120 ms at 48 kHz
        (float[] reference, float[] microphone) = CreateDelayedSignals(
            lagSamples, gain: 0.55f, polarity: 1f, dcOffset: 0f);

        DelayedReferenceCorrelationSnapshot snapshot = Analyze(reference, microphone);

        Assert.True(snapshot.Valid);
        Assert.InRange(snapshot.BestLagSamples, lagSamples - 1, lagSamples + 1);
        Assert.InRange(snapshot.BestLagMs, 119.9, 120.1);
        Assert.True(snapshot.BestCorrelation > 0.98f);
        Assert.True(snapshot.BestAbsoluteCorrelation > 0.98f);
    }

    [Fact]
    public void Analyze_FindsInvertedDelayedEchoByAbsoluteCorrelation()
    {
        const int lagSamples = 3_504; // 73 ms at 48 kHz
        (float[] reference, float[] microphone) = CreateDelayedSignals(
            lagSamples, gain: 0.4f, polarity: -1f, dcOffset: 0f);

        DelayedReferenceCorrelationSnapshot snapshot = Analyze(reference, microphone);

        Assert.True(snapshot.Valid);
        Assert.InRange(snapshot.BestLagSamples, lagSamples - 1, lagSamples + 1);
        Assert.True(snapshot.BestCorrelation < -0.98f);
        Assert.True(snapshot.BestAbsoluteCorrelation > 0.98f);
    }

    [Fact]
    public void Analyze_RemovesDcOffsetBeforeCorrelating()
    {
        const int lagSamples = 4_800; // 100 ms
        (float[] reference, float[] microphone) = CreateDelayedSignals(
            lagSamples, gain: 0.5f, polarity: 1f, dcOffset: 0.25f);

        DelayedReferenceCorrelationSnapshot snapshot = Analyze(reference, microphone);

        Assert.True(snapshot.Valid);
        Assert.InRange(snapshot.BestLagSamples, lagSamples - 1, lagSamples + 1);
        Assert.True(snapshot.BestAbsoluteCorrelation > 0.98f);
    }

    [Fact]
    public void Analyze_ReportsLowCorrelationForUnrelatedSignals()
    {
        float[] reference = CreateNoise(new Random(0xAEC1), MaxLagSamples + FrameSize * 16);
        float[] microphone = CreateNoise(new Random(0xAEC2), MaxLagSamples + FrameSize * 16);

        DelayedReferenceCorrelationSnapshot snapshot = Analyze(reference, microphone);

        Assert.True(snapshot.Valid);
        Assert.True(snapshot.BestAbsoluteCorrelation < 0.2f);
    }

    [Fact]
    public void Analyze_IsInvalidBeforeHistoryIsFullOrWhenSignalIsSilent()
    {
        var analyzer = new DelayedReferenceCorrelationAnalyzer(MaxLagSamples);
        float[] active = CreateNoise(new Random(1), FrameSize);
        var silent = new float[FrameSize];

        analyzer.PushFrame(active, active);
        Assert.False(analyzer.Analyze().Valid);

        for (int i = 0; i < 55; i++) analyzer.PushFrame(silent, silent);
        Assert.False(analyzer.Analyze().Valid);
    }

    private static DelayedReferenceCorrelationSnapshot Analyze(float[] reference, float[] microphone)
    {
        var analyzer = new DelayedReferenceCorrelationAnalyzer(MaxLagSamples);
        for (int offset = 0; offset < reference.Length; offset += FrameSize)
        {
            analyzer.PushFrame(
                reference.AsSpan(offset, FrameSize).ToArray(),
                microphone.AsSpan(offset, FrameSize).ToArray());
        }
        return analyzer.Analyze();
    }

    private static (float[] Reference, float[] Microphone) CreateDelayedSignals(
        int lagSamples,
        float gain,
        float polarity,
        float dcOffset)
    {
        int length = MaxLagSamples + FrameSize * 16;
        var random = new Random(0xAEC3);
        var reference = new float[length];
        var microphone = new float[length];
        for (int i = 0; i < length; i++)
        {
            reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f + 0.05f;
            if (i >= lagSamples)
                microphone[i] = reference[i - lagSamples] * gain * polarity + dcOffset;
        }
        return (reference, microphone);
    }

    private static float[] CreateNoise(Random random, int length)
    {
        var result = new float[length];
        for (int i = 0; i < result.Length; i++)
            result[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
        return result;
    }
}
