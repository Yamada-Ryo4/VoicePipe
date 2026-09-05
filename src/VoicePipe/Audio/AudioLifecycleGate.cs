namespace VoicePipe.Audio;

/// <summary>Serializes slow lifecycle transitions without blocking the UI thread.</summary>
internal sealed class AudioLifecycleGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    internal Task WaitAsync() => _semaphore.WaitAsync();
    internal void Release() => _semaphore.Release();

    internal async Task RunAsync(Func<Task> operation)
    {
        await WaitAsync();
        try { await operation(); }
        finally { Release(); }
    }

    public void Dispose() => _semaphore.Dispose();
}

/// <summary>
/// Narrow testable lease used by pipeline callback handover. Revoking and entering a
/// callback share one lock, so a reset/new owner cannot overlap an admitted callback.
/// </summary>
internal sealed class CallbackOwnership<T> where T : class
{
    private readonly object _sync = new();
    private T? _owner;

    internal void Handover(T? owner, Action transition)
    {
        lock (_sync)
        {
            _owner = null;
            transition();
            _owner = owner;
        }
    }

    internal bool TryRun(T owner, Action callback)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(owner, _owner)) return false;
            callback();
            return true;
        }
    }

    internal void Revoke() { lock (_sync) _owner = null; }
}
