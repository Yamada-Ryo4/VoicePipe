using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoicePipe.Audio;

internal readonly record struct WasapiCapturePacket(
    byte[] Buffer,
    int BytesRecorded,
    WaveFormat Format,
    ulong DevicePosition,
    ulong QpcPosition100Ns,
    bool HasDiscontinuity,
    bool HasTimestampError);

/// <summary>保留 WASAPI packet 原生 device position/QPC 的麦克风捕获。</summary>
internal sealed class TimestampedWasapiCapture : IDisposable
{
    private const long ReferenceTimesPerMillisecond = 10_000;
    private readonly AudioClient _audioClient;
    private AudioCaptureClient? _captureClient;
    private readonly object _sync = new();
    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private byte[] _buffer = Array.Empty<byte>();
    private volatile bool _started;
    private bool _disposed;

    internal TimestampedWasapiCapture(MMDevice device)
    {
        _audioClient = device.AudioClient;
        WaveFormat = _audioClient.MixFormat.AsStandardWaveFormat();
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
            if (_captureThread != null) throw new InvalidOperationException("Previous recording still in progress");

            const int bufferMilliseconds = 100;
            _audioClient.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                ReferenceTimesPerMillisecond * bufferMilliseconds,
                0,
                WaveFormat,
                Guid.Empty);

            int bytesPerFrame = WaveFormat.Channels * WaveFormat.BitsPerSample / 8;
            _buffer = new byte[_audioClient.BufferSize * bytesPerFrame];
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _captureThread = new Thread(() => CaptureLoop(bytesPerFrame, token))
            {
                IsBackground = true,
                Name = "TimestampedMicCapture"
            };
            _captureThread.Start();
        }
    }

    private void CaptureLoop(int bytesPerFrame, CancellationToken token)
    {
        Exception? error = null;
        try
        {
            var captureClient = _audioClient.AudioCaptureClient;
            _captureClient = captureClient;
            _audioClient.Start();
            _started = true;
            int sleepMilliseconds = Math.Max(1, (int)(_audioClient.StreamLatency / ReferenceTimesPerMillisecond / 2));

            while (!token.IsCancellationRequested)
            {
                if (token.WaitHandle.WaitOne(sleepMilliseconds)) break;
                ReadPackets(captureClient, bytesPerFrame, token);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) error = ex;
        }
        finally
        {
            if (_started)
            {
                try { _audioClient.Stop(); } catch { }
                _started = false;
            }
            if (ShouldRaiseRecordingStopped(token.IsCancellationRequested))
                RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        }
    }

    private void ReadPackets(AudioCaptureClient captureClient, int bytesPerFrame, CancellationToken token)
    {
        int packetFrames = captureClient.GetNextPacketSize();
        while (packetFrames > 0 && !token.IsCancellationRequested)
        {
            IntPtr data = captureClient.GetBuffer(
                out int frames,
                out AudioClientBufferFlags flags,
                out long devicePosition,
                out long qpcPosition);
            try
            {
                int bytes = frames * bytesPerFrame;
                if (_buffer.Length < bytes) _buffer = new byte[bytes];
                if ((flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero)
                    Array.Clear(_buffer, 0, bytes);
                else
                    Marshal.Copy(data, _buffer, 0, bytes);

                DataAvailable?.Invoke(this, new WasapiCapturePacket(
                    _buffer,
                    bytes,
                    WaveFormat,
                    unchecked((ulong)devicePosition),
                    unchecked((ulong)qpcPosition),
                    (flags & AudioClientBufferFlags.DataDiscontinuity) != 0,
                    (flags & AudioClientBufferFlags.TimestampError) != 0));
            }
            finally
            {
                captureClient.ReleaseBuffer(frames);
            }
            packetFrames = captureClient.GetNextPacketSize();
        }
    }

    internal void StopRecording()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            thread = _captureThread;
            _captureThread = null;
            cts = _cts;
            _cts = null;
        }
        try { cts?.Cancel(); } catch { }
        if (thread != null && thread != Thread.CurrentThread) thread.Join(2000);
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopRecording();
        try { _captureClient?.Dispose(); } catch { }
        _captureClient = null;
        try { _audioClient.Dispose(); } catch { }
    }
}
