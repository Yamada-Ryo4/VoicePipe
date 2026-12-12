namespace VoicePipe.Audio;

/// <summary>
/// Serializes slow lifecycle transitions without blocking the UI thread, and provides an
/// atomic close protocol: once BeginClose() is called, no new transitions are admitted, all
/// queued waiters are immediately cancelled, and the unique final cleanup callback is guaranteed
/// to run exactly once (either immediately if idle, or by the single active holder upon Release).
/// </summary>
internal sealed class AudioLifecycleGate : IDisposable
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
    private bool _held;
    private bool _closing;
    private bool _closed;
    private Action? _onClosed;

    internal Task WaitAsync()
    {
        lock (_sync)
        {
            if (_closing)
                return Task.FromException(new ObjectDisposedException(nameof(AudioLifecycleGate)));
            if (!_held)
            {
                _held = true;
                return Task.CompletedTask;
            }
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(tcs);
            return tcs.Task;
        }
    }

    internal void Release()
    {
        Action? cleanup = null;
        lock (_sync)
        {
            if (!_held) return;
            if (_closing)
            {
                _held = false;
                _closed = true;
                cleanup = _onClosed;
                _onClosed = null;
            }
            else if (_waiters.Count > 0)
            {
                // Complete inside _sync (RunContinuationsAsynchronously ensures no inline user code)
                // so BeginClose() cannot interleave between dequeue and handoff.
                var next = _waiters.Dequeue();
                next.TrySetResult(true);
            }
            else
            {
                _held = false;
            }
        }
        cleanup?.Invoke();
    }

    internal async Task RunAsync(Func<Task> operation)
    {
        await WaitAsync();
        try { await operation(); }
        finally { Release(); }
    }

    /// <summary>
    /// Atomically stops admitting new callers, cancels all queued waiters, and runs
    /// <paramref name="onClosed"/> exactly once when no holder remains.
    /// Returns true if cleanup ran synchronously on this thread; false if delegated to the active holder.
    /// </summary>
    internal bool BeginClose(Action? onClosed = null)
    {
        List<TaskCompletionSource<bool>>? cancelled = null;
        Action? runNow = null;
        lock (_sync)
        {
            if (_closing) return _closed;
            _closing = true;
            if (_waiters.Count > 0)
            {
                cancelled = new List<TaskCompletionSource<bool>>(_waiters);
                _waiters.Clear();
            }
            if (!_held)
            {
                _closed = true;
                runNow = onClosed;
            }
            else
            {
                _onClosed = onClosed;
            }
        }

        if (cancelled != null)
        {
            var ex = new ObjectDisposedException(nameof(AudioLifecycleGate));
            foreach (var waiter in cancelled)
                waiter.TrySetException(ex);
        }

        if (runNow != null)
        {
            runNow();
            return true;
        }
        return false;
    }

    public void Dispose() => BeginClose();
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
