using System.IO;
using System.Runtime.InteropServices;

namespace VoicePipe.Audio;

internal interface IAudioFrameDenoiser : IDisposable
{
    bool Available { get; }
    bool IsInitializing => false;
    /// <summary>Algorithmic latency in 48 kHz samples, used to time-align dry/wet mixing.</summary>
    int DelaySamples => MicrophoneFrameProcessor.FrameSize;
    void ProcessFrame(float[] input, float[] output);
    void Reset();
}

/// <summary>
/// DeepFilterNet3 原生 48 kHz/480 样本单声道实时降噪器（通过 libDF C ABI）。
/// 算法延迟为 1440 样本（30 ms = 1 帧 STFT + 2 帧前瞻），干湿混合会自动对齐。
/// </summary>
internal sealed class DeepFilterNetFrameProcessor : IAudioFrameDenoiser
{
    private const string Lib = "deepfilter";
    internal const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    internal const int AlgorithmicDelaySamples = FrameSize * 3; // 1440 samples = 30.0 ms (measured corr=0.9999)
    internal const string DefaultModelFileName = "DeepFilterNet3_onnx.tar.gz";
    private const float DefaultAttenuationLimitDb = 100f;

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

    private readonly object _stateLock = new();
    private readonly float[] _inFloat = new float[FrameSize];
    private readonly float[] _outFloat = new float[FrameSize];
    private readonly string? _modelPath;
    private readonly float _attenLimDb;
    private readonly Task? _initTask;
    private IntPtr _state;
    private bool _initialized;
    private bool _hasProcessedFrames;
    private bool _disposed;
    private volatile bool _available;

    public bool IsInitializing => _initTask is { IsCompleted: false };
    public bool Available
    {
        get
        {
            EnsureInitialized();
            return _available;
        }
    }
    public int DelaySamples => AlgorithmicDelaySamples;

    public DeepFilterNetFrameProcessor(string? modelPath = null, float attenLimDb = DefaultAttenuationLimitDb, bool asyncInit = true)
    {
        _modelPath = ResolveModelPath(modelPath);
        _attenLimDb = Math.Clamp(attenLimDb, 0f, 100f);
        if (asyncInit)
            _initTask = Task.Run(InitializeOnce);
        else
            InitializeOnce();
    }

    private void InitializeOnce()
    {
        lock (_stateLock)
        {
            if (_disposed || _initialized) return;
            CreateLocked();
            _initialized = true;
        }
    }

    private void EnsureInitialized()
    {
        var task = _initTask;
        if (task is { IsCompleted: false })
            task.GetAwaiter().GetResult();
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

    public unsafe void ProcessFrame(float[] input, float[] output)
    {
        if (input.Length < FrameSize || output.Length < FrameSize)
            throw new ArgumentException("DeepFilterNet3 frame buffers must contain at least 480 samples.");

        EnsureInitialized();
        if (!_available || _disposed)
        {
            Array.Copy(input, output, FrameSize);
            return;
        }

        lock (_stateLock)
        {
            if (_disposed || !_available || _state == IntPtr.Zero)
            {
                Array.Copy(input, output, FrameSize);
                return;
            }

            try
            {
                for (int i = 0; i < FrameSize; i++)
                {
                    float s = input[i];
                    _inFloat[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
                }
                fixed (float* src = _inFloat)
                fixed (float* dst = _outFloat)
                {
                    df_process_frame(_state, src, dst);
                }
                _hasProcessedFrames = true;
                for (int i = 0; i < FrameSize; i++)
                {
                    float s = _outFloat[i];
                    output[i] = float.IsFinite(s) ? s : 0f;
                }
            }
            catch (Exception ex)
            {
                _available = false;
                CleanupLocked();
                Array.Copy(input, output, FrameSize);
                Serilog.Log.Error(ex, "DeepFilterNetFrameProcessor: 处理异常，降噪已自动旁路");
            }
        }
    }

    public void Reset()
    {
        EnsureInitialized();
        lock (_stateLock)
        {
            if (_disposed) return;
            // Brand-new initialized session needs no redundant reload on first activation.
            if (!_hasProcessedFrames && _available && _state != IntPtr.Zero) return;
            CreateLocked();
            _initialized = true;
        }
    }

    private void CreateLocked()
    {
        _available = false;
        _hasProcessedFrames = false;
        CleanupLocked();
        if (string.IsNullOrEmpty(_modelPath) || !File.Exists(_modelPath))
        {
            Serilog.Log.Warning("DeepFilterNetFrameProcessor: 模型文件缺失 ({Model})，DeepFilterNet3 不可用", DefaultModelFileName);
            return;
        }
        try
        {
            _state = df_create(_modelPath, _attenLimDb, IntPtr.Zero);
            if (_state == IntPtr.Zero)
                throw new InvalidOperationException("df_create returned null");
            int frameLen = checked((int)df_get_frame_length(_state));
            if (frameLen != FrameSize)
                throw new InvalidOperationException($"DeepFilterNet3 unexpected frame length {frameLen} (expected {FrameSize})");
            _available = true;
            Serilog.Log.Information("DeepFilterNetFrameProcessor: DeepFilterNet3 初始化成功（48kHz/{Frame}帧 AttenLim={Lim}dB）", frameLen, _attenLimDb);
        }
        catch (Exception ex)
        {
            _available = false;
            CleanupLocked();
            Serilog.Log.Warning(ex, "DeepFilterNetFrameProcessor: 初始化失败，DeepFilterNet3 不可用");
        }
    }

    private void CleanupLocked()
    {
        if (_state != IntPtr.Zero)
        {
            try { df_free(_state); } catch { }
            _state = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;
            CleanupLocked();
        }
    }
}
