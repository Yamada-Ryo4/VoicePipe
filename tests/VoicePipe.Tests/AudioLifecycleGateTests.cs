using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class AudioLifecycleGateTests
{
    [Fact]
    public async Task ConcurrentResourceStarts_RecheckStateInsideGateAndCreateOnce()
    {
        var gate = new AudioLifecycleGate();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        object? resource = null;
        int creates = 0;

        Task first = gate.RunAsync(async () =>
        {
            firstEntered.SetResult();
            await allowFirstToFinish.Task;
            if (resource == null)
            {
                resource = new object();
                creates++;
            }
        });
        await firstEntered.Task;

        Task second = gate.RunAsync(() =>
        {
            if (resource == null)
            {
                resource = new object();
                creates++;
            }
            return Task.CompletedTask;
        });

        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        allowFirstToFinish.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, creates);
    }

    [Fact]
    public async Task ManualLeaseAndRunAsync_ShareTheSameSemaphore()
    {
        var gate = new AudioLifecycleGate();
        await gate.WaitAsync();
        bool ran = false;

        Task queued = gate.RunAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await Task.Delay(50);
        Assert.False(queued.IsCompleted);
        gate.Release();
        await queued;

        Assert.True(ran);
    }

    [Fact]
    public async Task ThrowingOperation_ReleasesGateForNextOperation()
    {
        var gate = new AudioLifecycleGate();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync(() => throw new InvalidOperationException("boom")));

        bool ran = false;
        await gate.RunAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        Assert.True(ran);
    }

    [Fact]
    public async Task DisposedGate_RejectsNewOperations()
    {
        var gate = new AudioLifecycleGate();
        gate.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            gate.RunAsync(() => Task.CompletedTask));
    }
}
