using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class LoopbackCapturerTests
{
    [Fact]
    public void CaptureModes_MatchWindowsProcessLoopbackValues()
    {
        Assert.Equal(0, (int)ProcessLoopbackCaptureMode.IncludeTargetProcessTree);
        Assert.Equal(1, (int)ProcessLoopbackCaptureMode.ExcludeTargetProcessTree);
    }

    [Fact]
    public void Capturer_DefaultsToIncludingTargetProcessTree()
    {
        using var capturer = new LoopbackCapturer();

        Assert.Equal(ProcessLoopbackCaptureMode.IncludeTargetProcessTree, capturer.CaptureMode);
    }

    [Fact]
    public void Capturer_AcceptsExcludeModeForAggregateReference()
    {
        using var capturer = new LoopbackCapturer(ProcessLoopbackCaptureMode.ExcludeTargetProcessTree);

        Assert.Equal(ProcessLoopbackCaptureMode.ExcludeTargetProcessTree, capturer.CaptureMode);
    }

    [Fact]
    public void CapturePacket_PreservesWasapiTimingAndStatusFlags()
    {
        var packet = new LoopbackCapturePacket(
            new float[] { 0.25f, -0.25f },
            2,
            DevicePosition: 480,
            QpcPosition100Ns: 12_345_678,
            IsSilent: false,
            HasDiscontinuity: true,
            HasTimestampError: true);

        Assert.Equal(480UL, packet.DevicePosition);
        Assert.Equal(12_345_678UL, packet.QpcPosition100Ns);
        Assert.True(packet.HasDiscontinuity);
        Assert.True(packet.HasTimestampError);
        Assert.False(packet.TimestampReliable);
    }

    [Fact]
    public void CaptureStartGate_AllowsOnlyOneConcurrentStarter()
    {
        var gate = new CaptureStartGate();
        int winners = 0;

        Parallel.For(0, 100, _ =>
        {
            if (gate.TryClaim()) Interlocked.Increment(ref winners);
        });

        Assert.Equal(1, winners);
        gate.Release();
        Assert.True(gate.TryClaim());
    }

    [Fact]
    public void RetryTracker_OnlyResetsAfterPacketDelivery()
    {
        var retries = new CaptureRetryTracker(maxRetries: 3);

        retries.RecordFailure();
        retries.RecordFailure();
        retries.RecordFailure();

        Assert.False(retries.CanRetry);
        retries.RecordPacketDelivered();
        Assert.True(retries.CanRetry);
        Assert.Equal(0, retries.ConsecutiveFailures);
    }
}
