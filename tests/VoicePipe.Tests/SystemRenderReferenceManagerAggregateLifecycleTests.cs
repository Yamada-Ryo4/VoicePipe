using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class SystemRenderReferenceManagerAggregateLifecycleTests
{
    [Fact]
    public async Task Reenable_WaitsForPendingStopBeforeStartingReplacement()
    {
        var first = new ControlledCapturer { StopCompletion = new TaskCompletionSource() };
        var second = new ControlledCapturer();
        var created = new Queue<ControlledCapturer>(new[] { first, second });
        using var manager = new SystemRenderReferenceManager(false, () => created.Dequeue());

        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await Eventually(() => first.StartCalls == 1);

        manager.AllowAggregateFallback = false;
        manager.AllowAggregateFallback = true;
        await Task.Delay(100);
        Assert.Equal(0, second.StartCalls);

        first.StopCompletion!.SetResult();
        await Eventually(() => second.StartCalls == 1);
        Assert.Equal(1, first.StopCalls);
    }

    [Fact]
    public async Task ConcurrentOffThenOn_StillStopsBeforeReplacementStarts()
    {
        var first = new ControlledCapturer { StopCompletion = new TaskCompletionSource() };
        var second = new ControlledCapturer();
        var created = new Queue<ControlledCapturer>(new[] { first, second });
        using var manager = new SystemRenderReferenceManager(false, () => created.Dequeue());
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await Eventually(() => first.StartCalls == 1);

        await Task.WhenAll(Task.Run(() => manager.AllowAggregateFallback = false), Task.Run(() => manager.AllowAggregateFallback = true));
        manager.AllowAggregateFallback = true; // Ensure the race ends in the opted-in state.
        await Task.Delay(50);
        Assert.Equal(0, second.StartCalls);
        first.StopCompletion!.SetResult();
        await Eventually(() => second.StartCalls == 1);
    }

    [Fact]
    public async Task ObsoleteCaptureCallback_DoesNotPublishToReplacementChannel()
    {
        var first = new ControlledCapturer();
        var second = new ControlledCapturer();
        var created = new Queue<ControlledCapturer>(new[] { first, second });
        using var manager = new SystemRenderReferenceManager(false, () => created.Dequeue());
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await Eventually(() => first.StartCalls == 1);
        manager.AllowAggregateFallback = false;
        await Eventually(() => first.StopCalls == 1);
        manager.AllowAggregateFallback = true;
        await Eventually(() => second.StartCalls == 1);

        first.RaisePacket();
        var replacement = new RenderReferenceChannel("aggregate", "aggregate", 2);
        manager.SetAggregateChannelForTest(replacement);
        first.RaisePacket();
        Assert.Equal(0, replacement.BufferedSamples);
    }

    [Fact]
    public async Task FailedStart_RetriesWithoutLeavingLifecycleClaimed()
    {
        var failed = new ControlledCapturer { StartException = new InvalidOperationException("activation failed") };
        var succeeding = new ControlledCapturer();
        var created = new Queue<ControlledCapturer>(new[] { failed, succeeding });
        using var manager = new SystemRenderReferenceManager(false, () => created.Dequeue());
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);

        await Eventually(() => succeeding.StartCalls == 1, timeoutMs: 2500);
        Assert.Equal(1, failed.StopCalls);
    }

    [Fact]
    public async Task CaptureFailedThread_DoesNotBlockTeardown()
    {
        var capturer = new ControlledCapturer();
        using var manager = new SystemRenderReferenceManager(false, () => capturer);
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await Eventually(() => capturer.StartCalls == 1);

        await Task.Run(capturer.RaiseFailure);
        await Eventually(() => capturer.StopCalls == 1);
    }

    [Fact]
    public async Task FailedStopNeverAllowsReplacementActivation()
    {
        var first = new ControlledCapturer { StopException = new InvalidOperationException("stop failed") };
        var second = new ControlledCapturer();
        var created = new Queue<ControlledCapturer>(new[] { first, second });
        using var manager = new SystemRenderReferenceManager(false, () => created.Dequeue());
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await Eventually(() => first.StartCalls == 1);
        manager.AllowAggregateFallback = false;
        manager.AllowAggregateFallback = true;
        await Eventually(() => first.StopCalls == 1);
        await Task.Delay(100);
        Assert.Equal(0, second.StartCalls);
    }

    private static async Task Eventually(Func<bool> condition, int timeoutMs = 1000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Condition was not met.");
            await Task.Delay(10);
        }
    }

    private sealed class ControlledCapturer : IAggregateCapturer
    {
        public event EventHandler<LoopbackCapturePacket>? SamplesAvailable;
        public event EventHandler<string>? CaptureFailed;
        public TaskCompletionSource? StopCompletion { get; init; }
        public Exception? StartException { get; init; }
        public Exception? StopException { get; init; }
        public int StartCalls;
        public int StopCalls;

        public Task StartAsync(int targetPid)
        {
            Interlocked.Increment(ref StartCalls);
            return StartException is null ? Task.CompletedTask : Task.FromException(StartException);
        }

        public Task StopAsync()
        {
            Interlocked.Increment(ref StopCalls);
            if (StopException != null) return Task.FromException(StopException);
            return StopCompletion?.Task ?? Task.CompletedTask;
        }

        public void Dispose() { }
        public void RaiseFailure() => CaptureFailed?.Invoke(this, "failed");
        public void RaisePacket() => SamplesAvailable?.Invoke(this, new LoopbackCapturePacket(new float[320], 320, 0, 1, false, false, false));
    }
}
