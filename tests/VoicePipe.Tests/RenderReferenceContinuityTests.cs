using NAudio.Wave;
using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public sealed class RenderReferenceContinuityTests
{
    [Fact]
    public void QpcJitterKeepsAudioButInvalidatesTimingUntilThreeGoodPackets()
    {
        var c = new RenderReferenceChannel("test", "test");
        var input = Enumerable.Repeat(.1f, 480).ToArray();
        var output = new float[480];
        c.Write(input, 480, 0, 10_000_000, true);
        Assert.True(c.ReadFrame(output, 0, 480, 0, 1));
        c.Write(input, 480, 480, 10_120_000, true);
        var anomaly = c.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.True(anomaly.IsReady);
        Assert.Equal(RenderReferenceReadStatus.Ready, anomaly.Status);
        Assert.Equal(1, anomaly.Events.TimestampAnomalies);
        Assert.Equal(20_000, anomaly.Events.QpcDelta100Ns);
        Assert.Equal(0, anomaly.Events.DroppedFrames);
        Assert.False(c.TryGetLastReadFrameTiming(out _));
        for (int n = 2; n <= 4; n++)
        {
            c.Write(input, 480, (ulong)n * 480, 10_020_000 + (ulong)n * 100_000, true);
            Assert.True(c.ReadFrame(output, 0, 480, 0, 1));
            Assert.Equal(n == 4, c.TryGetLastReadFrameTiming(out _));
        }
        Assert.Equal(0, c.GetStats().Discontinuities);
    }

    [Fact]
    public void UnreliableQueuedHistoryNeverAcquiresInventedReliableTiming()
    {
        var c = new RenderReferenceChannel("test", "test");
        var samples = new float[480];
        c.Write(samples, 480, 0, 0, false);
        for (int n = 1; n <= 4; n++) c.Write(samples, 480, (ulong)n * 480, 10_000_000 + (ulong)n * 100_000, true);
        for (int n = 0; n <= 4; n++)
        {
            Assert.True(c.ReadFrame(samples, 0, 480, 0, 1));
            Assert.False(c.TryGetLastReadFrameTiming(out _));
        }
        c.Write(samples, 480, 2400, 10_500_000, true);
        Assert.True(c.ReadFrame(samples, 0, 480, 0, 1));
        Assert.True(c.TryGetLastReadFrameTiming(out var timing));
        Assert.Equal(2400UL, timing.DevicePosition);
    }

    [Fact]
    public void NewReliablePacketDoesNotRetimestampOlderQueuedSamples()
    {
        var c = new RenderReferenceChannel("test", "test");
        var samples = new float[480];
        c.Write(samples, 480, 0, 10_000_000, true);
        c.Write(samples, 480, 480, 10_105_000, true);
        Assert.True(c.ReadFrame(samples, 0, 480, 0, 1));
        Assert.True(c.TryGetLastReadFrameTiming(out var first));
        Assert.Equal(10_000_000UL, first.QpcPosition100Ns);
    }

    [Fact]
    public void PartialPostGapPacketSignalsOnceAndPreservesItsSamples()
    {
        var c = new RenderReferenceChannel("test", "test");
        c.Write(new float[480], 480);
        c.Write(Enumerable.Repeat(.3f, 200).ToArray(), 200, 0, 10_000_000, true, true);
        var output = new float[480];
        var marker = c.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.False(marker.IsReady);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, marker.Status);
        Assert.Equal(1, marker.Events.NativeDiscontinuities);
        Assert.Equal(200, c.BufferedSamples);
        c.Write(Enumerable.Repeat(.4f, 280).ToArray(), 280, 200, 10_041_666, true);
        var ready = c.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.True(ready.IsReady);
        Assert.Equal(RenderReferenceReadStatus.Ready, ready.Status);
        Assert.Equal(0, ready.Events.NativeDiscontinuities);
        Assert.All(output.Take(200), x => Assert.Equal(.3f, x));
        Assert.All(output.Skip(200), x => Assert.Equal(.4f, x));
    }

    [Fact]
    public void OverflowRetainsNewestWindowAndCountsBothDroppedParts()
    {
        var c = new RenderReferenceChannel("test", "test", 480);
        c.Write(new float[200], 200);
        c.Write(Enumerable.Range(0, 960).Select(x => (float)x).ToArray(), 960);
        var output = new float[480];
        var result = c.ReadFrameDetailed(output, 0, 480, 0, 1);
        Assert.True(result.IsReady);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, result.Status);
        Assert.Equal(680, result.Events.DroppedFrames);
        Assert.Equal(680, c.OverrunSamples);
        Assert.Equal(1, result.Events.Overflows);
        Assert.Equal(480f, output[0]);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void NativePositionGapIsDetectedBeforeResampling(int rate)
    {
        var c = new RenderReferenceChannel("test", "test", channelCount: 2);
        using var capturer = new RenderReferenceCapturer(c);
        int frames = rate / 50;
        capturer.ProcessPacket(Packet(rate, frames, 0, 10_000_000, .1f));
        while (c.ReadInterleavedFrame(new float[960], 0, 480).IsReady) { }
        capturer.ProcessPacket(Packet(rate, frames, (ulong)frames + 100, 10_200_000, .8f));
        var output = new float[960];
        var result = c.ReadInterleavedFrame(output, 0, 480);
        Assert.True(result.IsReady);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, result.Status);
        Assert.Equal(1, result.Events.PositionGaps);
        Assert.Equal(100, result.Events.DevicePositionDelta);
        Assert.Equal(0, result.Events.NativeDiscontinuities);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void ResampledContiguousQpcJitterIsNotAudioDiscontinuity(int rate)
    {
        var c = new RenderReferenceChannel("test", "test", channelCount: 2);
        using var capturer = new RenderReferenceCapturer(c);
        int frames = rate / 100;
        long anomalies = 0;
        var output = new float[960];
        for (int n = 0; n < 30; n++)
        {
            capturer.ProcessPacket(Packet(rate, frames, (ulong)(n * frames), (ulong)(10_000_000 + n * 100_000 + (n % 2) * 20_000), .1f));
            RenderReferenceReadResult result;
            do
            {
                result = c.ReadInterleavedFrame(output, 0, 480);
                Assert.NotEqual(RenderReferenceReadStatus.Discontinuity, result.Status);
                anomalies += result.Events.TimestampAnomalies;
            } while (result.IsReady);
        }
        Assert.Equal(29, anomalies);
        Assert.Equal(0, c.GetStats().Discontinuities);
    }

    [Fact]
    public void FormatChangesEachStartOneNewReferenceEpoch()
    {
        var c = new RenderReferenceChannel("test", "test", channelCount: 2);
        using var capturer = new RenderReferenceCapturer(c);
        var output = new float[960];
        int changes = 0;
        foreach (int rate in new[] { 96000, 48000, 44100, 48000 })
        {
            capturer.ProcessPacket(Packet(rate, rate / 50, 0, 10_000_000, .2f));
            RenderReferenceReadResult result;
            do
            {
                result = c.ReadInterleavedFrame(output, 0, 480);
                if (result.Status == RenderReferenceReadStatus.Discontinuity) changes++;
            } while (result.IsReady);
        }
        Assert.Equal(3, changes);
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(96000)]
    public void ZeroQpcNeverBecomesReliableReadTiming(int rate)
    {
        var c = new RenderReferenceChannel("test", "test", channelCount: 2);
        using var capturer = new RenderReferenceCapturer(c);
        capturer.ProcessPacket(Packet(rate, rate / 50, 0, 0, .2f));
        Assert.True(c.ReadInterleavedFrame(new float[960], 0, 480).IsReady);
        Assert.False(c.TryGetLastReadFrameTiming(out _));
    }

    [Fact]
    public void SignedPacketDeltasSaturateRatherThanWrap()
    {
        Assert.Equal(long.MaxValue, RenderPacketContinuity.SignedDelta(ulong.MaxValue, 0));
        Assert.Equal(long.MinValue, RenderPacketContinuity.SignedDelta(0, ulong.MaxValue));
        Assert.Equal(ulong.MaxValue, RenderPacketContinuity.AddSaturating(ulong.MaxValue - 1, 5));
    }

    private static WasapiCapturePacket Packet(int rate, int frames, ulong position, ulong qpc, float value)
    {
        var samples = Enumerable.Repeat(value, frames * 2).ToArray();
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return new(bytes, bytes.Length, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2), position, qpc, false, false);
    }
}
