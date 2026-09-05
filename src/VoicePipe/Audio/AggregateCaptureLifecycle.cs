namespace VoicePipe.Audio;

internal interface IAggregateCapturer : IDisposable
{
    event EventHandler<LoopbackCapturePacket>? SamplesAvailable;
    event EventHandler<string>? CaptureFailed;
    Task StartAsync(int targetPid);
    Task StopAsync();
}

/// <summary>Serializes aggregate-capture transitions so a replacement never opens before the prior session closes.</summary>
internal sealed class AggregateCaptureLifecycle
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task RunAsync(Func<Task> operation)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await operation().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
}
