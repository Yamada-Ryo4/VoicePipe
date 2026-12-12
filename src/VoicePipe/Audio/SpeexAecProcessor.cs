using System.Runtime.InteropServices;

namespace VoicePipe.Audio;

internal interface IAecReferenceProvider
{
    int ChannelCount { get; }
    int Generation => 0;
    int MaxFramesPerRead => 1;
    AecReferenceReadDiagnostics LastReadDiagnostics => default;
    bool TryGetLastPacketTiming(out AudioPacketTiming timing)
    {
        timing = default;
        return false;
    }
    bool TryReadFrame(float[] interleaved, int frameSize);
}

internal interface IAudioFrameEchoCanceller : IDisposable
{
    bool Available { get; }
    int ReferenceChannels { get; }
    void Configure(int referenceChannels);
    void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output);
    void SetStreamDelayMs(int delayMs) { }
    void Reset();
}

internal interface IStreamingAudioEchoCanceller : IAudioFrameEchoCanceller
{
    void ProcessRenderFrame(float[] referenceInterleaved, int referenceChannels);
    void ProcessCaptureFrame(float[] microphone, float[] output);
}

/// <summary>SpeexDSP 同步多参考 AEC；每次处理 48kHz/480-sample 单声道麦克风帧。</summary>
internal sealed class SpeexAecProcessor : IAudioFrameEchoCanceller
{
    private const string Lib = "speexdsp";
    private const int FrameSize = 480;
    // 200 ms covers the measured 140–144 ms physical speaker-to-microphone path
    // without adding pipeline delay; this is the adaptive filter's echo-tail length.
    private const int FilterLength = 9600;
    private const int SpeexEchoSetSamplingRate = 24;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr speex_echo_state_init_mc(int frameSize, int filterLength, int micChannels, int speakerChannels);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void speex_echo_state_destroy(IntPtr state);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void speex_echo_state_reset(IntPtr state);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe void speex_echo_cancellation(IntPtr state, short* rec, short* play, short* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int speex_echo_ctl(IntPtr state, int request, int* value);

    private readonly object _stateLock = new();
    private readonly short[] _mic = new short[FrameSize];
    private readonly short[] _output = new short[FrameSize];
    private short[] _reference = new short[FrameSize];
    private IntPtr _state;
    private bool _disposed;
    private volatile bool _available;

    public bool Available => _available;
    public int ReferenceChannels { get; private set; }

    public SpeexAecProcessor()
    {
        IntPtr probeHandle = IntPtr.Zero;
        try
        {
            probeHandle = NativeLibrary.Load("speexdsp.dll");
            _available = true;
            Serilog.Log.Information("SpeexAecProcessor: SpeexDSP 原生库可用");
        }
        catch (Exception ex)
        {
            _available = false;
            Serilog.Log.Warning(ex, "SpeexAecProcessor: 原生库加载失败，AEC 将旁路");
        }
        finally
        {
            if (probeHandle != IntPtr.Zero)
            {
                try { NativeLibrary.Free(probeHandle); } catch { }
            }
        }
    }

    public void Configure(int referenceChannels)
    {
        referenceChannels = Math.Max(0, referenceChannels);
        Exception? initError = null;
        bool configured = false;
        lock (_stateLock)
        {
            if (_disposed || !_available || referenceChannels == ReferenceChannels && _state != IntPtr.Zero) return;
            DestroyStateLocked();
            ReferenceChannels = referenceChannels;
            if (referenceChannels == 0) return;

            try
            {
                _state = speex_echo_state_init_mc(FrameSize, FilterLength, 1, referenceChannels);
                if (_state == IntPtr.Zero) throw new InvalidOperationException("speex_echo_state_init_mc returned null");
                unsafe
                {
                    int rate = AudioFormat.SampleRate;
                    if (speex_echo_ctl(_state, SpeexEchoSetSamplingRate, &rate) != 0)
                        throw new InvalidOperationException("speex_echo_ctl sampling-rate failed");
                }
                int needed = FrameSize * referenceChannels;
                if (_reference.Length < needed) _reference = new short[needed];
                configured = true;
            }
            catch (Exception ex)
            {
                DestroyStateLocked();
                _available = false;
                ReferenceChannels = 0;
                initError = ex;
            }
        }
        if (configured)
            Serilog.Log.Information("SpeexAecProcessor: AEC 配置完成 ReferenceChannels={Channels}", referenceChannels);
        else if (initError != null)
            ThreadPool.QueueUserWorkItem(_ => Serilog.Log.Error(initError, "SpeexAecProcessor: AEC 初始化失败，已旁路"));
    }

    public unsafe void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output)
    {
        if (microphone.Length < FrameSize || output.Length < FrameSize)
            throw new ArgumentException("AEC microphone buffers must contain at least 480 samples.");

        if (!_available || _disposed || referenceChannels <= 0 || referenceInterleaved.Length < FrameSize * referenceChannels)
        {
            CopySanitized(microphone, output);
            return;
        }

        Exception? processError = null;
        lock (_stateLock)
        {
            if (_disposed || !_available || _state == IntPtr.Zero || referenceChannels != ReferenceChannels)
            {
                CopySanitized(microphone, output);
                return;
            }

            try
            {
                for (int i = 0; i < FrameSize; i++) _mic[i] = FloatToInt16(microphone[i]);
                int referenceSamples = FrameSize * referenceChannels;
                for (int i = 0; i < referenceSamples; i++) _reference[i] = FloatToInt16(referenceInterleaved[i]);

                fixed (short* micPtr = _mic)
                fixed (short* refPtr = _reference)
                fixed (short* outPtr = _output)
                    speex_echo_cancellation(_state, micPtr, refPtr, outPtr);

                for (int i = 0; i < FrameSize; i++) output[i] = _output[i] / 32768f;
            }
            catch (Exception ex)
            {
                _available = false;
                DestroyStateLocked();
                ReferenceChannels = 0;
                CopySanitized(microphone, output);
                processError = ex;
            }
        }
        if (processError != null)
            ThreadPool.QueueUserWorkItem(_ => Serilog.Log.Error(processError, "SpeexAecProcessor: 处理异常，AEC 已自动旁路"));
    }

    private static void CopySanitized(float[] source, float[] destination)
    {
        for (int i = 0; i < FrameSize; i++)
        {
            float s = source[i];
            destination[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
        }
    }

    private static short FloatToInt16(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        float clamped = Math.Clamp(sample, -1f, 1f);
        return (short)Math.Clamp((int)MathF.Round(clamped * 32767f), short.MinValue, short.MaxValue);
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            if (_state != IntPtr.Zero)
            {
                try { speex_echo_state_reset(_state); } catch { }
            }
        }
    }

    private void DestroyStateLocked()
    {
        if (_state != IntPtr.Zero)
        {
            try { speex_echo_state_destroy(_state); } catch { }
            _state = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            DestroyStateLocked();
            _available = false;
            ReferenceChannels = 0;
        }
    }
}
