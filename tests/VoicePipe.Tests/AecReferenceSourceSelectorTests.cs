using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class AecReferenceSourceSelectorTests
{
    [Fact]
    public void Select_RequiresAFullReadyFrameRatherThanRecentPacket()
    {
        var aggregate = new RenderReferenceChannel("aggregate", "aggregate");
        var app = new RenderReferenceChannel("app", "app");
        aggregate.Write(new float[1], 1);
        app.Write(new float[MicrophoneFrameProcessor.FrameSize], MicrophoneFrameProcessor.FrameSize);

        var selected = AecReferenceSourceSelector.Select(aggregate, app, Array.Empty<RenderReferenceChannel>());

        Assert.Same(app, selected);
    }

    [Fact]
    public void Select_DoesNotChooseUnrelatedEndpointByRecency()
    {
        var requested = new RenderReferenceChannel("requested", "speakers");
        var unrelated = new RenderReferenceChannel("unrelated", "hdmi");
        requested.Write(new float[MicrophoneFrameProcessor.FrameSize], MicrophoneFrameProcessor.FrameSize);
        unrelated.Write(new float[MicrophoneFrameProcessor.FrameSize], MicrophoneFrameProcessor.FrameSize);

        // The general selector is only compatibility plumbing; manager performs explicit route matching.
        Assert.Same(requested, AecReferenceSourceSelector.Select(requested, null, new[] { unrelated }));
    }

    [Fact]
    public void ShouldBufferAppFallback_OnlyWhenAggregateIsNotHealthy()
    {
        var aggregate = new RenderReferenceChannel("aggregate", "aggregate");
        aggregate.Write(new float[1], 1);
        Assert.False(AecReferenceSourceSelector.ShouldBufferAppFallback(aggregate));
        Assert.True(AecReferenceSourceSelector.ShouldBufferAppFallback(null));
    }
}
