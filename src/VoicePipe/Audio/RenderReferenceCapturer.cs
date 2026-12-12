using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoicePipe.Audio;

/// <summary>Captures one routed physical render endpoint, retaining its first two channels.</summary>
internal sealed class RenderReferenceCapturer : IDisposable
{
    private readonly MMDevice? _device;
    private readonly RenderReferenceChannel _channel;
    private TimestampedWasapiCapture? _capture;
    private float[] _floatBuffer = new float[8192];
    private float[] _left = new float[4096];
    private float[] _right = new float[4096];
    private float[] _interleaved = new float[8192];
    private StreamingLinearResampler? _leftResampler;
    private StreamingLinearResampler? _rightResampler;
    private int _sourceRate;
    private long _outputFramesProduced;
    private long _sourceFramesProcessed;
    private RenderPacketContinuity _packetContinuity;
    private RenderReferenceEvents _pendingSourceEvents;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal event EventHandler<string>? CaptureStopped;

    public RenderReferenceCapturer(MMDevice device, RenderReferenceChannel channel)
    {
        _device = device;
        _channel = channel;
    }

    internal RenderReferenceCapturer(RenderReferenceChannel channel) => _channel = channel;

    public void Start()
    {
        if (IsDisposed || _capture != null) return;
        if (_device == null) throw new InvalidOperationException("No render endpoint was supplied.");
        var capture = new TimestampedWasapiCapture(_device, loopback: true);
        if (capture.WaveFormat.Channels is < 1 or > 2)
        {
            capture.Dispose();
            throw new NotSupportedException("AEC render requires a mono or stereo endpoint; configure the selected playback device as stereo.");
        }
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;
        _capture = capture;
        capture.StartRecording();
    }

    private void OnDataAvailable(object? sender, WasapiCapturePacket packet) => ProcessPacket(packet);

    internal void ProcessPacket(WasapiCapturePacket packet)
    {
        if (IsDisposed || packet.BytesRecorded <= 0) return;
        int sampleCount = ConvertToFloat(packet.Buffer, packet.BytesRecorded, packet.Format);
        int sourceChannels = packet.Format.Channels;
        int sourceFrames = sourceChannels <= 0 ? 0 : sampleCount / sourceChannels;
        if (sourceFrames == 0) return;
        if (sourceChannels > 2)
        {
            CaptureStopped?.Invoke(this, $"Unsupported render channel count: {sourceChannels}");
            return;
        }

        // A mono endpoint has one real render signal, duplicated only to honor the stable stereo native contract.
        // For 2+ channels retain the physical L/R pair; do not average an unknown surround layout.
        EnsureSourceScratch(sourceFrames);
        for (int i = 0; i < sourceFrames; i++)
        {
            _left[i] = _floatBuffer[i * sourceChannels];
            _right[i] = sourceChannels == 1 ? _left[i] : _floatBuffer[i * sourceChannels + 1];
        }

        bool discontinuity = packet.HasDiscontinuity;
        bool formatChanged = _sourceRate != 0 && _sourceRate != packet.Format.SampleRate;
        if (formatChanged) _packetContinuity = default;
        var sourceEvents = _packetContinuity.Observe(sourceFrames, packet.Format.SampleRate,
            packet.DevicePosition, packet.QpcPosition100Ns, !packet.HasTimestampError, discontinuity);
        if (formatChanged)
            sourceEvents = sourceEvents with { PositionGaps = sourceEvents.PositionGaps + 1,
                LastIssue = sourceEvents.LastIssue | RenderReferenceIssue.DevicePositionGap };
        _pendingSourceEvents = RenderPacketContinuity.Accumulate(_pendingSourceEvents, sourceEvents);
        if (packet.Format.SampleRate == AudioFormat.SampleRate)
        {
            _sourceRate = packet.Format.SampleRate;
            _leftResampler = _rightResampler = null;
            EnsureInterleaved(sourceFrames);
            Interleave(sourceFrames, _left, _right);
            _channel.WriteInterleaved(_interleaved, sourceFrames * 2, 2,
                packet.DevicePosition, packet.QpcPosition100Ns, !packet.HasTimestampError && packet.QpcPosition100Ns != 0,
                discontinuity, _pendingSourceEvents);
            _pendingSourceEvents = default;
            return;
        }
        if (_leftResampler == null || formatChanged || sourceEvents.NativeDiscontinuities > 0 || sourceEvents.PositionGaps > 0)
        {
            _leftResampler = new StreamingLinearResampler(packet.Format.SampleRate, AudioFormat.SampleRate);
            _rightResampler = new StreamingLinearResampler(packet.Format.SampleRate, AudioFormat.SampleRate);
            _sourceRate = packet.Format.SampleRate;
            _outputFramesProduced = 0;
            _sourceFramesProcessed = 0;
        }

        // The resampler phase is cumulative while WASAPI QPC is packet-relative.
        // Capture the phase before Process advances it, then translate it into this packet's QPC origin.
        double outputSourcePosition = _leftResampler.NextOutputSourcePosition;
        int outputFrames = _leftResampler.Process(_left, sourceFrames);
        outputFrames = Math.Min(outputFrames, _rightResampler!.Process(_right, sourceFrames));
        long packetSourceStart = _sourceFramesProcessed;
        _sourceFramesProcessed += sourceFrames;
        if (outputFrames == 0) return;
        EnsureInterleaved(outputFrames);
        Interleave(outputFrames, _leftResampler.OutputBuffer, _rightResampler.OutputBuffer);

        // Source device positions are in source-rate frames; the FIFO timeline is explicitly 48 kHz.
        ulong outputPosition = unchecked((ulong)_outputFramesProduced);
        _outputFramesProduced += outputFrames;
        double sourceOffsetFrames = outputSourcePosition - packetSourceStart;
        long qpcOffset100Ns = (long)Math.Round(sourceOffsetFrames * 10_000_000d / packet.Format.SampleRate);
        ulong outputQpc = qpcOffset100Ns >= 0
            ? packet.QpcPosition100Ns + (ulong)qpcOffset100Ns
            : packet.QpcPosition100Ns >= (ulong)-qpcOffset100Ns ? packet.QpcPosition100Ns - (ulong)-qpcOffset100Ns : 0;
        _channel.WriteInterleaved(_interleaved, outputFrames * 2, 2,
            outputPosition, outputQpc, !packet.HasTimestampError && packet.QpcPosition100Ns != 0,
            discontinuity, _pendingSourceEvents);
        _pendingSourceEvents = default;
    }

    private void Interleave(int frames, float[] left, float[] right)
    {
        for (int i = 0; i < frames; i++)
        {
            _interleaved[i * 2] = left[i];
            _interleaved[i * 2 + 1] = right[i];
        }
    }

    private void EnsureSourceScratch(int frames)
    {
        if (_left.Length < frames) _left = new float[frames];
        if (_right.Length < frames) _right = new float[frames];
    }

    private void EnsureInterleaved(int frames)
    {
        if (_interleaved.Length < frames * 2) _interleaved = new float[frames * 2];
    }

    private int ConvertToFloat(byte[] input, int bytes, WaveFormat format)
    {
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0) return 0;
        int count = bytes / bytesPerSample;
        if (_floatBuffer.Length < count) _floatBuffer = new float[count];
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            Buffer.BlockCopy(input, 0, _floatBuffer, 0, bytes);
            return count;
        }
        switch (format.BitsPerSample)
        {
            case 16:
                for (int i = 0; i < count; i++) _floatBuffer[i] = BitConverter.ToInt16(input, i * 2) / 32768f;
                break;
            case 24:
                for (int i = 0; i < count; i++)
                {
                    int offset = i * 3;
                    int value = (input[offset] << 8) | (input[offset + 1] << 16) | (input[offset + 2] << 24);
                    _floatBuffer[i] = (value >> 8) / 8388608f;
                }
                break;
            case 32:
                for (int i = 0; i < count; i++) _floatBuffer[i] = BitConverter.ToInt32(input, i * 4) / 2147483648f;
                break;
            default:
                return 0;
        }
        return count;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (IsDisposed) return;
        string message = e.Exception?.Message ?? "render loopback stopped";
        Serilog.Log.Warning(e.Exception, "Render reference capture stopped Device={Device}", _channel.DeviceName);
        CaptureStopped?.Invoke(this, message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var capture = Interlocked.Exchange(ref _capture, null);
        if (capture != null)
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            try { capture.StopRecording(); } catch { }
            try { capture.Dispose(); } catch { }
        }
        try { _device?.Dispose(); } catch { }
    }
}
