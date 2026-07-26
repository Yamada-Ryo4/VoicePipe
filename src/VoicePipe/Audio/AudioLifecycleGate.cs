namespace VoicePipe.Audio;

internal sealed class AudioLifecycleGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    internal Task WaitAsync() => _semaphore.WaitAsync();

    internal void Release() => _semaphore.Release();

    internal async Task RunAsync(Func<Task> operation)
    {
        await WaitAsync();
        try
        {
            await operation();
        }
        finally
        {
            Release();
        }
    }

    public void Dispose() => _semaphore.Dispose();
}
