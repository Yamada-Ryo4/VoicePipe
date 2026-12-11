using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class RenderReferenceChannelTests
{
    [Fact]
    public void Startup_WaitsForExactlyOneFullFrame()
    {
        var channel = new RenderReferenceChannel("id", "render");
        var output = new float[480];
        channel.Write(new float[479], 479);
        Assert.Equal(RenderReferenceReadStatus.StartupBuffering, channel.ReadFrameDetailed(output, 0, 480, 0, 1).Status);
        channel.Write(new float[1], 1);
        Assert.True(channel.ReadFrameDetailed(output, 0, 480, 0, 1).IsReady);
        Assert.Equal(0, channel.BufferedSamples);
    }

    [Fact]
    public void FullFrameRead_PreservesSampleOrderAndActualFrameCount()
    {
        var channel = new RenderReferenceChannel("id", "render");
        var input = Enumerable.Range(0, 960).Select(x => (float)x).ToArray();
        var output = new float[480];
        channel.Write(input, input.Length);
        var result = channel.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.True(result.IsReady);
        Assert.Equal(480, result.SourceSamples);
        Assert.Equal(480, channel.BufferedSamples);
        Assert.Equal(input.Take(480), output);
    }

    [Fact]
    public void Underflow_DoesNotConsumePartialTailAndRecoversOnNextFullFrame()
    {
        var channel = new RenderReferenceChannel("id", "render");
        channel.Write(new float[480], 480);
        var output = new float[480];
        Assert.True(channel.ReadFrameDetailed(output, 0, 480, 0, 1).IsReady);
        Assert.Equal(RenderReferenceReadStatus.Rebuffering, channel.ReadFrameDetailed(output, 0, 480, 0, 1).Status);
        channel.Write(Enumerable.Repeat(.5f, 480).ToArray(), 480);
        Assert.True(channel.ReadFrameDetailed(output, 0, 480, 0, 1).IsReady);
        Assert.All(output, x => Assert.Equal(.5f, x));
    }

    [Fact]
    public void ResetToLatestWindow_TrimsWithoutInventingSamples()
    {
        var channel = new RenderReferenceChannel("id", "render");
        channel.Write(Enumerable.Repeat(.1f, 480).Concat(Enumerable.Repeat(.8f, 480)).ToArray(), 960);
        channel.ResetToLatestWindow(480);
        var output = new float[480];
        Assert.True(channel.ReadFrameDetailed(output, 0, 480, 0, 1).IsReady);
        Assert.All(output, x => Assert.Equal(.8f, x));
    }

    [Fact]
    public void ExplicitDiscontinuity_ClearsQueuedDataAndSignalsOnce()
    {
        var channel = new RenderReferenceChannel("id", "render");
        channel.Write(Enumerable.Repeat(.1f, 480).ToArray(), 480);
        channel.Write(Enumerable.Repeat(.9f, 480).ToArray(), 480, 480, 20_000_000, true, true);
        var output = new float[480];
        var result = channel.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, result.Status);
        Assert.True(result.IsReady);
        Assert.Equal(1, result.Events.NativeDiscontinuities);
        Assert.Equal(480, result.Events.DroppedFrames);
        Assert.All(output, x => Assert.Equal(.9f, x));
        Assert.Equal(RenderReferenceReadStatus.Rebuffering, channel.ReadFrameDetailed(output, 0, 480, 0, 1).Status);
    }

    [Fact]
    public void TimedRead_ReportsFirstDeliveredReferenceFrame()
    {
        var channel = new RenderReferenceChannel("id", "render");
        channel.Write(new float[480], 480, 960, 30_000_000, true);
        var output = new float[480];
        Assert.True(channel.ReadFrameDetailed(output, 0, 480, 0, 1).IsReady);
        Assert.True(channel.TryGetLastReadFrameTiming(out var timing));
        Assert.Equal(960UL, timing.DevicePosition);
        Assert.Equal(30_000_000UL, timing.QpcPosition100Ns);
    }
}
