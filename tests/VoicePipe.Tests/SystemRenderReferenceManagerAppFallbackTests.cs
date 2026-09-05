using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class SystemRenderReferenceManagerAppFallbackTests
{
    private static LoopbackCapturePacket Packet(int frames, float left = .1f, float right = .1f)
    {
        var samples = new float[frames * 2];
        for (int i = 0; i < frames; i++) { samples[i * 2] = left; samples[i * 2 + 1] = right; }
        return new(samples, samples.Length, 0, 10_000_000, false, false, false);
    }

    [Fact]
    public void CurrentPidWritesAndStalePidCannotPolluteReplacement()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            manager.SetEnabled(true);
            manager.SwitchAppFallbackPid(100);
            manager.FeedAppReference(100, new float[960], Packet(480));
            Assert.Equal(480, manager.AppFallbackBufferedSamples);
            manager.SwitchAppFallbackPid(200);
            manager.FeedAppReference(100, new float[960], Packet(480));
            Assert.Equal(0, manager.AppFallbackBufferedSamples);
            manager.FeedAppReference(200, new float[960], Packet(480));
            Assert.Equal(480, manager.AppFallbackBufferedSamples);
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void AppFallbackIsNotUsedUnlessAggregateFallbackIsExplicitlyEnabled()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            manager.SetEnabled(true);
            manager.SwitchAppFallbackPid(100);
            manager.FeedAppReference(100, new float[960], Packet(480));
            var output = new float[960];
            Assert.False(manager.TryReadFrame(output, 480));

            manager.AllowAggregateFallback = true;
            Assert.True(manager.TryReadFrame(output, 480));
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public void AppFallbackPreservesCallerStereo()
    {
        var manager = new SystemRenderReferenceManager(automaticCapture: false);
        try
        {
            manager.SetEnabled(true);
            manager.AllowAggregateFallback = true;
            manager.SwitchAppFallbackPid(100);
            manager.FeedAppReference(100, new float[960], Packet(480, .6f, -.6f));
            var output = new float[960];
            Assert.True(manager.TryReadFrame(output, 480));
            Assert.Equal(.6f, output[0]);
            Assert.Equal(-.6f, output[1]);
        }
        finally { manager.Dispose(); }
    }
}
