using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class SystemRenderReferenceManagerAggregateGuardTests
{
    private static LoopbackCapturePacket StereoPacket(int frames, float left = .1f, float right = .1f)
    {
        var samples = new float[frames * 2];
        for (int i = 0; i < frames; i++) { samples[i * 2] = left; samples[i * 2 + 1] = right; }
        return new(samples, samples.Length, 0, 10_000_000, false, false, false);
    }

    [Fact]
    public void AggregatePackets_PreserveStereoWhenOptInRouteUsesThem()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var channel = new RenderReferenceChannel("aggregate", "aggregate", channelCount: 2);
            manager.SetAggregateChannelForTest(channel);
            var scratch = new float[MicrophoneFrameProcessor.FrameSize * 2];
            manager.WriteAggregatePacket(channel, scratch, StereoPacket(MicrophoneFrameProcessor.FrameSize, .5f, -.5f));
            var output = new float[MicrophoneFrameProcessor.FrameSize * 2];
            Assert.True(channel.ReadInterleavedFrame(output, 0, MicrophoneFrameProcessor.FrameSize).IsReady);
            Assert.Equal(.5f, output[0]);
            Assert.Equal(-.5f, output[1]);
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void StaleAggregateCallback_DoesNotWriteReplacementChannel()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var oldChannel = new RenderReferenceChannel("aggregate", "aggregate", channelCount: 2);
            var replacement = new RenderReferenceChannel("aggregate", "aggregate", channelCount: 2);
            manager.SetAggregateChannelForTest(oldChannel);
            manager.SetAggregateChannelForTest(replacement);
            manager.WriteAggregatePacket(oldChannel, new float[MicrophoneFrameProcessor.FrameSize * 2], StereoPacket(MicrophoneFrameProcessor.FrameSize));
            Assert.Equal(0, replacement.BufferedSamples);
            Assert.Equal(0, oldChannel.BufferedSamples);
        }
        finally { manager.Dispose(); }
    }
}
