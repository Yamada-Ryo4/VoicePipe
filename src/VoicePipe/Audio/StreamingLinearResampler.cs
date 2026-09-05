namespace VoicePipe.Audio;

/// <summary>Packet-continuous linear resampler with persistent phase/history.</summary>
internal sealed class StreamingLinearResampler
{
    private readonly int _channels;
    private readonly double _sourceFramesPerOutputFrame;
    private readonly bool _downsampling;
    private readonly float[]? _fir;
    private readonly float[]? _firHistory;
    private double _nextSourcePosition;
    private long _sourceFramesSeen;
    private readonly float[] _previous;
    private bool _hasPrevious;
    private float[] _filteredInput = new float[4096];
    private float[] _outputBuffer = new float[4096];

    public float[] OutputBuffer => _outputBuffer;
    /// <summary>Absolute source-frame position of the next output sample.</summary>
    public double NextOutputSourcePosition => _nextSourcePosition;
    public long SourceFramesSeen => _sourceFramesSeen;

    public StreamingLinearResampler(int sourceRate, int targetRate, int channels = 1)
    {
        if (sourceRate <= 0 || targetRate <= 0 || channels <= 0) throw new ArgumentOutOfRangeException();
        _channels = channels;
        _sourceFramesPerOutputFrame = (double)sourceRate / targetRate;
        _downsampling = sourceRate > targetRate;
        _previous = new float[channels];
        if (_downsampling)
        {
            // 63-tap Blackman-windowed sinc, cutoff below destination Nyquist.
            _fir = BuildLowPass(63, 0.45 * targetRate / sourceRate);
            _firHistory = new float[_fir.Length * channels];
        }
    }

    public int Process(float[] input, int count)
    {
        if (input == null) throw new ArgumentNullException(nameof(input));
        if (count < 0 || count > input.Length || count % _channels != 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return 0;
        int frames = count / _channels;
        var source = input;
        if (_downsampling)
        {
            EnsureFilteredCapacity(count);
            for (int frame = 0; frame < frames; frame++)
                for (int ch = 0; ch < _channels; ch++)
                    _filteredInput[frame * _channels + ch] = Filter(input[frame * _channels + ch], ch);
            source = _filteredInput;
        }

        long start = _sourceFramesSeen, end = start + frames - 1L;
        int outputFrames = 0;
        while (_nextSourcePosition <= end)
        {
            long leftIndex = (long)Math.Floor(_nextSourcePosition);
            long rightIndex = leftIndex + 1;
            if (leftIndex < start && (!_hasPrevious || leftIndex != start - 1)) break;
            if (rightIndex > end && _nextSourcePosition > leftIndex) break;
            EnsureOutputCapacity((outputFrames + 1) * _channels);
            float fraction = (float)(_nextSourcePosition - leftIndex);
            for (int ch = 0; ch < _channels; ch++)
            {
                float left = leftIndex < start ? _previous[ch] : source[(leftIndex - start) * _channels + ch];
                float right = rightIndex > end ? left : source[(rightIndex - start) * _channels + ch];
                _outputBuffer[outputFrames * _channels + ch] = left + (right - left) * fraction;
            }
            outputFrames++;
            _nextSourcePosition += _sourceFramesPerOutputFrame;
        }
        for (int ch = 0; ch < _channels; ch++) _previous[ch] = source[(frames - 1) * _channels + ch];
        _hasPrevious = true;
        _sourceFramesSeen += frames;
        return outputFrames * _channels;
    }

    private float Filter(float sample, int channel)
    {
        var coefficients = _fir!; var history = _firHistory!; int taps = coefficients.Length;
        int baseIndex = channel * taps;
        for (int i = taps - 1; i > 0; i--) history[baseIndex + i] = history[baseIndex + i - 1];
        history[baseIndex] = sample;
        float sum = 0;
        for (int i = 0; i < taps; i++) sum += coefficients[i] * history[baseIndex + i];
        return sum;
    }

    private static float[] BuildLowPass(int taps, double normalizedCutoff)
    {
        var result = new float[taps]; int mid = taps / 2; double sum = 0;
        for (int i = 0; i < taps; i++)
        {
            double n = i - mid;
            double sinc = n == 0 ? 2 * normalizedCutoff : Math.Sin(2 * Math.PI * normalizedCutoff * n) / (Math.PI * n);
            double x = 2 * Math.PI * i / (taps - 1);
            double blackman = .42 - .5 * Math.Cos(x) + .08 * Math.Cos(2 * x);
            result[i] = (float)(sinc * blackman); sum += result[i];
        }
        for (int i = 0; i < taps; i++) result[i] = (float)(result[i] / sum);
        return result;
    }

    public void Reset()
    {
        _nextSourcePosition = 0; _sourceFramesSeen = 0; Array.Clear(_previous); Array.Clear(_firHistory ?? Array.Empty<float>()); _hasPrevious = false;
    }
    private void EnsureFilteredCapacity(int needed) { if (_filteredInput.Length < needed) Array.Resize(ref _filteredInput, Math.Max(needed, _filteredInput.Length * 2)); }
    private void EnsureOutputCapacity(int needed) { if (_outputBuffer.Length < needed) Array.Resize(ref _outputBuffer, Math.Max(needed, _outputBuffer.Length * 2)); }
}
