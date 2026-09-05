using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class DoubleTalkDetectorTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize; // 480

    [Fact]
    public void FarEndOnly_LowDoubleTalkProbability()
    {
        var detector = new DoubleTalkDetector();
        var random = new Random(0xAEC);
        var reference = new float[FrameSize];
        var microphone = new float[FrameSize];

        // 远端单讲：麦克风 = 参考 × 0.5（纯回声，无近端语音）
        for (int frame = 0; frame < 100; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
                microphone[i] = reference[i] * 0.5f;
            }
            detector.Update(reference, microphone);
        }

        // 纯回声：高相干 -> 低双讲概率
        Assert.True(detector.DoubleTalkProbability < 0.3f,
            $"Expected low double-talk probability for far-end only, got {detector.DoubleTalkProbability:F2}");
    }

    [Fact]
    public void NearEndOnly_HighDoubleTalkProbability()
    {
        var detector = new DoubleTalkDetector();
        var random = new Random(0xAEC);
        var reference = new float[FrameSize];
        var microphone = new float[FrameSize];

        // 近端单讲：参考静音，麦克风有语音
        for (int frame = 0; frame < 100; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                reference[i] = 0f;
                microphone[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
            }
            detector.Update(reference, microphone);
        }

        // 近端有语音但参考静音 -> 高双讲概率（需要保护人声）
        Assert.True(detector.DoubleTalkProbability > 0.7f,
            $"Expected high double-talk probability for near-end only, got {detector.DoubleTalkProbability:F2}");
    }

    [Fact]
    public void DoubleTalk_HighDoubleTalkProbability()
    {
        var detector = new DoubleTalkDetector();
        var random = new Random(0xAEC);
        var reference = new float[FrameSize];
        var microphone = new float[FrameSize];
        var nearEnd = new float[FrameSize];

        // 先让检测器适应远端单讲 50 帧
        for (int frame = 0; frame < 50; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
                microphone[i] = reference[i] * 0.5f;
            }
            detector.Update(reference, microphone);
        }

        // 双讲：麦克风 = 回声 + 近端语音（与参考不相关）
        for (int frame = 0; frame < 50; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
                nearEnd[i] = ((float)random.NextDouble() * 2f - 1f) * 0.4f; // 近端语音
                microphone[i] = reference[i] * 0.5f + nearEnd[i];
            }
            detector.Update(reference, microphone);
        }

        // 双讲：参考和麦克风相干性下降 -> 高双讲概率
        Assert.True(detector.DoubleTalkProbability > 0.4f,
            $"Expected high double-talk probability during double-talk, got {detector.DoubleTalkProbability:F2}");
    }

    [Fact]
    public void NegativeCorrelation_ProbabilityRemainsWithinUnitInterval()
    {
        var detector = new DoubleTalkDetector();
        var random = new Random(0xAEC);
        var reference = new float[FrameSize];
        var microphone = new float[FrameSize];

        for (int frame = 0; frame < 100; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
                microphone[i] = -reference[i] * 0.5f;
            }
            detector.Update(reference, microphone);
        }

        Assert.InRange(detector.DoubleTalkProbability, 0f, 1f);
    }

    [Fact]
    public void Silence_LowDoubleTalkProbability()
    {
        var detector = new DoubleTalkDetector();
        var silent = new float[FrameSize];

        for (int frame = 0; frame < 50; frame++)
            detector.Update(silent, silent);

        // 全静音 -> 不需要保护
        Assert.True(detector.DoubleTalkProbability < 0.3f,
            $"Expected low double-talk probability during silence, got {detector.DoubleTalkProbability:F2}");
    }
}
