using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class RenderReferenceCausalityTests
{
    [Fact]
    public void FirstFullFrame_IsImmediatelyReadableWithoutHistoricalAge()
    {
        var channel = new RenderReferenceChannel("render", "render");
        var input = Enumerable.Range(0, MicrophoneFrameProcessor.FrameSize).Select(i => (float)i).ToArray();
        var output = new float[MicrophoneFrameProcessor.FrameSize];

        channel.Write(input, input.Length);

        var result = channel.ReadFrameDetailed(output, 0, output.Length, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Ready, result.Status);
        Assert.Equal(0, channel.BufferedSamples);
        Assert.Equal(input, output);
    }

    [Fact]
    public void StereoAntiPhase_IsRetainedInInterleavedFifo()
    {
        var channel = new RenderReferenceChannel("render", "render", channelCount: 2);
        var input = new float[MicrophoneFrameProcessor.FrameSize * 2];
        for (int frame = 0; frame < MicrophoneFrameProcessor.FrameSize; frame++)
        {
            input[frame * 2] = 0.75f;
            input[frame * 2 + 1] = -0.75f;
        }
        var output = new float[input.Length];

        channel.WriteInterleaved(input, input.Length, 2);

        Assert.True(channel.ReadInterleavedFrame(output, 0, MicrophoneFrameProcessor.FrameSize).IsReady);
        for (int frame = 0; frame < MicrophoneFrameProcessor.FrameSize; frame++)
        {
            Assert.Equal(0.75f, output[frame * 2]);
            Assert.Equal(-0.75f, output[frame * 2 + 1]);
        }
    }

    [Fact]
    public void ReliableTimestampGap_DiscardsOldTailAndSignalsNewEpoch()
    {
        var channel = new RenderReferenceChannel("render", "render");
        channel.Write(Enumerable.Repeat(0.1f, MicrophoneFrameProcessor.FrameSize).ToArray(), MicrophoneFrameProcessor.FrameSize,
            0, 10_000_000, timestampReliable: true);
        channel.Write(Enumerable.Repeat(0.9f, MicrophoneFrameProcessor.FrameSize).ToArray(), MicrophoneFrameProcessor.FrameSize,
            10_000, 30_000_000, timestampReliable: true);
        var output = new float[MicrophoneFrameProcessor.FrameSize];

        Assert.Equal(RenderReferenceReadStatus.Discontinuity, channel.ReadFrameDetailed(output, 0, output.Length, 0, 1).Status);
        Assert.True(channel.ReadFrameDetailed(output, 0, output.Length, 0, 1).IsReady);
        Assert.All(output, sample => Assert.Equal(0.9f, sample));
    }

    [Fact]
    public void LateButContiguousPacket_DoesNotDiscardTail()
    {
        var channel = new RenderReferenceChannel("render", "render");
        var first = Enumerable.Repeat(0.1f, MicrophoneFrameProcessor.FrameSize).ToArray();
        var second = Enumerable.Repeat(0.9f, MicrophoneFrameProcessor.FrameSize).ToArray();
        channel.Write(first, first.Length, 0, 10_000_000, timestampReliable: true);
        // Arrival wall-clock is irrelevant: timestamp/device sequence is continuous.
        channel.Write(second, second.Length, 480, 10_100_000, timestampReliable: true);
        var output = new float[MicrophoneFrameProcessor.FrameSize];

        Assert.True(channel.ReadFrameDetailed(output, 0, output.Length, 0, 1).IsReady);
        Assert.All(output, sample => Assert.Equal(0.1f, sample));
    }
}
