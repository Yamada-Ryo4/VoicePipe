using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class CrossCorrelationDelayEstimatorTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize; // 480

    /// <summary>
    /// 麦克风 = 参考延迟 D 样本后 × 0.5 增益。
    /// 估计器应能找到接近 D 的延迟。
    /// </summary>
    [Theory]
    [InlineData(48)]    // 1ms
    [InlineData(480)]   // 10ms
    [InlineData(2400)]  // 50ms
    public void EstimateDelay_FindsEchoOffset(int delaySamples)
    {
        var random = new Random(0xAEC);
        var reference = new float[FrameSize];
        var microphone = new float[FrameSize];
        var estimator = new CrossCorrelationDelayEstimator(maxDelaySamples: 4800);

        // 用足够长的线性缓冲存放参考历史，模拟"麦克风听到 D 样本前的扬声器声"。
        var refLinear = new float[delaySamples + FrameSize];
        for (int frame = 0; frame < 200; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                float val = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
                reference[i] = val;

                // 维护线性历史：整体左移，新样本追加到末尾
                Array.Copy(refLinear, 1, refLinear, 0, refLinear.Length - 1);
                refLinear[refLinear.Length - 1] = val;

                // 麦克风 = delaySamples 之前的参考样本 × 0.5
                microphone[i] = refLinear[refLinear.Length - 1 - delaySamples] * 0.5f;
            }
            estimator.PushMicrophone(microphone);
            estimator.PushReference(reference);
        }

        int estimated = estimator.EstimateDelaySamples();

        // 允许 ±96 样本（2ms）误差，覆盖步长 48 + 环形索引舍入
        Assert.InRange(estimated, delaySamples - 96, delaySamples + 96);
    }

    [Fact]
    public void EstimateDelay_ReturnsZeroWhenMicrophoneIsSilent()
    {
        var estimator = new CrossCorrelationDelayEstimator(maxDelaySamples: 4800);
        var reference = new float[FrameSize];
        var silent = new float[FrameSize];

        var random = new Random(0);
        for (int frame = 0; frame < 50; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
                reference[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
            estimator.PushMicrophone(silent);
            estimator.PushReference(reference);
        }

        int estimated = estimator.EstimateDelaySamples();
        Assert.Equal(0, estimated);
    }

    [Fact]
    public void EstimateDelay_ReturnsZeroWhenReferenceIsSilent()
    {
        var estimator = new CrossCorrelationDelayEstimator(maxDelaySamples: 4800);
        var silent = new float[FrameSize];
        var microphone = new float[FrameSize];

        var random = new Random(0);
        for (int frame = 0; frame < 50; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
                microphone[i] = ((float)random.NextDouble() * 2f - 1f) * 0.3f;
            estimator.PushMicrophone(microphone);
            estimator.PushReference(silent);
        }

        int estimated = estimator.EstimateDelaySamples();
        Assert.Equal(0, estimated);
    }
}
