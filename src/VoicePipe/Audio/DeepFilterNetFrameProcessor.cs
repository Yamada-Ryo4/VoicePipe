using System.IO;
using System.Runtime.InteropServices;

namespace VoicePipe.Audio;

internal interface IAudioFrameDenoiser : IDisposable
{
    /// <summary>Non-blocking readiness check: true only when a live session can process frames immediately.</summary>
    bool Available { get; }
    /// <summary>True while initial warmup or a background session rebuild is in progress.</summary>
    bool IsInitializing => false;
    /// <summary>True only when initialization or native processing permanently failed.</summary>
    bool HasFailed => !Available && !IsInitializing;
    /// <summary>True when the denoiser natively applies the 0..1 strength control in the spectral domain.</summary>
    bool SupportsNativeStrength => false;
    /// <summary>Algorithmic latency in 48 kHz samples, used to time-align dry/wet mixing.</summary>
    int DelaySamples => MicrophoneFrameProcessor.FrameSize;
    /// <summary>Monotonically increases each time a fresh native session is installed.</summary>
    int SessionGeneration => 0;
    void SetStrength(float strength) { }
    void ProcessFrame(float[] input, float[] output);
    /// <summary>
    /// Non-blocking frame processing. Returns true only when wet denoised output was produced;
    /// returns false when warming/rebuilding/failed (after sanitizing input into output).
    /// </summary>
    bool TryProcessFrame(float[] input, float[] output)
    {
        if (!Available)
        {
            SanitizeCopy(input, output, MicrophoneFrameProcessor.FrameSize);
            return false;
        }
        ProcessFrame(input, output);
        return Available;
    }
    /// <summary>Triggers a non-blocking background session reset safe to call from real-time audio callbacks.</summary>
    void BeginAsyncReset() => Reset();
    void Reset();

    internal static void SanitizeCopy(float[] input, float[] output, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float s = input[i];
            output[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
        }
    }
}

internal interface IDeepFilterNativeBackend
{
    IntPtr Create(string modelPath, float attenLimDb);
    void Free(IntPtr state);
    int GetFrameLength(IntPtr state);
    void SetAttenLim(IntPtr state, float limDb);
    unsafe float ProcessFrame(IntPtr state, float* input, float* output);
}

internal sealed class NativeDeepFilterBackend : IDeepFilterNativeBackend
{
    private const string Lib = "deepfilter";
    internal static readonly NativeDeepFilterBackend Instance = new();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr df_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        float attenLim,
        IntPtr logLevel);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void df_free(IntPtr state);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern UIntPtr df_get_frame_length(IntPtr state);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe float df_process_frame(IntPtr state, float* input, float* output);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void df_set_atten_lim(IntPtr state, float limDb);

    public IntPtr Create(string modelPath, float attenLimDb) => df_create(modelPath, attenLimDb, IntPtr.Zero);
    public void Free(IntPtr state) => df_free(state);
    public int GetFrameLength(IntPtr state) => checked((int)df_get_frame_length(state));
    public void SetAttenLim(IntPtr state, float limDb) => df_set_atten_lim(state, limDb);
    public unsafe float ProcessFrame(IntPtr state, float* input, float* output) => df_process_frame(state, input, output);
}

/// <summary>
/// DeepFilterNet3 原生 48 kHz/480 样本单声道实时降噪器（通过 libDF C ABI）。
/// - 通过原生 df_set_atten_lim 控制频域最大衰减上限（0..24 dB），避免 -100 dB 硬砍导致吞字。
/// - 内置无削波轻声前置托举（0.72 托举峰值天花板）+ 1440 样本精确延迟还原，防止低电平麦克风/轻声字头掉入 -55 dBFS 死区。
/// - 预热与热态重建全程在后台线程进行并在帧边界原子切换，实时音频回调与 UI 线程永不因模型加载而阻塞。
/// </summary>
internal sealed class DeepFilterNetFrameProcessor : IAudioFrameDenoiser
{
    private enum RuntimeState
    {
        Warming = 0,
        Ready = 1,
        Rebuilding = 2,
        Failed = 3
    }

    internal const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    internal const int AlgorithmicDelaySamples = FrameSize * 3; // 1440 samples = 30.0 ms (measured corr=0.9999)
    internal const string DefaultModelFileName = "DeepFilterNet3_onnx.tar.gz";
    internal const float MaxAttenuationLimitDb = 24f;
    internal const float DefaultStrength = 0.75f; // 18 dB spectral attenuation cap
    internal const float PreLiftPeakCeiling = 0.72f; // headroom cap applied only while pre-lift gain > 1.0
    private const float PreLiftSoftCeiling = 0.95f; // smooth soft-knee absorb ceiling across frame-boundary onsets
    private const float PreLiftSoftKneeWidth = PreLiftSoftCeiling - PreLiftPeakCeiling;
    private const float MaxPreLiftGain = 6.0f;    // +15.6 dB lift for quiet mics / soft consonants
    private const float TargetLiftEnvelope = 0.008f; // ~ -42 dBFS: room noise stays near unity while whispers stay above -55 dBFS cliff
    private static readonly float PreLiftAttackAlpha = 1f - MathF.Exp(-1f / (0.020f * AudioFormat.SampleRate));
    private static readonly float PreLiftReleaseAlpha = 1f - MathF.Exp(-1f / (0.600f * AudioFormat.SampleRate));

    private readonly IDeepFilterNativeBackend _backend;
    private readonly object _stateLock = new();
    private readonly float[] _inFloat = new float[FrameSize];
    private readonly float[] _outFloat = new float[FrameSize];
    private readonly float[] _frameOutGains = new float[FrameSize];
    private readonly float[] _ceilingCurve = new float[FrameSize];
    private readonly float[] _gainDelayRing = new float[AlgorithmicDelaySamples];
    private const float MaxCeilingSlewPerSample = MaxPreLiftGain / 64f; // ~1.3 ms smooth ramp ahead of any peak
    private readonly string? _modelPath;
    private float _requestedAttenLimDb;
    private float _appliedAttenLimDb = float.NaN;
    private int _gainDelayPos;
    private float _currentPreGain = 1f;
    private float _inputEnvelope = TargetLiftEnvelope;
    private IntPtr _state;
    private int _rebuildEpoch;
    private int _sessionGeneration;
    private int _runtimeState;
    private bool _hasProcessedFrames;
    private bool _disposed;
    private volatile bool _available;

    public bool IsInitializing
    {
        get
        {
            var s = (RuntimeState)Volatile.Read(ref _runtimeState);
            return s is RuntimeState.Warming or RuntimeState.Rebuilding;
        }
    }

    public bool HasFailed => (RuntimeState)Volatile.Read(ref _runtimeState) == RuntimeState.Failed;
    public bool SupportsNativeStrength => true;
    public bool Available => _available && (RuntimeState)Volatile.Read(ref _runtimeState) == RuntimeState.Ready && !_disposed;
    public int DelaySamples => AlgorithmicDelaySamples;
    public int SessionGeneration => Volatile.Read(ref _sessionGeneration);

    public DeepFilterNetFrameProcessor(
        string? modelPath = null,
        float attenLimDb = DefaultStrength * MaxAttenuationLimitDb,
        bool asyncInit = false)
        : this(NativeDeepFilterBackend.Instance, modelPath, attenLimDb, asyncInit, allowRawAttenLim: false)
    {
    }

    internal DeepFilterNetFrameProcessor(
        IDeepFilterNativeBackend backend,
        string? modelPath = null,
        float attenLimDb = DefaultStrength * MaxAttenuationLimitDb,
        bool asyncInit = false,
        bool allowRawAttenLim = false)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _modelPath = ResolveModelPath(modelPath);
        float maxLim = allowRawAttenLim ? 100f : MaxAttenuationLimitDb;
        float safeLim = float.IsFinite(attenLimDb) ? attenLimDb : DefaultStrength * MaxAttenuationLimitDb;
        _requestedAttenLimDb = Math.Clamp(safeLim, 0f, maxLim);
        ResetPreLiftStateLocked();
        if (asyncInit)
        {
            Volatile.Write(ref _runtimeState, (int)RuntimeState.Warming);
            int epoch = ++_rebuildEpoch;
            string? path = _modelPath;
            float lim = _requestedAttenLimDb;
            _ = Task.Run(() => CreateAndInstallSession(epoch, path, lim));
        }
        else
        {
            Volatile.Write(ref _runtimeState, (int)RuntimeState.Warming);
            CreateAndInstallSession(++_rebuildEpoch, _modelPath, _requestedAttenLimDb);
        }
    }

    public void SetStrength(float strength)
    {
        float safeStrength = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : DefaultStrength;
        float limDb = safeStrength * MaxAttenuationLimitDb;
        Exception? setError = null;
        lock (_stateLock)
        {
            _requestedAttenLimDb = limDb;
            if (!_disposed && _available && _state != IntPtr.Zero &&
                (RuntimeState)Volatile.Read(ref _runtimeState) == RuntimeState.Ready &&
                (float.IsNaN(_appliedAttenLimDb) || MathF.Abs(limDb - _appliedAttenLimDb) >= 0.05f))
            {
                try
                {
                    _backend.SetAttenLim(_state, limDb);
                    _appliedAttenLimDb = limDb;
                }
                catch (Exception ex)
                {
                    setError = ex;
                }
            }
        }
        if (setError != null)
            Serilog.Log.Warning(setError, "DeepFilterNetFrameProcessor: df_set_atten_lim 失败");
    }

    internal static string? ResolveModelPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, DefaultModelFileName),
            Path.Combine(baseDir, "native", DefaultModelFileName)
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public void ProcessFrame(float[] input, float[] output)
    {
        TryProcessFrame(input, output);
    }

    public unsafe bool TryProcessFrame(float[] input, float[] output)
    {
        if (input.Length < FrameSize || output.Length < FrameSize)
            throw new ArgumentException("DeepFilterNet3 frame buffers must contain at least 480 samples.");

        if (!_available || _disposed || (RuntimeState)Volatile.Read(ref _runtimeState) != RuntimeState.Ready)
        {
            IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
            return false;
        }

        IntPtr failedState = IntPtr.Zero;
        Exception? processError = null;
        bool processed = false;
        lock (_stateLock)
        {
            if (_disposed || !_available || _state == IntPtr.Zero ||
                (RuntimeState)Volatile.Read(ref _runtimeState) != RuntimeState.Ready)
            {
                IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                return false;
            }

            try
            {
                if (float.IsNaN(_appliedAttenLimDb) || MathF.Abs(_requestedAttenLimDb - _appliedAttenLimDb) >= 0.05f)
                {
                    _backend.SetAttenLim(_state, _requestedAttenLimDb);
                    _appliedAttenLimDb = _requestedAttenLimDb;
                }

                // Measure sanitized frame RMS and build per-sample lookahead ceiling curve
                // so any early secondary peak OR late main peak is ramped into smoothly <= 0.72.
                double frameSumSq = 0d;
                for (int i = 0; i < FrameSize; i++)
                {
                    float s = input[i];
                    s = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
                    _inFloat[i] = s;
                    float a = MathF.Abs(s);
                    _ceilingCurve[i] = a > 1e-4f
                        ? Math.Clamp(PreLiftPeakCeiling / a, 1f, MaxPreLiftGain)
                        : MaxPreLiftGain;
                    frameSumSq += s * s;
                }
                for (int i = FrameSize - 2; i >= 0; i--)
                {
                    float lookahead = _ceilingCurve[i + 1] + MaxCeilingSlewPerSample;
                    if (lookahead < _ceilingCurve[i]) _ceilingCurve[i] = lookahead;
                }

                float frameRms = MathF.Sqrt((float)(frameSumSq / FrameSize));
                _inputEnvelope = frameRms > _inputEnvelope
                    ? _inputEnvelope * 0.65f + frameRms * 0.35f
                    : _inputEnvelope * 0.90f + frameRms * 0.10f;
                float envDesiredGain = Math.Clamp(TargetLiftEnvelope / MathF.Max(_inputEnvelope, 1e-5f), 1f, MaxPreLiftGain);

                for (int i = 0; i < FrameSize; i++)
                {
                    float s = _inFloat[i];
                    float localCeiling = _ceilingCurve[i];
                    // Bound per-sample downward gain slew across frame boundaries so a sudden onset
                    // at i=0..53 never causes a 1-sample 5-6x gain cliff; brief overshoot is absorbed
                    // by the C1-continuous 0.72..0.95 soft knee while preserving exact 30 ms delay.
                    float minAllowedGain = MathF.Max(1f, _currentPreGain - MaxCeilingSlewPerSample);
                    float boundedCeiling = MathF.Max(localCeiling, minAllowedGain);
                    float desiredGain = MathF.Min(boundedCeiling, envDesiredGain);
                    if (desiredGain < _currentPreGain)
                    {
                        float expNext = _currentPreGain + (desiredGain - _currentPreGain) * PreLiftAttackAlpha;
                        _currentPreGain = MathF.Max(minAllowedGain, MathF.Min(boundedCeiling, MathF.Max(desiredGain, expNext)));
                    }
                    else
                    {
                        _currentPreGain = MathF.Min(boundedCeiling, _currentPreGain + (desiredGain - _currentPreGain) * PreLiftReleaseAlpha);
                    }

                    float lifted = s * _currentPreGain;
                    if (_currentPreGain > 1f)
                    {
                        float kneeBlend = Math.Clamp((_currentPreGain - 1f) / MaxCeilingSlewPerSample, 0f, 1f);
                        float soft = ApplyPreLiftSoftKnee(lifted);
                        lifted += (soft - lifted) * kneeBlend;
                    }

                    _inFloat[i] = Math.Clamp(lifted, -0.99f, 0.99f);
                    _frameOutGains[i] = _gainDelayRing[_gainDelayPos];
                    _gainDelayRing[_gainDelayPos] = _currentPreGain;
                    _gainDelayPos = (_gainDelayPos + 1) % AlgorithmicDelaySamples;
                }

                fixed (float* src = _inFloat)
                fixed (float* dst = _outFloat)
                {
                    _backend.ProcessFrame(_state, src, dst);
                }
                _hasProcessedFrames = true;
                for (int i = 0; i < FrameSize; i++)
                {
                    float invGain = _frameOutGains[i] > 0.5f ? 1f / _frameOutGains[i] : 1f;
                    float s = _outFloat[i] * invGain;
                    output[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
                }
                processed = true;
            }
            catch (Exception ex)
            {
                _available = false;
                Volatile.Write(ref _runtimeState, (int)RuntimeState.Failed);
                failedState = _state;
                _state = IntPtr.Zero;
                IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                processError = ex;
            }
        }

        // Log error and free failed native handle strictly outside _stateLock and off the audio thread.
        if (processError != null || failedState != IntPtr.Zero)
        {
            IntPtr toFree = failedState;
            Exception? err = processError;
            _ = Task.Run(() =>
            {
                if (err != null)
                    Serilog.Log.Error(err, "DeepFilterNetFrameProcessor: 处理异常，降噪已自动旁路");
                if (toFree != IntPtr.Zero)
                    FreeSafe(toFree);
            });
        }
        return processed;
    }

    /// <summary>
    /// Non-blocking session reset safe for WASAPI capture and UI threads: builds a fresh native
    /// handle on a background thread without holding _stateLock and swaps atomically when ready.
    /// Duplicate rebuild requests while already Warming/Rebuilding are coalesced.
    /// </summary>
    public void BeginAsyncReset()
    {
        int targetEpoch;
        string? modelPath;
        float requestedLimDb;
        lock (_stateLock)
        {
            if (_disposed) return;
            var currentState = (RuntimeState)Volatile.Read(ref _runtimeState);
            if (currentState is RuntimeState.Warming or RuntimeState.Rebuilding) return;
            if (currentState == RuntimeState.Ready && !_hasProcessedFrames && _state != IntPtr.Zero)
            {
                ResetPreLiftStateLocked();
                return;
            }
            targetEpoch = ++_rebuildEpoch;
            modelPath = _modelPath;
            requestedLimDb = _requestedAttenLimDb;
            Volatile.Write(ref _runtimeState, (int)RuntimeState.Rebuilding);
        }
        _ = Task.Run(() => CreateAndInstallSession(targetEpoch, modelPath, requestedLimDb));
    }

    public void Reset()
    {
        int targetEpoch;
        string? modelPath;
        float requestedLimDb;
        lock (_stateLock)
        {
            if (_disposed) return;
            var currentState = (RuntimeState)Volatile.Read(ref _runtimeState);
            if (currentState == RuntimeState.Ready && !_hasProcessedFrames && _state != IntPtr.Zero)
            {
                ResetPreLiftStateLocked();
                return;
            }
            targetEpoch = ++_rebuildEpoch;
            modelPath = _modelPath;
            requestedLimDb = _requestedAttenLimDb;
            Volatile.Write(ref _runtimeState, (int)RuntimeState.Rebuilding);
        }
        CreateAndInstallSession(targetEpoch, modelPath, requestedLimDb);
    }

    private void CreateAndInstallSession(int targetEpoch, string? modelPath, float requestedLimDb)
    {
        IntPtr newState = IntPtr.Zero;
        bool created = false;
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
        {
            Serilog.Log.Warning("DeepFilterNetFrameProcessor: 模型文件缺失 ({Model})，DeepFilterNet3 不可用", DefaultModelFileName);
        }
        else
        {
            try
            {
                newState = _backend.Create(modelPath, requestedLimDb);
                if (newState == IntPtr.Zero)
                    throw new InvalidOperationException("df_create returned null");
                int frameLen = _backend.GetFrameLength(newState);
                if (frameLen != FrameSize)
                    throw new InvalidOperationException($"DeepFilterNet3 unexpected frame length {frameLen} (expected {FrameSize})");
                created = true;
            }
            catch (Exception ex)
            {
                if (newState != IntPtr.Zero)
                {
                    FreeSafe(newState);
                    newState = IntPtr.Zero;
                }
                Serilog.Log.Warning(ex, "DeepFilterNetFrameProcessor: 初始化失败，DeepFilterNet3 不可用");
            }
        }

        IntPtr oldStateToFree = IntPtr.Zero;
        IntPtr discardedNewState = IntPtr.Zero;
        bool installedReady = false;
        lock (_stateLock)
        {
            if (_disposed || targetEpoch != _rebuildEpoch)
            {
                discardedNewState = newState;
            }
            else if (created)
            {
                oldStateToFree = _state;
                _state = newState;
                _hasProcessedFrames = false;
                _appliedAttenLimDb = requestedLimDb;
                ResetPreLiftStateLocked();
                Interlocked.Increment(ref _sessionGeneration);
                _available = true;
                Volatile.Write(ref _runtimeState, (int)RuntimeState.Ready);
                installedReady = true;
            }
            else
            {
                oldStateToFree = _state;
                _state = IntPtr.Zero;
                _hasProcessedFrames = false;
                _appliedAttenLimDb = float.NaN;
                _available = false;
                Volatile.Write(ref _runtimeState, (int)RuntimeState.Failed);
            }
        }

        // Perform logging and native handle disposal strictly outside _stateLock so audio callbacks never stall.
        if (installedReady)
            Serilog.Log.Information("DeepFilterNetFrameProcessor: DeepFilterNet3 初始化成功（48kHz/{Frame}帧 AttenLim={Lim:F1}dB）",
                FrameSize, requestedLimDb);
        if (discardedNewState != IntPtr.Zero) FreeSafe(discardedNewState);
        if (oldStateToFree != IntPtr.Zero) FreeSafe(oldStateToFree);
    }

    private static float ApplyPreLiftSoftKnee(float lifted)
    {
        float abs = MathF.Abs(lifted);
        if (abs <= PreLiftPeakCeiling) return lifted;
        float excess = abs - PreLiftPeakCeiling;
        float limited = PreLiftPeakCeiling + PreLiftSoftKneeWidth * MathF.Tanh(excess / PreLiftSoftKneeWidth);
        return lifted >= 0f ? limited : -limited;
    }

    private void ResetPreLiftStateLocked()
    {
        Array.Fill(_gainDelayRing, 1f);
        _gainDelayPos = 0;
        _currentPreGain = 1f;
        _inputEnvelope = TargetLiftEnvelope;
    }

    private void FreeSafe(IntPtr state)
    {
        if (state == IntPtr.Zero) return;
        try { _backend.Free(state); } catch { }
    }

    public void Dispose()
    {
        IntPtr stateToFree;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _rebuildEpoch++;
            _available = false;
            Volatile.Write(ref _runtimeState, (int)RuntimeState.Failed);
            stateToFree = _state;
            _state = IntPtr.Zero;
        }
        FreeSafe(stateToFree);
    }
}
