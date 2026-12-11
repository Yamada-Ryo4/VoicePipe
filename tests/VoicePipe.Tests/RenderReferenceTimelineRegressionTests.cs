using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class RenderReferenceTimelineRegressionTests
{
    [Fact]
    public void ReadHeadUsesPacketStartWithoutAddingPacketDurationBias()
    {
        var channel = new RenderReferenceChannel("test", "test");
        channel.Write(new float[960], 960, 5000, 50_000_000, true);
        var output = new float[480];
        Assert.True(channel.ReadFrame(output, 0, 480, 0, 1));
        Assert.True(channel.TryGetLastReadFrameTiming(out var first));
        Assert.Equal(5000UL, first.DevicePosition);
        Assert.Equal(50_000_000UL, first.QpcPosition100Ns);
        Assert.True(channel.ReadFrame(output, 0, 480, 0, 1));
        Assert.True(channel.TryGetLastReadFrameTiming(out var second));
        Assert.Equal(5480UL, second.DevicePosition);
        Assert.Equal(50_100_000UL, second.QpcPosition100Ns);
    }

    [Fact]
    public void OversizedWriteRetainsNewestWindowAndItsCorrectTimestamp()
    {
        var channel = new RenderReferenceChannel("test", "test", capacitySamples: 960);
        float[] input = Enumerable.Range(0, 1440).Select(i => (float)i).ToArray();
        channel.Write(input, input.Length, 5000, 50_000_000, true);
        var output = new float[480];
        var discontinuous = channel.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, discontinuous.Status);
        Assert.True(discontinuous.IsReady);
        Assert.Equal(480f, output[0]);
        Assert.Equal(959f, output[^1]);
        Assert.True(channel.TryGetLastReadFrameTiming(out var timing));
        Assert.Equal(5480UL, timing.DevicePosition);
        Assert.Equal(50_100_000UL, timing.QpcPosition100Ns);
        Assert.Equal(480, channel.OverrunSamples);
    }

    [Fact]
    public void SmallDevicePositionGapDiscardsStaleTailEvenWithoutDriverFlag()
    {
        var channel = new RenderReferenceChannel("test", "test");
        channel.Write(Enumerable.Repeat(.1f, 200).ToArray(), 200, 1000, 50_000_000, true);
        channel.Write(Enumerable.Repeat(.9f, 480).ToArray(), 480, 1296, 50_061_667, true);
        var output = new float[480];
        var discontinuous = channel.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, discontinuous.Status);
        Assert.True(discontinuous.IsReady);
        Assert.All(output, x => Assert.Equal(.9f, x));
    }

    [Fact]
    public void LargeDevicePositionGapStillClearsQueuedTail()
    {
        var channel = new RenderReferenceChannel("test", "test");
        channel.Write(Enumerable.Repeat(.1f, 480).ToArray(), 480, 1000, 50_000_000, true);
        channel.Write(Enumerable.Repeat(.9f, 480).ToArray(), 480, 2000, 50_100_000, true);
        var output = new float[480];

        var discontinuous = channel.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, discontinuous.Status);
        Assert.True(discontinuous.IsReady);
        Assert.All(output, sample => Assert.Equal(.9f, sample));
    }

}
