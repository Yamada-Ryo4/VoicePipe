using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class RenderReferenceChannelDriftTests
{
    [Fact]
    public void BalancedFifo_ConsumesExactlyActualFrameCount()
    {
        var channel = new RenderReferenceChannel("id", "render");
        var input = Enumerable.Range(0, MicrophoneFrameProcessor.FrameSize * 2).Select(i => (float)i).ToArray();
        var output = new float[MicrophoneFrameProcessor.FrameSize];
        channel.Write(input, input.Length);

        var read = channel.ReadFrameDetailed(output, 0, output.Length, 0, 1);

        Assert.True(read.IsReady);
        Assert.Equal(MicrophoneFrameProcessor.FrameSize, read.SourceSamples);
        Assert.Equal(MicrophoneFrameProcessor.FrameSize, channel.BufferedSamples);
        Assert.Equal(0, channel.DriftDroppedSamples);
        Assert.Equal(0, channel.DriftRepeatedSamples);
    }
}
