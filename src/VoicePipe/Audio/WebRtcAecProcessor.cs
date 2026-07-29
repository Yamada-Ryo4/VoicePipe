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
    // 读取 AEC3 内部估计的 stream delay，诊断 AEC3 是否在跟踪外部设定的 delay。
    [DllImport(Lib)] private static extern int webrtc_apm_stream_delay_ms(IntPtr apm);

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
    // 只有调用者显式提供 delay 时才触发 native external-delay 路径。
    // NativeAuto 保持 false，让 desktop AEC3 使用自己的 delay estimator。
    private bool _externalDelayConfigured;
    private bool _disposed;

    // ── 深度诊断累积器：每帧采集 native 调用结果 + 三路 RMS，10s 日志输出 ──
    private long _lastDeepDiagLogTick;
    private bool _loggedDeepDiagStart;
    private int _lastRevRet;
    private int _lastStrRet;
    private int _lastSetDelay;
    private bool _lastExternalDelayConfigured;
    private int _lastNativeDelay;
    private double _deepMicSumSq;
    private double _deepRefSumSq;
    private double _deepOutSumSq;
    private int _deepDiagFrameCount;

    public bool Available { get; private set; }
    public int ReferenceChannels { get; private set; }
    internal WebRtcAecProfile Profile => DefaultProfile;
    internal bool ExternalDelayConfigured => Volatile.Read(ref _externalDelayConfigured);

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
        Volatile.Write(ref _externalDelayConfigured, true);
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

                    int revRet = webrtc_apm_process_reverse_stream(_apm, _refPlanar, _reverseConfig, _reverseConfig, _refPlanar);
                    ThrowOnApmError(revRet, "webrtc_apm_process_reverse_stream");
                    // 仅在调用者显式提供 external delay 时进入 native external-delay 路径。
                    // NativeAuto 不调用 SetStreamDelayMs，令 desktop AEC3 使用内部 estimator。
                    bool externalDelayConfigured = Volatile.Read(ref _externalDelayConfigured);
                    if (externalDelayConfigured)
                        webrtc_apm_set_stream_delay_ms(_apm, _estimatedDelayMs);
                    int strRet = webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar);
                    ThrowOnApmError(strRet, "webrtc_apm_process_stream");

                    // 深度诊断采集：native 返回码 + 内部 delay + 三路 RMS
                    _lastRevRet = revRet;
                    _lastStrRet = strRet;
                    _lastSetDelay = externalDelayConfigured ? _estimatedDelayMs : -1;
                    _lastExternalDelayConfigured = externalDelayConfigured;
                    // 深度诊断不得改变实时 AEC 可用性：缺失/不兼容的可选 getter 只记录回退值。
                    _lastNativeDelay = ReadDiagnosticNativeDelay(
                        () => webrtc_apm_stream_delay_ms(_apm),
                        fallbackDelay: -1);
                    CollectDeepDiagnostics();
                }

                Array.Copy(_outFloat, output, FrameSize);
                LogDeepDiagIfDue();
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
            _externalDelayConfigured = false;
            // 深度诊断累积器随 Reset 清零，新 epoch 重新采集。
            _lastDeepDiagLogTick = 0;
            _loggedDeepDiagStart = false;
            _deepMicSumSq = 0;
            _deepRefSumSq = 0;
            _deepOutSumSq = 0;
            _deepDiagFrameCount = 0;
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
            // Probe 只验证 native render/capture 调用；不得注入 external delay，
            // 否则新建 APM 会在 NativeAuto 启动前就被标记为 external-delay 路径。
            ThrowOnApmError(
                webrtc_apm_process_stream(_apm, _micPlanar, _captureConfig, _captureConfig, _outPlanar),
                "webrtc_apm_process_stream probe");
        }
    }

    private static int ToNativeBool(bool value) => value ? 1 : 0;

    /// <summary>
    /// `webrtc_apm_stream_delay_ms` 只提供诊断回显，绝不能因可选 native export
    /// 缺失或诊断调用失败而让正常 reverse/capture 处理被旁路。
    /// </summary>
    internal static int ReadDiagnosticNativeDelay(Func<int> readNativeDelay, int fallbackDelay)
    {
        try
        {
            return readNativeDelay();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "WebRtcAecProcessor: 读取诊断 NativeDelay 失败，将省略该诊断值");
            return fallbackDelay;
        }
    }

    private static void ThrowOnApmError(int result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"{operation} failed with {result}");
    }

    /// <summary>
    /// 累积一帧的 mic/ref/out 三路平方和（用 _micFloat/_refFloat/_outFloat，即下混后喂入 native 的数据）。
    /// 与 MicrophoneFrameProcessor 的 AEC双讲诊断 交叉验证：两者 RefRmsDb 应一致，
    /// 不一致则说明 FIFO 到 native 之间有数据丢失。
    /// </summary>
    private void CollectDeepDiagnostics()
    {
        for (int i = 0; i < FrameSize; i++)
        {
            _deepMicSumSq += _micFloat[i] * _micFloat[i];
            _deepRefSumSq += _refFloat[i] * _refFloat[i];
            _deepOutSumSq += _outFloat[i] * _outFloat[i];
        }
        _deepDiagFrameCount++;
    }

    /// <summary>
    /// 每 10s 输出 AEC3 深度诊断：native 返回码、external-delay 状态与三路 RMS + ERLE。
    /// ERLE = MicRmsDb - OutRmsDb。NativeDelay 只是 native 保存的 stream delay 回显，
    /// 不可解释为独立声学 delay；ExternalDelayConfigured=false 表示走 AEC3 内部 estimator。
    /// </summary>
    private void LogDeepDiagIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _lastDeepDiagLogTick < 10_000) return;
        _lastDeepDiagLogTick = now;

        if (!_loggedDeepDiagStart)
        {
            _loggedDeepDiagStart = true;
            Serilog.Log.Information(
                "AEC3深度诊断启动: ApmHandle=0x{Apm:X} CaptureConfig=0x{Cap:X} ReverseConfig=0x{Rev:X} SampleRate={Sr} FrameSize={Fs}",
                _apm.ToInt64(), _captureConfig.ToInt64(), _reverseConfig.ToInt64(), AudioFormat.SampleRate, FrameSize);
        }

        if (_deepDiagFrameCount == 0) return;

        double micRms = Math.Sqrt(_deepMicSumSq / _deepDiagFrameCount / FrameSize);
        double refRms = Math.Sqrt(_deepRefSumSq / _deepDiagFrameCount / FrameSize);
        double outRms = Math.Sqrt(_deepOutSumSq / _deepDiagFrameCount / FrameSize);
        double micDb = micRms > 0 ? 20 * Math.Log10(micRms) : -120.0;
        double refDb = refRms > 0 ? 20 * Math.Log10(refRms) : -120.0;
        double outDb = outRms > 0 ? 20 * Math.Log10(outRms) : -120.0;
        double erleDb = micDb - outDb;

        Serilog.Log.Information(
            "AEC3深度诊断: RevRet={RevRet} StrRet={StrRet} ExternalDelayConfigured={ExternalDelayConfigured} SetDelay={SetDelay} NativeDelay={NativeDelay} MicRmsDb={MicDb:F1} RefRmsDb={RefDb:F1} OutRmsDb={OutDb:F1} ErleDb={Erle:F1} Frames={Frames}",
            _lastRevRet, _lastStrRet, _lastExternalDelayConfigured, _lastSetDelay, _lastNativeDelay, micDb, refDb, outDb, erleDb, _deepDiagFrameCount);

        _deepMicSumSq = 0;
        _deepRefSumSq = 0;
        _deepOutSumSq = 0;
        _deepDiagFrameCount = 0;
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
