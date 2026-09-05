namespace VoicePipe.Audio;

/// <summary>有界、可丢弃的诊断快照；分析和日志不占用采集线程。</summary>
internal sealed class AecDiagnostics : IDisposable
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private const int CapacityFrames = 128;
    private readonly object _sync = new();
    private readonly float[] _reference = new float[FrameSize * CapacityFrames];
    private readonly float[] _microphone = new float[FrameSize * CapacityFrames];
    private readonly Timer _timer;
    private int _writeFrame;
    private int _count;
    private int _generation;
    private double _micEnergy;
    private double _renderEnergy;
    private double _outputEnergy;
    private int _energyFrames;
    private int _analyzing;
    private bool _disposed;
    private double _pipelineMicEnergy;
    private double _pipelinePostAecEnergy;
    private double _pipelineOutputEnergy;
    private int _pipelineFrames;
    private int _missingFrames;
    private int _silentFrames;
    private int _bypassFrames;
    private int _transitions;
    private string _referenceState = "Unavailable";
    private int _missingRun;
    private float _wet;
    private bool _denoiseEnabled;

    internal AecDiagnostics()
    {
        _timer = new Timer(_ => Analyze(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    internal void Push(float[] microphone, float[] reference, float[] output, int channels, int generation)
    {
        if (!Monitor.TryEnter(_sync)) return;
        try
        {
            if (_disposed) return;
            if (_generation != generation) ResetLocked(generation);
            int offset = _writeFrame * FrameSize;
            for (int i = 0; i < FrameSize; i++)
            {
                float m = microphone[i];
                _microphone[offset + i] = m;
                // A single channel is for passive correlation only; native AEC receives all render channels.
                _reference[offset + i] = reference[i * channels];
                _micEnergy += m * m;
                _outputEnergy += output[i] * output[i];
                for (int c = 0; c < channels; c++)
                {
                    float r = reference[i * channels + c];
                    _renderEnergy += r * r / channels;
                }
            }
            _writeFrame = (_writeFrame + 1) % CapacityFrames;
            _count = Math.Min(_count + 1, CapacityFrames);
            _energyFrames++;
        }
        finally { Monitor.Exit(_sync); }
    }

    internal void PushPipeline(float[] microphone, float[] postAec, float[] output, int outputOffset,
        int generation, string referenceState, int missingRun, bool usesAec, float wet, bool denoiseEnabled)
    {
        if (!Monitor.TryEnter(_sync)) return;
        try
        {
            if (_disposed) return;
            if (_generation != generation) ResetLocked(generation);
            if (_referenceState != referenceState) _transitions++;
            _referenceState = referenceState;
            _missingRun = missingRun;
            _wet = wet;
            _denoiseEnabled = denoiseEnabled;
            if (referenceState.StartsWith("Missing", StringComparison.Ordinal) || referenceState == "Unavailable") _missingFrames++;
            if (referenceState == "Silent") _silentFrames++;
            if (!usesAec) _bypassFrames++;
            for (int i = 0; i < FrameSize; i++)
            {
                _pipelineMicEnergy += microphone[i] * microphone[i];
                _pipelinePostAecEnergy += postAec[i] * postAec[i];
                float sample = output[outputOffset + i];
                _pipelineOutputEnergy += sample * sample;
            }
            _pipelineFrames++;
        }
        finally { Monitor.Exit(_sync); }
    }

    internal void Reset(int generation)
    {
        lock (_sync) ResetLocked(generation);
    }

    private void ResetLocked(int generation)
    {
        _generation = generation;
        _writeFrame = 0;
        _count = 0;
        _micEnergy = _renderEnergy = _outputEnergy = 0;
        _energyFrames = 0;
        _pipelineMicEnergy = _pipelinePostAecEnergy = _pipelineOutputEnergy = 0;
        _pipelineFrames = _missingFrames = _silentFrames = _bypassFrames = _transitions = 0;
        _referenceState = "Unavailable";
        _missingRun = 0;
    }

    private void Analyze()
    {
        if (Interlocked.Exchange(ref _analyzing, 1) != 0) return;
        try
        {
            LogPipelineState();
            var microphone = new float[_microphone.Length];
            var reference = new float[_reference.Length];
            int count, generation, frames;
            double micEnergy, renderEnergy, outputEnergy;
            lock (_sync)
            {
                if (_disposed || _energyFrames == 0) return;
                count = _count;
                generation = _generation;
                frames = _energyFrames;
                micEnergy = _micEnergy;
                renderEnergy = _renderEnergy;
                outputEnergy = _outputEnergy;
                int first = (_writeFrame - count + CapacityFrames) % CapacityFrames;
                for (int i = 0; i < count; i++)
                {
                    int offset = ((first + i) % CapacityFrames) * FrameSize;
                    Array.Copy(_microphone, offset, microphone, i * FrameSize, FrameSize);
                    Array.Copy(_reference, offset, reference, i * FrameSize, FrameSize);
                }
                _micEnergy = _renderEnergy = _outputEnergy = 0;
                _energyFrames = 0;
            }
            var analyzer = new DelayedReferenceCorrelationAnalyzer();
            var m = new float[FrameSize];
            var r = new float[FrameSize];
            for (int i = 0; i < count; i++)
            {
                Array.Copy(microphone, i * FrameSize, m, 0, FrameSize);
                Array.Copy(reference, i * FrameSize, r, 0, FrameSize);
                analyzer.PushFrame(r, m);
            }
            var correlation = analyzer.Analyze();
            double micDb = ToDb(micEnergy, frames);
            double renderDb = ToDb(renderEnergy, frames);
            double outputDb = ToDb(outputEnergy, frames);
            lock (_sync)
                if (_disposed || _generation != generation) return;
            Serilog.Log.Information(
                "AEC diagnostic: Generation={Generation} MicRmsDb={Mic} ReferenceRmsDb={Reference} OutputRmsDb={Output} InputOutputAttenuationDb={Attenuation} MicAndReferenceActive={Activity} PassiveCorrelation={Correlation} PassiveLagMs={Lag} Frames={Frames}",
                generation, micDb, renderDb, outputDb, micDb - outputDb,
                micDb > -50 && renderDb > -50, correlation.BestAbsoluteCorrelation, correlation.BestLagMs, frames);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "AEC background diagnostic skipped");
        }
        finally { Volatile.Write(ref _analyzing, 0); }
    }

    private void LogPipelineState()
    {
        int frames, missing, silent, bypass, transitions, generation, missingRun;
        double mic, postAec, output;
        string state;
        float wet;
        bool denoise;
        lock (_sync)
        {
            if (_disposed || _pipelineFrames == 0) return;
            frames = _pipelineFrames;
            missing = _missingFrames;
            silent = _silentFrames;
            bypass = _bypassFrames;
            transitions = _transitions;
            generation = _generation;
            missingRun = _missingRun;
            state = _referenceState;
            wet = _wet;
            denoise = _denoiseEnabled;
            mic = ToDb(_pipelineMicEnergy, frames);
            postAec = ToDb(_pipelinePostAecEnergy, frames);
            output = ToDb(_pipelineOutputEnergy, frames);
            _pipelineMicEnergy = _pipelinePostAecEnergy = _pipelineOutputEnergy = 0;
            _pipelineFrames = _missingFrames = _silentFrames = _bypassFrames = _transitions = 0;
        }
        Serilog.Log.Information(
            "AEC transition: Generation={Generation} ReferenceState={State} MissingRunFrames={MissingRun} MissingFrames={Missing} SilentFrames={Silent} BypassFrames={Bypass} Transitions={Transitions} AecWet={Wet} DenoiseEnabled={Denoise} MicRmsDb={Mic} PostAecRmsDb={PostAec} FinalMicRmsDb={FinalMic} Frames={Frames}",
            generation, state, missingRun, missing, silent, bypass, transitions, wet, denoise, mic, postAec, output, frames);
    }

    private static double ToDb(double energy, int frames)
        => energy > 0 ? 10 * Math.Log10(energy / frames / FrameSize) : -120;

    public void Dispose()
    {
        lock (_sync) _disposed = true;
        _timer.Dispose();
    }
}
