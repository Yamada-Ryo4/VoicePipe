namespace VoicePipe.Audio;

/// <summary>
/// Completed-pipeline interval totals, independent of native/reference epochs. State and source
/// describe the latest observation; events and reset reasons describe only this reporting interval.
/// EpochFrames counts completed frames since the last diagnostic reset or generation change.
/// </summary>
internal readonly record struct PipelineDiagnosticSnapshot(
    int Generation,
    long EpochFrames,
    long Frames,
    long MissingFrames,
    long RecoveringFrames,
    long SilentFrames,
    long BypassFrames,
    long Transitions,
    string ReferenceState,
    int MissingRunFrames,
    float AecWet,
    bool DenoiseEnabled,
    double MicEnergy,
    double PostAecEnergy,
    double OutputEnergy,
    long AecResets,
    string? LastResetReason,
    long ReferenceReads,
    string? SourceId,
    string? SourceName,
    int BufferedFrames,
    long SourceChanges,
    long RouteChanges,
    RenderReferenceEvents Events)
{
    internal bool HasActivity => Frames > 0 || AecResets > 0 || ReferenceReads > 0;
}

/// <summary>Lossless interval health counters and bounded, discardable passive native diagnostics.</summary>
internal sealed class AecDiagnostics : IDisposable
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private const int CapacityFrames = 128;
    private readonly object _sync = new();
    private readonly object _pipelineSync = new();
    private readonly float[] _reference = new float[FrameSize * CapacityFrames];
    private readonly float[] _microphone = new float[FrameSize * CapacityFrames];
    private readonly Timer? _timer;
    private int _writeFrame;
    private int _count;
    // Generation and disposal are written under BOTH locks, read under either.
    // Whenever both locks are needed, the only order is _sync -> _pipelineSync.
    private int _generation;
    private bool _disposed;
    private long _epoch;
    private double _micEnergy;
    private double _renderEnergy;
    private double _outputEnergy;
    private int _energyFrames;
    private int _analyzing;

    // Everything below is protected by _pipelineSync, never discarded on contention or reset.
    private double _pipelineMicEnergy;
    private double _pipelinePostAecEnergy;
    private double _pipelineOutputEnergy;
    private long _pipelineFrames;
    private long _epochFrames;
    private long _missingFrames;
    private long _recoveringFrames;
    private long _silentFrames;
    private long _bypassFrames;
    private long _transitions;
    private string _referenceState = "Unavailable";
    private int _missingRun;
    private float _wet;
    private bool _denoiseEnabled;
    private long _aecResets;
    private string? _lastResetReason;
    private long _referenceReads;
    private string? _sourceId;
    private string? _sourceName;
    private int _bufferedFrames;
    private long _sourceChanges;
    private long _routeChanges;
    private RenderReferenceEvents _referenceEvents;

    internal AecDiagnostics(bool automaticReporting = true)
    {
        if (automaticReporting)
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
        // Only scalar additions/state updates run under the small interval lock.
        double micEnergy = 0, postAecEnergy = 0, outputEnergy = 0;
        for (int i = 0; i < FrameSize; i++)
        {
            micEnergy += microphone[i] * microphone[i];
            postAecEnergy += postAec[i] * postAec[i];
            float sample = output[outputOffset + i];
            outputEnergy += sample * sample;
        }

        lock (_pipelineSync)
        {
            if (_disposed) return;
            if (_generation == generation)
            {
                RecordPipelineLocked(micEnergy, postAecEnergy, outputEnergy,
                    referenceState, missingRun, usesAec, wet, denoiseEnabled);
                return;
            }
        }

        // Release the interval lock before taking the history lock. Recheck generation
        // there, then keep it stable until the completed frame has been counted.
        lock (_sync)
        {
            if (_disposed) return;
            if (_generation != generation) ResetLocked(generation);
            lock (_pipelineSync)
                RecordPipelineLocked(micEnergy, postAecEnergy, outputEnergy,
                    referenceState, missingRun, usesAec, wet, denoiseEnabled);
        }
    }

    private void RecordPipelineLocked(double micEnergy, double postAecEnergy, double outputEnergy,
        string referenceState, int missingRun, bool usesAec, float wet, bool denoiseEnabled)
    {
        if (_referenceState != referenceState) _transitions++;
        _referenceState = referenceState;
        _missingRun = missingRun;
        _wet = wet;
        _denoiseEnabled = denoiseEnabled;
        if (referenceState.StartsWith("Missing", StringComparison.Ordinal) ||
            referenceState is "Unavailable" or "Recovering") _missingFrames++;
        if (referenceState == "Recovering") _recoveringFrames++;
        if (referenceState == "Silent") _silentFrames++;
        if (!usesAec) _bypassFrames++;
        _pipelineMicEnergy += micEnergy;
        _pipelinePostAecEnergy += postAecEnergy;
        _pipelineOutputEnergy += outputEnergy;
        _pipelineFrames++;
        _epochFrames++;
    }

    // Call only when the native echo canceller is actually reset; diagnostic generation
    // resets and reference reads must not manufacture native-reset counts.
    internal void RecordAecReset(string reason)
    {
        lock (_pipelineSync)
        {
            if (_disposed) return;
            _aecResets++;
            _lastResetReason = reason;
        }
    }

    internal void RecordReferenceRead(AecReferenceReadDiagnostics info)
    {
        lock (_pipelineSync)
        {
            if (_disposed) return;
            _referenceReads++;
            _sourceId = info.SourceId;
            _sourceName = info.SourceName;
            _bufferedFrames = info.BufferedFrames;
            // These are consumed PER-READ deltas, including empty reads, not provider totals.
            _sourceChanges += info.SourceChanges;
            _routeChanges += info.RouteChanges;
            var events = info.Events;
            bool hasEvent = events != default;
            _referenceEvents = new RenderReferenceEvents(
                NativeDiscontinuities: _referenceEvents.NativeDiscontinuities + events.NativeDiscontinuities,
                PositionGaps: _referenceEvents.PositionGaps + events.PositionGaps,
                TimestampAnomalies: _referenceEvents.TimestampAnomalies + events.TimestampAnomalies,
                Overflows: _referenceEvents.Overflows + events.Overflows,
                UnreliableTimestamps: _referenceEvents.UnreliableTimestamps + events.UnreliableTimestamps,
                DroppedFrames: _referenceEvents.DroppedFrames + events.DroppedFrames,
                LastIssue: hasEvent ? events.LastIssue : _referenceEvents.LastIssue,
                DevicePositionDelta: hasEvent ? events.DevicePositionDelta : _referenceEvents.DevicePositionDelta,
                QpcDelta100Ns: hasEvent ? events.QpcDelta100Ns : _referenceEvents.QpcDelta100Ns);
        }
    }

    internal void Reset(int generation)
    {
        lock (_sync)
        {
            if (_disposed) return;
            ResetLocked(generation);
        }
    }

    // Caller holds _sync; native history and the shared epoch change atomically for both readers.
    private void ResetLocked(int generation)
    {
        lock (_pipelineSync)
        {
            _generation = generation;
            _epoch++;
            _writeFrame = 0;
            _count = 0;
            _micEnergy = _renderEnergy = _outputEnergy = 0;
            _energyFrames = 0;
            _epochFrames = 0;
            // Never clear interval totals or overwrite the last observed pipeline/source state.
        }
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
            long epoch;
            double micEnergy, renderEnergy, outputEnergy;
            lock (_sync)
            {
                if (_disposed || _energyFrames == 0) return;
                count = _count;
                generation = _generation;
                epoch = _epoch;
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
                if (_disposed || _epoch != epoch) return;
            Serilog.Log.Information(
                "AEC diagnostic: Generation={Generation} MicRmsDb={Mic} ReferenceRmsDb={Reference} OutputRmsDb={Output} InputOutputAttenuationDb={Attenuation} MicAndReferenceActive={Activity} PassiveCorrelation={Correlation} PassiveLagMs={Lag} Frames={Frames} Scope=NativeEpoch",
                generation, micDb, renderDb, outputDb, micDb - outputDb,
                micDb > -50 && renderDb > -50, correlation.BestAbsoluteCorrelation, correlation.BestLagMs, frames);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "AEC background diagnostic skipped");
        }
        finally { Volatile.Write(ref _analyzing, 0); }
    }

    internal PipelineDiagnosticSnapshot TakePipelineSnapshot()
    {
        lock (_pipelineSync)
        {
            if (_disposed) return default;
            var snapshot = new PipelineDiagnosticSnapshot(_generation, _epochFrames, _pipelineFrames,
                _missingFrames, _recoveringFrames, _silentFrames, _bypassFrames, _transitions,
                _referenceState, _missingRun, _wet, _denoiseEnabled,
                _pipelineMicEnergy, _pipelinePostAecEnergy, _pipelineOutputEnergy,
                _aecResets, _lastResetReason, _referenceReads, _sourceId, _sourceName, _bufferedFrames,
                _sourceChanges, _routeChanges, _referenceEvents);
            _pipelineMicEnergy = _pipelinePostAecEnergy = _pipelineOutputEnergy = 0;
            _pipelineFrames = _missingFrames = _recoveringFrames = _silentFrames = _bypassFrames = _transitions = 0;
            _aecResets = _referenceReads = _sourceChanges = _routeChanges = 0;
            _referenceEvents = default;
            _lastResetReason = null;
            return snapshot;
        }
    }

    private void LogPipelineState()
    {
        var s = TakePipelineSnapshot();
        if (!s.HasActivity) return;
        Serilog.Log.Information(
            "AEC transition: Generation={Generation} ReferenceState={State} MissingRunFrames={MissingRun} MissingFrames={Missing} SilentFrames={Silent} BypassFrames={Bypass} Transitions={Transitions} AecWet={Wet} DenoiseEnabled={Denoise} MicRmsDb={Mic} PostAecRmsDb={PostAec} FinalMicRmsDb={FinalMic} Frames={Frames} RecoveringFrames={Recovering} EpochFrames={EpochFrames} Scope=ReportingInterval",
            s.Generation, s.ReferenceState, s.MissingRunFrames, s.MissingFrames, s.SilentFrames,
            s.BypassFrames, s.Transitions, s.AecWet, s.DenoiseEnabled, ToDb(s.MicEnergy, s.Frames),
            ToDb(s.PostAecEnergy, s.Frames), ToDb(s.OutputEnergy, s.Frames), s.Frames, s.RecoveringFrames, s.EpochFrames);
        Serilog.Log.Information(
            "AEC reference health: SourceId={SourceId} SourceName={SourceName} BufferedFrames={BufferedFrames} Reads={Reads} AecResetCalls={Resets} LastResetReason={ResetReason} SourceChanges={SourceChanges} RouteChanges={RouteChanges} NativeDiscontinuities={NativeDiscontinuities} PositionGaps={PositionGaps} TimestampAnomalies={TimestampAnomalies} Overflows={Overflows} UnreliableTimestamps={UnreliableTimestamps} DroppedFrames={DroppedFrames} LastIssue={LastIssue} DevicePositionDelta={PositionDelta} QpcDelta100Ns={QpcDelta} Scope=ReportingInterval",
            s.SourceId, s.SourceName, s.BufferedFrames, s.ReferenceReads, s.AecResets, s.LastResetReason,
            s.SourceChanges, s.RouteChanges, s.Events.NativeDiscontinuities, s.Events.PositionGaps,
            s.Events.TimestampAnomalies, s.Events.Overflows, s.Events.UnreliableTimestamps,
            s.Events.DroppedFrames, s.Events.LastIssue, s.Events.DevicePositionDelta, s.Events.QpcDelta100Ns);
    }

    private static double ToDb(double energy, long frames)
        => energy > 0 && frames > 0 ? 10 * Math.Log10(energy / frames / FrameSize) : -120;

    public void Dispose()
    {
        lock (_sync)
        lock (_pipelineSync) _disposed = true;
        _timer?.Dispose();
    }
}
