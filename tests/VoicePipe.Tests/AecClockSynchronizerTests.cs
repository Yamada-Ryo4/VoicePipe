using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class AecClockSynchronizerTests
{
    [Fact]
    public void ReliableRenderAndCaptureQpc_ProduceBoundedDelay()
    {
        var synchronizer = new AecClockSynchronizer();
        synchronizer.UpdateMicrophoneTiming(
            new AudioPacketTiming(10_000, 50_600_000, MicrophoneFrameProcessor.FrameSize),
            reliable: true);

        bool estimated = synchronizer.TryEstimateDelayMs(
            new AudioPacketTiming(7_120, 50_000_000, MicrophoneFrameProcessor.FrameSize),
            out int delayMs);

        Assert.True(estimated);
        Assert.Equal(60, delayMs);
    }

    [Fact]
    public void TimestampError_InvalidatesDelayEstimate()
    {
        var synchronizer = new AecClockSynchronizer();
        synchronizer.UpdateMicrophoneTiming(
            new AudioPacketTiming(10_000, 50_600_000, MicrophoneFrameProcessor.FrameSize),
            reliable: false);

        Assert.False(synchronizer.TryEstimateDelayMs(
            new AudioPacketTiming(7_120, 50_000_000, MicrophoneFrameProcessor.FrameSize),
            out _));
    }

    [Fact]
    public void ReferenceNewerThanCapture_IsRejected()
    {
        var synchronizer = new AecClockSynchronizer();
        synchronizer.UpdateMicrophoneTiming(
            new AudioPacketTiming(10_000, 50_000_000, MicrophoneFrameProcessor.FrameSize),
            reliable: true);

        Assert.False(synchronizer.TryEstimateDelayMs(
            new AudioPacketTiming(7_120, 50_600_000, MicrophoneFrameProcessor.FrameSize),
            out _));
    }

    [Fact]
    public void ImplausiblyLargeQpcDifference_IsRejectedRatherThanClamped()
    {
        var synchronizer = new AecClockSynchronizer();
        synchronizer.UpdateMicrophoneTiming(
            new AudioPacketTiming(100_000, 80_000_000, MicrophoneFrameProcessor.FrameSize),
            reliable: true);

        Assert.False(synchronizer.TryEstimateDelayMs(
            new AudioPacketTiming(1_000, 10_000_000, MicrophoneFrameProcessor.FrameSize),
            out _));
    }
}
