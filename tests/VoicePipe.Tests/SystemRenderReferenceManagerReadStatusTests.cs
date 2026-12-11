using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class SystemRenderReferenceManagerReadStatusTests
{
    private static LoopbackCapturePacket Packet(int frames, float value = .1f, bool discontinuity = false, ulong qpc = 10_000_000)
    {
        var samples = new float[frames * 2]; Array.Fill(samples, value);
        return new(samples, samples.Length, 0, qpc, false, discontinuity, false);
    }

    [Fact]
    public void DrainingRoutedChannelToEmpty_DoesNotCreateSourceGenerationFlap()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var endpoint = new RenderReferenceChannel("requested", "speakers", channelCount: 2);
            manager.SetEndpointChannelsForTest(new[] { endpoint });
            manager.ReferenceDeviceId = "requested";
            manager.SetEnabled(true);
            manager.SetEndpointChannelsForTest(new[] { endpoint }); // enabling refresh is asynchronous
            endpoint.WriteInterleaved(Packet(MicrophoneFrameProcessor.FrameSize).Samples, MicrophoneFrameProcessor.FrameSize * 2, 2);
            var frame = new float[MicrophoneFrameProcessor.FrameSize * 2];

            Assert.True(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            int generation = manager.Generation;
            Assert.False(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            Assert.Equal(generation, manager.Generation);

            endpoint.WriteInterleaved(Packet(MicrophoneFrameProcessor.FrameSize).Samples, MicrophoneFrameProcessor.FrameSize * 2, 2);
            Assert.True(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            Assert.Equal(generation, manager.Generation);
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void ExplicitDiscontinuity_AdvancesGenerationAndDeliversFirstPostGapFrameWithoutExtraRead()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            var endpoint = new RenderReferenceChannel("requested", "speakers", channelCount: 2);
            manager.ReferenceDeviceId = "requested";
            manager.SetEnabled(true);
            manager.SetEndpointChannelsForTest(new[] { endpoint });
            var frame = new float[MicrophoneFrameProcessor.FrameSize * 2];
            endpoint.WriteInterleaved(Packet(MicrophoneFrameProcessor.FrameSize).Samples, MicrophoneFrameProcessor.FrameSize * 2, 2);
            Assert.True(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            int generation = manager.Generation;

            var discontinuous = Packet(MicrophoneFrameProcessor.FrameSize, discontinuity: true, qpc: 20_000_000);
            endpoint.WriteInterleaved(discontinuous.Samples, discontinuous.Count, 2, discontinuous.DevicePosition, discontinuous.QpcPosition100Ns, discontinuous.TimestampReliable, true);
            Assert.True(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            Assert.Equal(generation + 1, manager.Generation);
            Assert.All(frame, sample => Assert.Equal(.1f, sample));
            Assert.Equal(1, manager.LastReadDiagnostics.Events.NativeDiscontinuities);
            Assert.Equal("requested", manager.LastReadDiagnostics.SourceId);
            Assert.False(manager.TryReadFrame(frame, MicrophoneFrameProcessor.FrameSize));
            Assert.Equal(generation + 1, manager.Generation);
            Assert.Equal(0, manager.LastReadDiagnostics.Events.NativeDiscontinuities);
        }
        finally { manager.Dispose(); }
    }
}
