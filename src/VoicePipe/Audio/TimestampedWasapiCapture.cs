using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoicePipe.Audio;

internal readonly record struct WasapiCapturePacket(
    byte[] Buffer, int BytesRecorded, WaveFormat Format, ulong DevicePosition,
    ulong QpcPosition100Ns, bool HasDiscontinuity, bool HasTimestampError);

/// <summary>WASAPI capture retaining endpoint packet device position and QPC timestamps.</summary>
internal sealed class TimestampedWasapiCapture : IDisposable
{
    private const long ReferenceTimesPerMillisecond = 10_000;
    private const uint WaitTimeoutMilliseconds = 100;
    private const uint LoopbackWaitTimeoutMilliseconds = 40;
    private readonly MMDevice _device;
    private readonly AudioClient _audioClient;
    private readonly bool _loopback;
    private AudioCaptureClient? _captureClient;
    private AudioClient? _keepaliveClient;
    private AudioRenderClient? _keepaliveRenderClient;
    private int _keepaliveBufferFrames;
    private int _keepaliveRetryCount;
    private long _nextKeepaliveRetryTick;
    private const int MaxKeepaliveRetries = 3;
    private const long KeepaliveRetryCooldownMs = 5000;
    private readonly object _sync = new();
    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _stopped;
    private EventWaitHandle? _dataReady;
    private byte[] _buffer = Array.Empty<byte>();
    private volatile bool _started;
    private volatile bool _stopRequested;
    private bool _disposed;
    private bool _nativeDisposed;
    private bool _everStarted;

    internal TimestampedWasapiCapture(MMDevice device, bool loopback = false)
    {
        _device = device;
        _audioClient = device.AudioClient;
        _loopback = loopback;
        try
        {
            WaveFormat = _audioClient.MixFormat.AsStandardWaveFormat();
        }
        catch
        {
            try { _audioClient.Dispose(); } catch { }
            throw;
        }
    }

    internal WaveFormat WaveFormat { get; }
    internal event EventHandler<WasapiCapturePacket>? DataAvailable;
    internal event EventHandler<StoppedEventArgs>? RecordingStopped;
    internal static bool ShouldRaiseRecordingStopped(bool cancellationRequested) => !cancellationRequested;

    internal void StartRecording()
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(TimestampedWasapiCapture));
            if (_everStarted) throw new InvalidOperationException("Create a new WASAPI client for a new capture session.");
            _everStarted = true;
            _stopRequested = false;
            var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality |
                        AudioClientStreamFlags.EventCallback;
            if (_loopback) flags |= AudioClientStreamFlags.Loopback;
            // 10 ms requested shared-mode period; the endpoint selects its actual period.
            _audioClient.Initialize(AudioClientShareMode.Shared, flags,
                ReferenceTimesPerMillisecond * 10, 0, WaveFormat, Guid.Empty);
            _dataReady = new EventWaitHandle(false, EventResetMode.AutoReset);
            _audioClient.SetEventHandle(_dataReady.SafeWaitHandle.DangerousGetHandle());
            int bytesPerFrame = WaveFormat.Channels * WaveFormat.BitsPerSample / 8;
            _buffer = new byte[_audioClient.BufferSize * bytesPerFrame];
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _captureThread = new Thread(() => CaptureLoop(bytesPerFrame, token))
            { IsBackground = true, Name = _loopback ? "TimestampedLoopbackCapture" : "TimestampedMicCapture" };
            try { _captureThread.Start(); }
            catch
            {
                _captureThread = null;
                _stopped.TrySetResult();
                throw;
            }
        }
    }

    private void CaptureLoop(int bytesPerFrame, CancellationToken token)
    {
        Exception? error = null;
        try
        {
            var captureClient = _audioClient.AudioCaptureClient;
            _captureClient = captureClient;
            if (_loopback) TryStartSilentRenderKeepalive();
            _audioClient.Start();
            _started = true;
            var ready = _dataReady ?? throw new InvalidOperationException("Capture event missing");
            int waitMs = _loopback
                ? (int)LoopbackWaitTimeoutMilliseconds
                : (int)WaitTimeoutMilliseconds;
            while (!token.IsCancellationRequested)
            {
                // Bounded wait lets cancellation remain responsive and keeps the silent
                // render keepalive stream topped up when no app is playing audio.
                bool signaled = ready.WaitOne(waitMs);
                if (token.IsCancellationRequested) break;
                if (_loopback)
                {
                    if (_keepaliveClient != null) TopUpSilentRenderKeepalive();
                    else if (_keepaliveRetryCount < MaxKeepaliveRetries &&
                             Environment.TickCount64 >= _nextKeepaliveRetryTick)
                    {
                        _keepaliveRetryCount++;
                        _nextKeepaliveRetryTick = Environment.TickCount64 + KeepaliveRetryCooldownMs;
                        TryStartSilentRenderKeepalive();
                    }
                    // Always probe GetNextPacketSize on loopback timeout so lost event signals
                    // cannot stall AEC reference delivery while audio packets are actually available.
                    ReadPackets(captureClient, bytesPerFrame, token);
                    continue;
                }
                if (!signaled) continue;
                ReadPackets(captureClient, bytesPerFrame, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex) { error = ex; }
        finally
        {
            if (_started) { try { _audioClient.Stop(); } catch { } _started = false; }
            StopSilentRenderKeepalive();
            try
            {
                if (ShouldRaiseRecordingStopped(token.IsCancellationRequested || _stopRequested))
                    RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
            }
            catch (Exception callbackError)
            {
                Serilog.Log.Error(callbackError, "TimestampedWasapiCapture: RecordingStopped handler failed");
            }
            finally
            {
                lock (_sync)
                {
                    _captureThread = null;
                    _cts?.Dispose();
                    _cts = null;
                    // Keep _dataReady alive while _audioClient is still alive (IAudioClient::SetEventHandle contract);
                    // DisposeNativeLocked closes it only AFTER _audioClient.Dispose().
                    _stopped?.TrySetResult();
                    if (_disposed) DisposeNativeLocked();
                }
            }
        }
    }

    private void ReadPackets(AudioCaptureClient captureClient, int bytesPerFrame, CancellationToken token)
    {
        int packetFrames = captureClient.GetNextPacketSize();
        while (packetFrames > 0 && !token.IsCancellationRequested)
        {
            IntPtr data = captureClient.GetBuffer(out int frames, out AudioClientBufferFlags flags,
                out long devicePosition, out long qpcPosition);
            WasapiCapturePacket packet = default;
            bool deliver = false;
            try
            {
                int bytes = frames * bytesPerFrame;
                if (_buffer.Length < bytes) _buffer = new byte[bytes];
                if ((flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero) Array.Clear(_buffer, 0, bytes);
                else Marshal.Copy(data, _buffer, 0, bytes);
                packet = new WasapiCapturePacket(_buffer, bytes, WaveFormat,
                    unchecked((ulong)devicePosition), unchecked((ulong)qpcPosition),
                    (flags & AudioClientBufferFlags.DataDiscontinuity) != 0,
                    (flags & AudioClientBufferFlags.TimestampError) != 0);
                deliver = !token.IsCancellationRequested;
            }
            finally { captureClient.ReleaseBuffer(frames); }
            // The native packet is released before any DSP/callback work.  Buffer is
            // managed and remains valid synchronously until the next capture packet.
            if (deliver && !token.IsCancellationRequested) DataAvailable?.Invoke(this, packet);
            packetFrames = captureClient.GetNextPacketSize();
        }
    }

    internal Task StopRecordingAsync()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        EventWaitHandle? ready;
        Task completion;
        lock (_sync)
        {
            _stopRequested = true;
            thread = _captureThread;
            cts = _cts;
            ready = _dataReady;
            completion = _stopped?.Task ?? Task.CompletedTask;
        }
        try { cts?.Cancel(); } catch { }
        try { ready?.Set(); } catch { }
        // A callback may stop its own capture. It cannot wait for itself; the thread's
        // finally retains the actual completion ownership for external callers.
        if (thread == Thread.CurrentThread) return Task.CompletedTask;
        return AwaitStopAsync(thread, completion);
    }

    private static async Task AwaitStopAsync(Thread? thread, Task completion)
    {
        if (thread != null) await Task.Run(thread.Join).ConfigureAwait(false);
        await completion.ConfigureAwait(false);
    }

    internal void StopRecording() => StopRecordingAsync().GetAwaiter().GetResult();

    public void Dispose()
    {
        Thread? thread;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            thread = _captureThread;
        }
        var stop = StopRecordingAsync();
        if (thread == Thread.CurrentThread) return; // loop finally performs native disposal
        stop.GetAwaiter().GetResult();
        lock (_sync) DisposeNativeLocked();
    }

    private void TryStartSilentRenderKeepalive()
    {
        // Windows WASAPI endpoint loopback stops delivering packets whenever no app is
        // actively rendering to the endpoint (e.g. paused video or silence between speech).
        // Playing a zero-cost AUDCLNT_BUFFERFLAGS_SILENT render stream on the same endpoint
        // keeps the hardware render graph ticking continuously without emitting sound.
        AudioClient? client = null;
        AudioRenderClient? renderClient = null;
        try
        {
            client = _device.AudioClient;
            var mixFormat = client.MixFormat;
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None,
                ReferenceTimesPerMillisecond * 100, 0, mixFormat, Guid.Empty);
            int bufferFrames = client.BufferSize;
            renderClient = client.AudioRenderClient;
            if (bufferFrames > 0)
            {
                renderClient.GetBuffer(bufferFrames);
                renderClient.ReleaseBuffer(bufferFrames, AudioClientBufferFlags.Silent);
            }
            client.Start();
            _keepaliveClient = client;
            _keepaliveRenderClient = renderClient;
            _keepaliveBufferFrames = bufferFrames;
            _keepaliveRetryCount = 0;
        }
        catch (Exception ex)
        {
            try { renderClient?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
            _nextKeepaliveRetryTick = Environment.TickCount64 + KeepaliveRetryCooldownMs;
            Serilog.Log.Warning(ex, "TimestampedWasapiCapture: silent loopback keepalive unavailable; will continue/retry");
        }
    }

    private void TopUpSilentRenderKeepalive()
    {
        var client = _keepaliveClient;
        var renderClient = _keepaliveRenderClient;
        if (client == null || renderClient == null || _keepaliveBufferFrames <= 0) return;
        try
        {
            int available = _keepaliveBufferFrames - client.CurrentPadding;
            if (available > 0)
            {
                renderClient.GetBuffer(available);
                renderClient.ReleaseBuffer(available, AudioClientBufferFlags.Silent);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "TimestampedWasapiCapture: silent loopback keepalive faulted; stopping for recovery");
            StopSilentRenderKeepalive();
            _nextKeepaliveRetryTick = Environment.TickCount64 + KeepaliveRetryCooldownMs;
        }
    }

    private void StopSilentRenderKeepalive()
    {
        var client = _keepaliveClient;
        var renderClient = _keepaliveRenderClient;
        _keepaliveClient = null;
        _keepaliveRenderClient = null;
        _keepaliveBufferFrames = 0;
        if (client != null) { try { client.Stop(); } catch { } }
        if (renderClient != null) { try { renderClient.Dispose(); } catch { } }
        if (client != null) { try { client.Dispose(); } catch { } }
    }

    internal static void ReleaseNativeResourcesInOrder(
        Action stopKeepalive,
        Action disposeCts,
        Action disposeCaptureClient,
        Action disposeAudioClient,
        Action disposeEventHandle)
    {
        try { stopKeepalive(); } catch { }
        try { disposeCts(); } catch { }
        try { disposeCaptureClient(); } catch { }
        try { disposeAudioClient(); } catch { }
        // IAudioClient::SetEventHandle requires the Win32 event handle to remain valid
        // until AFTER IAudioClient is released.
        try { disposeEventHandle(); } catch { }
    }

    private void DisposeNativeLocked()
    {
        if (_nativeDisposed) return;
        _nativeDisposed = true;
        var cts = _cts;
        _cts = null;
        var captureClient = _captureClient;
        _captureClient = null;
        var dataReady = _dataReady;
        _dataReady = null;
        ReleaseNativeResourcesInOrder(
            StopSilentRenderKeepalive,
            () => cts?.Dispose(),
            () => captureClient?.Dispose(),
            () => _audioClient.Dispose(),
            () => dataReady?.Dispose());
    }
}
