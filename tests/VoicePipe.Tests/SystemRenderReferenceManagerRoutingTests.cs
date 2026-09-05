using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class SystemRenderReferenceManagerRoutingTests
{
    [Fact]
    public void ExplicitRoute_NeverSelectsARecentUnrelatedEndpoint()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var requested = new RenderReferenceChannel("requested", "Speakers", channelCount: 2);
            var unrelated = new RenderReferenceChannel("unrelated", "HDMI", channelCount: 2);
            manager.ReferenceDeviceId = "requested";
            manager.SetEnabled(true);
            manager.SetEndpointChannelsForTest(new[] { requested, unrelated });
            WriteFrame(unrelated, .8f);
            var output = new float[960];

            Assert.False(manager.TryReadFrame(output, 480));
            Assert.All(output, value => Assert.Equal(0f, value));
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void AggregateFallback_IsOnlySelectedWhenOptedIn()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var aggregate = new RenderReferenceChannel("aggregate", "Aggregate", channelCount: 2);
            manager.SetAggregateChannelForTest(aggregate);
            manager.SetEnabled(true);
            WriteFrame(aggregate, .25f);
            var output = new float[960];

            Assert.False(manager.TryReadFrame(output, 480));
            manager.AllowAggregateFallback = true;
            Assert.True(manager.TryReadFrame(output, 480));
            Assert.Equal(.25f, output[0]);
        }
        finally { manager.Dispose(); }
    }

    private static void WriteFrame(RenderReferenceChannel channel, float value)
    {
        var samples = new float[960];
        Array.Fill(samples, value);
        channel.WriteInterleaved(samples, samples.Length, 2);
    }
}
