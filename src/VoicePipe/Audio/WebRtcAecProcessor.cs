using System.Runtime.InteropServices;

namespace VoicePipe.Audio;

internal readonly record struct WebRtcAecProfile(
    bool EchoCancellerEnabled,
    bool MobileMode,
    bool HighPassFilterEnabled,
    bool NoiseSuppressionEnabled,
    int StreamDelayMs);

/// <summary>48 kHz/10 ms desktop AEC3，单声道麦克风、单或双声道播放参考。</summary>
internal sealed class WebRtcAecProcessor : IStreamingAudioEchoCanceller
{
    private const string Lib = "webrtc-apm";
    private const int FrameSize = 480;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webrtc_apm_create();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_destroy(IntPtr apm);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webrtc_apm_config_create();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_config_destroy(IntPtr config);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_config_set_echo_canceller(IntPtr config, int enabled, int mobileMode);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_config_set_high_pass_filter(IntPtr config, int enabled);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_config_set_noise_suppression(IntPtr config, int enabled, int level);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_config_set_pipeline(IntPtr config, int maxInternalRate, int multiChannelRender, int multiChannelCapture, int downmixMethod);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int webrtc_apm_apply_config(IntPtr apm, IntPtr config);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int webrtc_apm_initialize(IntPtr apm);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webrtc_apm_stream_config_create(int sampleRateHz, UIntPtr numChannels);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_stream_config_destroy(IntPtr config);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int webrtc_apm_process_reverse_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int webrtc_apm_process_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void webrtc_apm_set_stream_delay_ms(IntPtr apm, int delay);

    internal static WebRtcAecProfile DefaultProfile { get; } = new(
        EchoCancellerEnabled: true,
        MobileMode: false,
        HighPassFilterEnabled: true,
        NoiseSuppressionEnabled: false,
        StreamDelayMs: 0);

    private readonly object _stateLock = new();
    private IntPtr _apm;
    private IntPtr _captureConfig;
    private IntPtr _reverseConfig;
    private readonly float[] _micFloat = new float[FrameSize];
    private readonly float[] _leftFloat = new float[FrameSize];
    private readonly float[] _rightFloat = new float[FrameSize];
    private readonly float[] _outFloat = new float[FrameSize];
    private readonly IntPtr[] _monoRenderPlanar = new IntPtr[1];
    private readonly IntPtr[] _stereoRenderPlanar = new IntPtr[2];
    private readonly IntPtr[] _micPlanar = new IntPtr[1];
    private readonly IntPtr[] _outPlanar = new IntPtr[1];
    // 生产环境参考源（SystemRenderReferenceManager）固定为立体声；默认初始化为 2 声道可避免首帧在音频线程二次重建。
    private int _configuredChannels = 2;
    private int _estimatedDelayMs;
    private bool _externalDelayConfigured;
    private bool _disposed;
    private volatile bool _available;

    public bool Available => _available;
    public int ReferenceChannels { get; private set; }
    internal WebRtcAecProfile Profile => DefaultProfile;
    internal bool ExternalDelayConfigured => Volatile.Read(ref _externalDelayConfigured);

    public WebRtcAecProcessor()
    {
        lock (_stateLock)
            CreateAndConfigureApmLocked();
    }

    public void Configure(int referenceChannels)
    {
        if (referenceChannels is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(referenceChannels), "AEC render supports one or two channels.");
        lock (_stateLock)
        {
            if (_disposed) return;
            ReferenceChannels = referenceChannels;
            int channels = Math.Max(1, referenceChannels);
            if (_configuredChannels == channels) return;
            _configuredChannels = channels;
            _externalDelayConfigured = false;
            _estimatedDelayMs = 0;
            CreateAndConfigureApmLocked();
        }
    }

    public void SetStreamDelayMs(int delayMs)
    {
        lock (_stateLock)
        {
            _estimatedDelayMs = Math.Clamp(delayMs, 0, 500);
            _externalDelayConfigured = true;
        }
    }

    public void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output)
    {
        ValidateCapture(microphone, output);
        lock (_stateLock)
        {
            if (!Available || _disposed || referenceChannels is < 1 or > 2 || referenceInterleaved.Length < FrameSize * referenceChannels)
            {
                CopySanitized(microphone, output);
                return;
            }
            ProcessRenderFrame(referenceInterleaved, referenceChannels);
            ProcessCaptureFrame(microphone, output);
        }
    }

    public unsafe void ProcessRenderFrame(float[] referenceInterleaved, int referenceChannels)
    {
        if (referenceChannels is < 1 or > 2 || referenceInterleaved.Length < FrameSize * referenceChannels)
            throw new ArgumentException("Render must contain a full mono or stereo 480-sample frame.");
        lock (_stateLock)
        {
            if (_disposed || !Available) return;
            Configure(referenceChannels);
            if (!Available) return;
            try
            {
                for (int i = 0; i < FrameSize; i++)
                {
                    _leftFloat[i] = SanitizeSample(referenceInterleaved[i * referenceChannels]);
                    _rightFloat[i] = referenceChannels == 2 ? SanitizeSample(referenceInterleaved[i * 2 + 1]) : 0f;
                }
                fixed (float* left = _leftFloat)
                fixed (float* right = _rightFloat)
                {
                    var planar = referenceChannels == 2 ? _stereoRenderPlanar : _monoRenderPlanar;
                    planar[0] = (IntPtr)left;
                    if (referenceChannels == 2) planar[1] = (IntPtr)right;
                    ThrowOnApmError(webrtc_apm_process_reverse_stream(_apm, planar, _reverseConfig, _reverseConfig, planar), "reverse stream");
                }
            }
            catch (Exception ex)
            {
                FailLocked(ex);
            }
        }
    }

    public unsafe void ProcessCaptureFrame(float[] microphone, float[] output)
    {
        ValidateCapture(microphone, output);
        lock (_stateLock)
        {
            if (_disposed || !Available)
            {
                CopySanitized(microphone, output);
                return;
            }
            try
            {
                CopySanitized(microphone, _micFloat);
                fixed (float* mic = _micFloat)
                fixed (float* result = _outFloat)
                {
                    _micPlanar[0] = (IntPtr)mic;
                    _outPlanar[0] = (IntPtr)result;
                    if (_externalDelayConfigured)
                        webrtc_apm_set_stream_delay_ms(_apm, _estimatedDelayMs);
                    ThrowOnApmError(webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar), "capture stream");
                }
                for (int i = 0; i < FrameSize; i++)
                {
                    float s = _outFloat[i];
                    if (!float.IsFinite(s))
                        throw new InvalidOperationException($"WebRTC capture stream produced non-finite sample at index {i}");
                    output[i] = Math.Clamp(s, -1f, 1f);
                }
            }
            catch (Exception ex)
            {
                FailLocked(ex);
                CopySanitized(microphone, output);
            }
        }
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _estimatedDelayMs = 0;
            _externalDelayConfigured = false;
            CreateAndConfigureApmLocked();
        }
    }

    private bool CreateAndConfigureApmLocked()
    {
        _available = false;
        CleanupLocked();
        try
        {
            _apm = webrtc_apm_create();
            if (_apm == IntPtr.Zero) throw new InvalidOperationException("webrtc_apm_create returned null");
            IntPtr config = webrtc_apm_config_create();
            if (config == IntPtr.Zero) throw new InvalidOperationException("webrtc_apm_config_create returned null");
            try
            {
                webrtc_apm_config_set_echo_canceller(config, 1, 0);
                // Desktop AEC enforces a high-pass filter; explicitly request it rather than reporting a false bypass.
                webrtc_apm_config_set_high_pass_filter(config, 1);
                webrtc_apm_config_set_noise_suppression(config, 0, 0);
                webrtc_apm_config_set_pipeline(config, AudioFormat.SampleRate, 1, 0, 0);
                ThrowOnApmError(webrtc_apm_apply_config(_apm, config), "apply config");
            }
            finally { webrtc_apm_config_destroy(config); }
            ThrowOnApmError(webrtc_apm_initialize(_apm), "initialize");
            _captureConfig = webrtc_apm_stream_config_create(AudioFormat.SampleRate, (UIntPtr)1);
            _reverseConfig = webrtc_apm_stream_config_create(AudioFormat.SampleRate, (UIntPtr)_configuredChannels);
            if (_captureConfig == IntPtr.Zero || _reverseConfig == IntPtr.Zero)
                throw new InvalidOperationException("WebRTC stream config creation failed");
            ProbeNativeFrameLocked();
            _available = true;
            return true;
        }
        catch (Exception ex)
        {
            FailLocked(ex);
            return false;
        }
    }

    private unsafe void ProbeNativeFrameLocked()
    {
        Array.Clear(_micFloat);
        Array.Clear(_leftFloat);
        Array.Clear(_rightFloat);
        Array.Clear(_outFloat);
        fixed (float* left = _leftFloat)
        fixed (float* right = _rightFloat)
        fixed (float* mic = _micFloat)
        fixed (float* output = _outFloat)
        {
            var planar = _configuredChannels == 2 ? _stereoRenderPlanar : _monoRenderPlanar;
            planar[0] = (IntPtr)left;
            if (_configuredChannels == 2) planar[1] = (IntPtr)right;
            _micPlanar[0] = (IntPtr)mic;
            _outPlanar[0] = (IntPtr)output;
            ThrowOnApmError(webrtc_apm_process_reverse_stream(_apm, planar, _reverseConfig, _reverseConfig, planar), "reverse probe");
            ThrowOnApmError(webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar), "capture probe");
        }
    }

    internal static int ReadDiagnosticNativeDelay(Func<int> readNativeDelay, int fallbackDelay)
    {
        try { return readNativeDelay(); }
        catch { return fallbackDelay; }
    }

    private static float SanitizeSample(float s) => float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;

    private static void CopySanitized(float[] source, float[] destination)
    {
        for (int i = 0; i < FrameSize; i++)
            destination[i] = SanitizeSample(source[i]);
    }

    private static void ValidateCapture(float[] microphone, float[] output)
    {
        if (microphone.Length < FrameSize || output.Length < FrameSize)
            throw new ArgumentException("AEC buffers must contain at least 480 samples.");
    }

    private static void ThrowOnApmError(int result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"WebRTC {operation} failed with {result}");
    }

    private void FailLocked(Exception exception)
    {
        _available = false;
        CleanupLocked();
        // A failure is reported once per handle; normal frame telemetry is collected outside native processing.
        ThreadPool.QueueUserWorkItem(_ => Serilog.Log.Warning(exception, "WebRTC AEC3 unavailable; recovery required"));
    }

    private void CleanupLocked()
    {
        if (_captureConfig != IntPtr.Zero) { try { webrtc_apm_stream_config_destroy(_captureConfig); } catch { } _captureConfig = IntPtr.Zero; }
        if (_reverseConfig != IntPtr.Zero) { try { webrtc_apm_stream_config_destroy(_reverseConfig); } catch { } _reverseConfig = IntPtr.Zero; }
        if (_apm != IntPtr.Zero) { try { webrtc_apm_destroy(_apm); } catch { } _apm = IntPtr.Zero; }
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
