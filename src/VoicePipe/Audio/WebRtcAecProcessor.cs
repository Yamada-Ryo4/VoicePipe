using System.Runtime.InteropServices;

namespace VoicePipe.Audio;

internal readonly record struct WebRtcAecProfile(
    bool EchoCancellerEnabled,
    bool MobileMode,
    bool HighPassFilterEnabled,
    bool NoiseSuppressionEnabled,
    int StreamDelayMs);

/// <summary>WebRTC AEC3 回声消除；48kHz/480-sample 单声道，收敛速度快于 SpeexDSP。</summary>
internal sealed class WebRtcAecProcessor : IAudioFrameEchoCanceller
{
    private const string Lib = "webrtc-apm";
    private const int FrameSize = 480;

    // === P/Invoke: webrtc-apm.dll C API ===

    [DllImport(Lib)] private static extern IntPtr webrtc_apm_create();
    [DllImport(Lib)] private static extern void webrtc_apm_destroy(IntPtr apm);

    [DllImport(Lib)] private static extern IntPtr webrtc_apm_config_create();
    [DllImport(Lib)] private static extern void webrtc_apm_config_destroy(IntPtr config);
    [DllImport(Lib)] private static extern void webrtc_apm_config_set_echo_canceller(IntPtr config, int enabled, int mobileMode);
    [DllImport(Lib)] private static extern void webrtc_apm_config_set_high_pass_filter(IntPtr config, int enabled);
    [DllImport(Lib)] private static extern void webrtc_apm_config_set_noise_suppression(IntPtr config, int enabled, int level);
    [DllImport(Lib)] private static extern void webrtc_apm_config_set_pipeline(IntPtr config, int maxInternalRate, int multiChannelRender, int multiChannelCapture, int downmixMethod);
    [DllImport(Lib)] private static extern int webrtc_apm_apply_config(IntPtr apm, IntPtr config);
    [DllImport(Lib)] private static extern int webrtc_apm_initialize(IntPtr apm);

    [DllImport(Lib)] private static extern IntPtr webrtc_apm_stream_config_create(int sampleRateHz, UIntPtr numChannels);
    [DllImport(Lib)] private static extern void webrtc_apm_stream_config_destroy(IntPtr config);

    // process_reverse_stream: 喂参考音频（远端/扬声器），让 AEC3 学习回声路径。
    // WebRTC APM 使用 planar float：传入 IntPtr[]（每通道一个指针），每个指针指向 float[samples]。
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int webrtc_apm_process_reverse_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);

    // process_stream: 处理麦克风音频（近端），输出回声消除后的结果。
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int webrtc_apm_process_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);

    [DllImport(Lib)] private static extern void webrtc_apm_set_stream_delay_ms(IntPtr apm, int delay);

    internal static WebRtcAecProfile DefaultProfile { get; } = new(
        EchoCancellerEnabled: true,
        MobileMode: false,
        HighPassFilterEnabled: false,
        NoiseSuppressionEnabled: false,
        StreamDelayMs: 0);

    private readonly object _stateLock = new();
    private IntPtr _apm;
    private IntPtr _captureConfig; // 麦克风输入/输出配置（48kHz/1ch）
    private IntPtr _reverseConfig; // 参考输入配置（48kHz/1ch）
    // Planar float buffers: float[1][480] for mono. Planar 指针数组常驻，避免音频帧内分配。
    private readonly float[] _micFloat = new float[FrameSize];
    private readonly float[] _refFloat = new float[FrameSize];
    private readonly float[] _outFloat = new float[FrameSize];
    private readonly IntPtr[] _refPlanar = new IntPtr[1];
    private readonly IntPtr[] _micPlanar = new IntPtr[1];
    private readonly IntPtr[] _outPlanar = new IntPtr[1];
    // 在 render/capture 时间戳尚未贯通前，不用单帧互相关覆盖该值。
    // 错误的动态延迟比交给 AEC3 内部对齐更容易破坏收敛。
    private int _estimatedDelayMs = DefaultProfile.StreamDelayMs;
    private bool _disposed;

    public bool Available { get; private set; }
    public int ReferenceChannels { get; private set; }
    internal WebRtcAecProfile Profile => DefaultProfile;

    public WebRtcAecProcessor()
    {
        try
        {
            NativeLibrary.Load(Lib, typeof(WebRtcAecProcessor).Assembly, null);
            lock (_stateLock)
            {
                if (!CreateAndConfigureApmLocked())
                    throw new InvalidOperationException("WebRTC AEC3 native initialization failed.");
            }
            Serilog.Log.Information(
                "WebRtcAecProcessor: WebRTC AEC3 初始化成功 HPF={Hpf} NS={Ns} DelayMs={Delay}",
                DefaultProfile.HighPassFilterEnabled,
                DefaultProfile.NoiseSuppressionEnabled,
                DefaultProfile.StreamDelayMs);
        }
        catch (Exception ex)
        {
            Available = false;
            Cleanup();
            Serilog.Log.Warning(ex, "WebRtcAecProcessor: 初始化失败，AEC 将旁路");
        }
    }

    public void Configure(int referenceChannels)
    {
        // WebRTC AEC3 使用 process_reverse_stream 喂参考，不需要像 SpeexDSP 那样预配置通道数。
        // 参考通道在调用时动态混合为单声道后喂入。
        ReferenceChannels = Math.Max(0, referenceChannels);
    }

    public void SetStreamDelayMs(int delayMs)
    {
        Volatile.Write(ref _estimatedDelayMs, Math.Clamp(delayMs, 0, 500));
    }

    public unsafe void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output)
    {
        if (microphone.Length < FrameSize || output.Length < FrameSize)
            throw new ArgumentException("AEC buffers must contain at least 480 samples.");

        if (!Available || _disposed || referenceChannels <= 0 || referenceInterleaved.Length < FrameSize * referenceChannels)
        {
            Array.Copy(microphone, output, FrameSize);
            return;
        }

        lock (_stateLock)
        {
            if (_disposed || !Available || _apm == IntPtr.Zero)
            {
                Array.Copy(microphone, output, FrameSize);
                return;
            }

            try
            {
                Array.Copy(microphone, _micFloat, FrameSize);

                // 多参考通道下混为单声道 float。系统参考选择器正常只提供一个主参考；
                // 保留这里的下混仅用于兼容旧的 IAecReferenceProvider 实现。
                for (int i = 0; i < FrameSize; i++)
                {
                    float sum = 0;
                    for (int channel = 0; channel < referenceChannels; channel++)
                        sum += referenceInterleaved[i * referenceChannels + channel];
                    _refFloat[i] = sum / referenceChannels;
                }

                fixed (float* refPtr = _refFloat)
                fixed (float* micPtr = _micFloat)
                fixed (float* outPtr = _outFloat)
                {
                    _refPlanar[0] = (IntPtr)refPtr;
                    _micPlanar[0] = (IntPtr)micPtr;
                    _outPlanar[0] = (IntPtr)outPtr;

                    ThrowOnApmError(
                        webrtc_apm_process_reverse_stream(_apm, _refPlanar, _reverseConfig, _reverseConfig, _refPlanar),
                        "webrtc_apm_process_reverse_stream");
                    // 该值只由 render/capture packet 的 WASAPI QPC 差计算；
                    // 时间戳无效时保持 profile 默认值，绝不在实时线程追逐单帧相关峰。
                    webrtc_apm_set_stream_delay_ms(_apm, _estimatedDelayMs);
                    ThrowOnApmError(
                        webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar),
                        "webrtc_apm_process_stream");
                }

                Array.Copy(_outFloat, output, FrameSize);
            }
            catch (Exception ex)
            {
                Available = false;
                Cleanup();
                Array.Copy(microphone, output, FrameSize);
                Serilog.Log.Error(ex, "WebRtcAecProcessor: 处理异常，AEC 已自动旁路");
            }
        }
    }

    public void Reset()
    {
        // WebRTC APM 没有 reset API，完整重建能确保所有 native 状态都回到同一默认 profile。
        lock (_stateLock)
        {
            if (_disposed) return;
            Available = false;
            _estimatedDelayMs = DefaultProfile.StreamDelayMs;
            if (!CreateAndConfigureApmLocked())
                Serilog.Log.Warning("WebRtcAecProcessor: Reset 后初始化失败，AEC 已旁路");
        }
    }

    private unsafe bool CreateAndConfigureApmLocked()
    {
        Cleanup();
        try
        {
            _apm = webrtc_apm_create();
            if (_apm == IntPtr.Zero)
                throw new InvalidOperationException("webrtc_apm_create returned null");

            IntPtr config = webrtc_apm_config_create();
            if (config == IntPtr.Zero)
                throw new InvalidOperationException("webrtc_apm_config_create returned null");
            try
            {
                webrtc_apm_config_set_echo_canceller(config, ToNativeBool(DefaultProfile.EchoCancellerEnabled), ToNativeBool(DefaultProfile.MobileMode));
                webrtc_apm_config_set_high_pass_filter(config, ToNativeBool(DefaultProfile.HighPassFilterEnabled));
                webrtc_apm_config_set_noise_suppression(config, ToNativeBool(DefaultProfile.NoiseSuppressionEnabled), 0);
                webrtc_apm_config_set_pipeline(config, AudioFormat.SampleRate, 0, 0, 0);
                ThrowOnApmError(webrtc_apm_apply_config(_apm, config), "webrtc_apm_apply_config");
            }
            finally
            {
                webrtc_apm_config_destroy(config);
            }

            ThrowOnApmError(webrtc_apm_initialize(_apm), "webrtc_apm_initialize");
            _captureConfig = webrtc_apm_stream_config_create(AudioFormat.SampleRate, (UIntPtr)1);
            _reverseConfig = webrtc_apm_stream_config_create(AudioFormat.SampleRate, (UIntPtr)1);
            if (_captureConfig == IntPtr.Zero || _reverseConfig == IntPtr.Zero)
                throw new InvalidOperationException($"stream_config 创建失败: capture={_captureConfig}, reverse={_reverseConfig}");

            ProbeNativeFrameLocked();
            Available = true;
            Serilog.Log.Information("WebRtcAecProcessor: native handle 初始化完成 apm=0x{Apm:X}", _apm.ToInt64());
            return true;
        }
        catch (Exception ex)
        {
            Available = false;
            Cleanup();
            Serilog.Log.Warning(ex, "WebRtcAecProcessor: native handle 初始化失败");
            return false;
        }
    }

    private unsafe void ProbeNativeFrameLocked()
    {
        Array.Clear(_micFloat);
        Array.Clear(_refFloat);
        Array.Clear(_outFloat);
        fixed (float* refPtr = _refFloat)
        fixed (float* micPtr = _micFloat)
        fixed (float* outPtr = _outFloat)
        {
            _refPlanar[0] = (IntPtr)refPtr;
            _micPlanar[0] = (IntPtr)micPtr;
            _outPlanar[0] = (IntPtr)outPtr;

            ThrowOnApmError(
                webrtc_apm_process_reverse_stream(_apm, _refPlanar, _reverseConfig, _reverseConfig, _refPlanar),
                "webrtc_apm_process_reverse_stream probe");
            webrtc_apm_set_stream_delay_ms(_apm, DefaultProfile.StreamDelayMs);
            ThrowOnApmError(
                webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar),
                "webrtc_apm_process_stream probe");
        }
    }

    private static int ToNativeBool(bool value) => value ? 1 : 0;

    private static void ThrowOnApmError(int result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"{operation} failed with {result}");
    }

    private void Cleanup()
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
            Available = false;
            Cleanup();
        }
    }
}
