using NAudio.Wave;

namespace VoicePipe.Audio;

/// <summary>
/// 双路 PCM 混音引擎（Pull 模型）。
/// 实现 IWaveProvider，由 WasapiOut 按需拉取数据，保证输出速率与设备时钟严格同步。
///
/// 性能优化：
/// - 预分配固定缓冲区，常规 Read() 内零堆分配
/// - 波形与频谱分析内联到 Read()，消除额外的 lock + 数组拷贝
/// - 重采样使用缓存的缓冲区
/// </summary>
public class AudioMixEngine : IWaveProvider, IDisposable
{
    // 慢速跨时钟漂移吸收水位：持续高于 40 ms 超过 4 次消费回调时，每次温和吸收 1 个立体声帧（0.02 ms）
    // 并做短边界平滑，无感知吸收正向时钟漂移（吸收速率与消费回调周期成反比，10 ms 回调约 2000 ppm）。
    private const int DriftHighWatermarkSamples = AudioFormat.SampleRate * AudioFormat.Channels * 40 / 1000;
    private const int DriftConfirmReads = 4;
    // 应急防堆积上限：仅当严重调度卡顿/冷启动突发导致积压超 80 ms 时，才原子裁剪到最新 30 ms，
    // 并通知消费者在输出边界执行短交叉淡化，避免生硬咔哒声。
    internal const int MaxLowLatencyQueueSamples = AudioFormat.SampleRate * AudioFormat.Channels * 80 / 1000;
    internal const int TargetLowLatencyQueueSamples = AudioFormat.SampleRate * AudioFormat.Channels * 30 / 1000;
    internal const int DriftSmoothFrames = 6; // ~0.125 ms 极短接缝过渡（仅针对 1 帧慢漂移，避免 128 帧静态 DC 失真）
    internal const int EmergencyCrossfadeFrames = 128; // ~2.67 ms 应急大裁剪接缝平滑

    // RingBuffer 最小容量按 100 ms 请求（9600 交错样本），内部向上取 2 的幂至 16384 样本（~170.7 ms）。
    // 配合上方慢速漂移吸收与 80 ms 应急上限，既容忍 WASAPI/蓝牙抖动又防止隐性延迟堆积。
    private readonly RingBuffer _appBuffer = new(AudioFormat.SampleRate * AudioFormat.Channels * 100 / 1000);
    private readonly RingBuffer _micBuffer = new(AudioFormat.SampleRate * AudioFormat.Channels * 100 / 1000);

    // ★ 本地监听（把混音送到耳机/默认播放设备）专用的独立缓冲。
    //   完全独立于 VB-Cable 输出路径：Read() 在生成 VB-Cable 数据的同一循环里顺手把监听信号写进这里，
    //   由独立的 MonitorProvider + WasapiOut 拉取。绝不影响 VB-Cable 的 10ms 低延迟。
    private readonly RingBuffer _monitorBuffer = new(AudioFormat.SampleRate * AudioFormat.Channels * 100 / 1000);

    // 麦克风降噪与回声消除：WebRTC AEC3 → DeepFilterNet3，仅作用于 Mic_Path。
    // 在 FeedMic 中 Resample 到统一采样率（48000）立体声之后、写入 _micBuffer 之前处理。
    // 关闭时为纯直通（保留立体声）；原生库不可用时自动安全旁路。App_Path 永不经过。(Req 4.4/4.9)
    private readonly MicrophoneFrameProcessor _micProcessor;

    public AudioMixEngine() : this(new MicrophoneFrameProcessor()) { }

    internal AudioMixEngine(MicrophoneFrameProcessor micProcessor)
    {
        _micProcessor = micProcessor ?? throw new ArgumentNullException(nameof(micProcessor));
    }

    private volatile bool _micMuted;
    public bool MicMuted
    {
        get => _micMuted;
        set => _micMuted = value;
    }

    // ── 本地监听（耳机回放）控制 ──
    private volatile bool _monitorEnabled;
    private volatile bool _monitorApp;
    private volatile bool _monitorMic;

    // 跨时钟微漂移与应急裁剪边界平滑状态
    private long _micDroppedSamplesTotal;
    private int _micDriftStreak;
    private float _lastMicOutL;
    private float _lastMicOutR;

    private long _monitorDroppedSamplesTotal;
    private int _monitorDriftStreak;
    private float _lastMonitorOutL;
    private float _lastMonitorOutR;

    internal long MicDroppedSamplesTotal => Interlocked.Read(ref _micDroppedSamplesTotal);
    internal long MonitorDroppedSamplesTotal => Interlocked.Read(ref _monitorDroppedSamplesTotal);

    /// <summary>本地监听主开关：把混音送到耳机/物理播放设备。仅影响独立监听缓冲，不碰 VB-Cable 路径。</summary>
    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set
        {
            _monitorEnabled = value;
            if (!value) ClearMonitorBuffer();
        }
    }

    /// <summary>原子推进监听 RingBuffer 代次并清空队列，阻止正在进行的 Read() 把旧代次监听 PCM 写回。</summary>
    internal void ClearMonitorBuffer()
    {
        _monitorBuffer.Clear();
        Volatile.Write(ref _monitorDriftStreak, 0);
    }

    /// <summary>清空 App 缓冲（例如切到纯麦克风直通时立即截断旧 App 队列残留）。</summary>
    internal void ClearAppBuffer() => _appBuffer.Clear();

    /// <summary>清零最近一次混音输出峰值，避免完全停机后 UI 电平条残留最后一帧。</summary>
    internal void ClearOutputPeak() => _lastMicOutputPeak = 0f;

    private volatile bool _appRouteActive = true;

    /// <summary>设置 App 混音路由开关；停用时同时清空 App 与监听缓冲，并在 Read() 交付前屏蔽已在途取出的旧 App 分量。</summary>
    internal void SetAppRouteActive(bool active)
    {
        _appRouteActive = active;
        if (!active)
        {
            _appBuffer.Clear();
            ClearMonitorBuffer();
        }
    }

    public bool MonitorApp
    {
        get => _monitorApp;
        set => _monitorApp = value;
    }

    public bool MonitorMic
    {
        get => _monitorMic;
        set => _monitorMic = value;
    }

    private float _monitorGain = 1.0f;
    private volatile float _monitorGainAmp = 1.0f;

    public float MonitorGain
    {
        get => _monitorGain;
        set
        {
            float clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, 2f) : 1.0f;
            _monitorGain = clamped;
            _monitorGainAmp = MathF.Pow(clamped, GainExponent);
        }
    }

    internal RingBuffer MonitorBuffer => _monitorBuffer;
    internal RingBuffer MicBuffer => _micBuffer;

    private static float SanitizeSample(float x) => float.IsFinite(x) ? x : 0f;

    private static void ApplySeamCrossfade(float[] dest, int offset, int readSamples, int maxFadeFrames, float prevL, float prevR)
    {
        int fadeFrames = Math.Min(maxFadeFrames, readSamples / AudioFormat.Channels);
        if (fadeFrames <= 0) return;
        float safePrevL = SanitizeSample(prevL);
        float safePrevR = SanitizeSample(prevR);
        for (int f = 0; f < fadeFrames; f++)
        {
            float t = (f + 1f) / (fadeFrames + 1f);
            int idxL = offset + f * 2;
            int idxR = idxL + 1;
            float curL = SanitizeSample(dest[idxL]);
            float curR = SanitizeSample(dest[idxR]);
            dest[idxL] = safePrevL * (1f - t) + curL * t;
            dest[idxR] = safePrevR * (1f - t) + curR * t;
        }
    }

    /// <summary>供 MonitorProvider 原子消费监听缓冲，并在发生漂移微调或应急裁剪时执行分级接缝平滑。</summary>
    internal int ReadMonitorSamples(float[] dest, int offset, int count)
    {
        if (dest == null) throw new ArgumentNullException(nameof(dest));
        if (offset < 0 || count < 0 || offset > dest.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count), "Monitor read range exceeds destination buffer.");
        if (count == 0) return 0;

        if (_monitorBuffer.Available > DriftHighWatermarkSamples)
        {
            _monitorDriftStreak++;
            if (_monitorDriftStreak >= DriftConfirmReads)
            {
                int dropped = _monitorBuffer.DropOldest(AudioFormat.Channels, AudioFormat.Channels);
                if (dropped > 0) Interlocked.Add(ref _monitorDroppedSamplesTotal, dropped);
            }
        }
        else
        {
            _monitorDriftStreak = 0;
        }
        int read = _monitorBuffer.Read(dest, offset, count, out bool hadEmergencyDrop, out bool hadDriftDrop);
        if (read >= AudioFormat.Channels)
        {
            if (hadEmergencyDrop)
                ApplySeamCrossfade(dest, offset, read, EmergencyCrossfadeFrames, _lastMonitorOutL, _lastMonitorOutR);
            else if (hadDriftDrop)
                ApplySeamCrossfade(dest, offset, read, DriftSmoothFrames, _lastMonitorOutL, _lastMonitorOutR);
        }
        if (read < count)
        {
            // 欠载时 MonitorProvider 会在尾部淡出并清零，下一块衔接起点实际为 0f。
            _lastMonitorOutL = 0f;
            _lastMonitorOutR = 0f;
        }
        else if (read >= AudioFormat.Channels)
        {
            _lastMonitorOutL = SanitizeSample(dest[offset + read - 2]);
            _lastMonitorOutR = SanitizeSample(dest[offset + read - 1]);
        }
        return read;
    }

    private volatile bool _vbCableActive;
    public bool VbCableActive
    {
        get => _vbCableActive;
        set => _vbCableActive = value;
    }

    /// <summary>DeepFilterNet3 麦克风降噪开关。仅 Mic_Path。(Req 4.5/4.8)</summary>
    public bool NoiseGateEnabled
    {
        get => _micProcessor.DenoiseEnabled;
        set => _micProcessor.DenoiseEnabled = value;
    }

    public bool DenoiseInitializing => _micProcessor.DenoiseInitializing;
    public bool DenoiseAvailable => _micProcessor.DenoiseAvailable;
    public bool DenoiseHasFailed => _micProcessor.DenoiseHasFailed;
    public string ActiveDenoiserName => _micProcessor.ActiveDenoiserName;

    /// <summary>降噪强度（0~1，映射 DeepFilterNet3 原生衰减上限 0~24 dB；0=旁路原声）。仅 Mic_Path。</summary>
    public float DenoiseStrength
    {
        get => _micProcessor.DenoiseWetMix;
        set => _micProcessor.DenoiseWetMix = value;
    }

    /// <summary>消除扬声器声学回声。仅 Mic_Path，处理顺序在 DeepFilterNet3 之前。</summary>
    public bool EchoCancellationEnabled
    {
        get => _micProcessor.EchoCancellationEnabled;
        set => _micProcessor.EchoCancellationEnabled = value;
    }

    public bool EchoCancellationAvailable => _micProcessor.EchoCancellationAvailable;
    public string EchoCancellationStatus => _micProcessor.EchoCancellationStatus;
    public string EchoCancellationBackend => _micProcessor.EchoCancellationBackend;

    internal void SetAecReferenceProvider(IAecReferenceProvider? provider)
        => _micProcessor.ReferenceProvider = provider;

    /// <summary>保留字段以兼容旧设置/UI 绑定；DeepFilterNet3 自动工作，不使用阈值。</summary>
    public float NoiseGateThreshold { get; set; }

    private const float GainExponent = 1.7f;
    internal const float MaxMicGain = 3.0f;

    private float _appGain = 0.30f;
    private float _micGain = 1.0f;
    private volatile float _appGainAmp = MathF.Pow(0.30f, GainExponent);
    private volatile float _micGainAmp = 1.0f;
    private volatile float _lastMicOutputPeak;

    /// <summary>最近一次混音块中，经过 MicGain 放大与 SoftLimit 后的麦克风输出峰值（0~1）。</summary>
    public float LastMicOutputPeak => _lastMicOutputPeak;

    public float AppGain
    {
        get => _appGain;
        set
        {
            float clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, 2f) : 0.30f;
            _appGain = clamped;
            _appGainAmp = MathF.Pow(clamped, GainExponent);
        }
    }

    public float MicGain
    {
        get => _micGain;
        set
        {
            float clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, MaxMicGain) : 1.0f;
            _micGain = clamped;
            _micGainAmp = MathF.Pow(clamped, GainExponent);
        }
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);

    private const int MaxSamplesPerRead = 4096;
    private readonly float[] _appTemp = new float[MaxSamplesPerRead];
    private readonly float[] _micTemp = new float[MaxSamplesPerRead];
    private readonly float[] _monitorTemp = new float[MaxSamplesPerRead];
    private readonly float[] _standaloneAppTemp = new float[MaxSamplesPerRead];
    private readonly float[] _standaloneMicTemp = new float[MaxSamplesPerRead];

    private float[]? _resampleStereoCache;
    private float[]? _monoStereoCache;
    private StreamingLinearResampler? _micResampler;
    private int _micResamplerSourceRate;
    private ulong _micResamplerEpochDevicePosition;
    private long _micResamplerSourceFramesProcessed;
    private bool _micResamplerHasEpoch;

    internal ulong LastMicPipelineQpcPosition100Ns { get; private set; }

    public void FeedApp(float[] samples) => _appBuffer.Write(samples);
    public void FeedApp(float[] samples, int count) => _appBuffer.Write(samples, 0, count);

    public void FeedMic(float[] samples, WaveFormat srcFormat) => FeedMic(samples, samples.Length, srcFormat);

    public void FeedMic(MicrophoneCapturePacket packet)
    {
        if (packet.HasDiscontinuity)
        {
            _micResampler?.Reset();
            _micResamplerHasEpoch = false;
            _micResamplerSourceFramesProcessed = 0;
            _micBuffer.Clear();
        }
        if (_micResampler != null && _micResamplerSourceRate != packet.Format.SampleRate)
        {
            _micResampler.Reset();
            _micResampler = null;
            _micResamplerSourceRate = 0;
            _micResamplerHasEpoch = false;
            _micResamplerSourceFramesProcessed = 0;
        }
        if (!_micResamplerHasEpoch)
        {
            _micResamplerEpochDevicePosition = packet.DevicePosition;
            _micResamplerSourceFramesProcessed = 0;
            _micResamplerHasEpoch = true;
        }
        double firstOutputSourcePosition = _micResampler?.NextOutputSourcePosition ?? 0;
        long packetSourceStart = _micResamplerSourceFramesProcessed;
        int sourceChannels = Math.Max(1, packet.Format.Channels);
        int sourceFrames = packet.Count / sourceChannels;
        var (buf, len) = Resample(packet.Samples, packet.Count, packet.Format);
        ulong pipelineDevicePosition = packet.DevicePosition;
        ulong qpc = packet.QpcPosition100Ns;
        if (packet.Format.SampleRate > 0 && packet.Format.SampleRate != AudioFormat.SampleRate)
        {
            _micResamplerSourceFramesProcessed += sourceFrames;
            double sourcePosition = firstOutputSourcePosition;
            pipelineDevicePosition = (ulong)Math.Max(0, Math.Round(
                (_micResamplerEpochDevicePosition + sourcePosition) * AudioFormat.SampleRate / packet.Format.SampleRate));
            if (qpc != 0)
            {
                // 重采样相位是累计源帧序号，而 WASAPI QPC 是包相对起点；用累计 _micResamplerSourceFramesProcessed
                // 计算包内偏移，杜绝部分驱动 DevicePosition 恒为 0 时 QPC 随时间线性发散。
                double offsetFrames = sourcePosition - packetSourceStart;
                long qpcOffset = (long)Math.Round(offsetFrames * 10_000_000d / packet.Format.SampleRate);
                qpc = qpcOffset >= 0 ? qpc + (ulong)qpcOffset : qpc - Math.Min(qpc, (ulong)-qpcOffset);
            }
        }
        LastMicPipelineQpcPosition100Ns = qpc;
        var processed = _micProcessor.ProcessPacket(buf, len, pipelineDevicePosition, qpc,
            packet.TimestampReliable, packet.HasDiscontinuity);
        WriteMicAtomic(processed.Samples, processed.Count);
    }

    public void FeedMic(float[] samples, int count, WaveFormat srcFormat)
    {
        var (buf, len) = Resample(samples, count, srcFormat);
        var processed = _micProcessor.ProcessPacket(buf, len);
        WriteMicAtomic(processed.Samples, processed.Count);
    }

    private void WriteMicAtomic(float[] samples, int count)
    {
        if (count <= 0) return;
        int dropped = _micBuffer.WriteAndTrimToLatest(
            samples, 0, count,
            MaxLowLatencyQueueSamples,
            TargetLowLatencyQueueSamples,
            AudioFormat.Channels);
        if (dropped > 0)
            Interlocked.Add(ref _micDroppedSamplesTotal, dropped);
    }

    private int ReadMicWithDriftControl(float[] dest, int samplesNeeded)
    {
        if (_micBuffer.Available > DriftHighWatermarkSamples)
        {
            _micDriftStreak++;
            if (_micDriftStreak >= DriftConfirmReads)
            {
                int dropped = _micBuffer.DropOldest(AudioFormat.Channels, AudioFormat.Channels);
                if (dropped > 0) Interlocked.Add(ref _micDroppedSamplesTotal, dropped);
            }
        }
        else
        {
            _micDriftStreak = 0;
        }

        int read = _micBuffer.Read(dest, 0, samplesNeeded, out bool hadEmergencyDrop, out bool hadDriftDrop);
        if (read >= AudioFormat.Channels)
        {
            if (hadEmergencyDrop)
                ApplySeamCrossfade(dest, 0, read, EmergencyCrossfadeFrames, _lastMicOutL, _lastMicOutR);
            else if (hadDriftDrop)
                ApplySeamCrossfade(dest, 0, read, DriftSmoothFrames, _lastMicOutL, _lastMicOutR);
        }

        if (samplesNeeded >= AudioFormat.Channels)
        {
            _lastMicOutL = SanitizeSample(dest[samplesNeeded - 2]);
            _lastMicOutR = SanitizeSample(dest[samplesNeeded - 1]);
        }
        return read;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        // 防整数溢出范围校验（offset > buffer.Length - count）。
        if (offset < 0 || count < 0 || offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count), "Read range exceeds destination buffer.");
        // 对齐到完整 float32 立体声帧（8 字节/帧）；尾随不足一帧的字节清零。
        int alignedBytes = count & ~7;
        int samplesNeeded = alignedBytes / 4;
        if (samplesNeeded == 0)
        {
            if (count > 0) Array.Clear(buffer, offset, count);
            return count;
        }

        var appBuf = samplesNeeded <= MaxSamplesPerRead ? _appTemp : new float[samplesNeeded];
        var micBuf = samplesNeeded <= MaxSamplesPerRead ? _micTemp : new float[samplesNeeded];
        Array.Clear(appBuf, 0, samplesNeeded);
        Array.Clear(micBuf, 0, samplesNeeded);

        // 在读取 App/Mic 之前统一采样三路代次，防止读取后遭遇 ResetMicProcessing/ClearMonitorBuffer 时旧麦穿透写入新监听缓冲。
        int appEpoch = _appBuffer.Epoch;
        int micEpoch = _micBuffer.Epoch;
        int monEpoch = _monitorBuffer.Epoch;
        if (_appRouteActive)
            _appBuffer.Read(appBuf, 0, samplesNeeded);
        ReadMicWithDriftControl(micBuf, samplesNeeded);

        float appGain = _appGainAmp;
        float micGain = _micGainAmp;

        bool monitorOn = _monitorEnabled;
        bool monApp, monMic;
        if (!monitorOn) { monApp = false; monMic = false; }
        else if (!_monitorApp && !_monitorMic) { monApp = true; monMic = true; }
        else { monApp = _monitorApp; monMic = _monitorMic; }
        float[]? monBuf = monitorOn
            ? (samplesNeeded <= MaxSamplesPerRead ? _monitorTemp : new float[samplesNeeded])
            : null;
        float monGain = _monitorGainAmp;

        // 交付前复核 App 与 Mic 代次：若读取后、混音前刚触发 StopAppOnly / ResetMicProcessing，立即屏蔽已取入的旧分量。
        bool appStillValid = _appRouteActive && _appBuffer.Epoch == appEpoch;
        bool micStillValid = _micBuffer.Epoch == micEpoch;

        float micPeakBlock = 0f;
        unsafe
        {
            fixed (byte* ptr = &buffer[offset])
            {
                float* fptr = (float*)ptr;
                for (int i = 0; i < samplesNeeded; i += 2)
                {
                    float appRawL = appStillValid && float.IsFinite(appBuf[i]) ? appBuf[i] : 0f;
                    float appRawR = appStillValid && float.IsFinite(appBuf[i + 1]) ? appBuf[i + 1] : 0f;
                    float micRawL = micStillValid && float.IsFinite(micBuf[i]) ? micBuf[i] : 0f;
                    float micRawR = micStillValid && float.IsFinite(micBuf[i + 1]) ? micBuf[i + 1] : 0f;

                    float appCompL = appRawL * appGain;
                    float appCompR = appRawR * appGain;
                    float micCompL = _micMuted ? 0f : micRawL * micGain;
                    float micCompR = _micMuted ? 0f : micRawR * micGain;

                    float micOutPk = MathF.Max(MathF.Abs(SoftLimit(micCompL)), MathF.Abs(SoftLimit(micCompR)));
                    if (micOutPk > micPeakBlock) micPeakBlock = micOutPk;

                    float mixedL = SoftLimit(appCompL + micCompL);
                    float mixedR = SoftLimit(appCompR + micCompR);
                    fptr[i] = mixedL;
                    fptr[i + 1] = mixedR;

                    // 每立体声帧（48 kHz）推入一次单声道最终混音输出，确保波形滚动速度与频谱频率轴严格对应 48 kHz。
                    float mixedMono = (mixedL + mixedR) * 0.5f;
                    WaveformAnalyzer.InlineSample(mixedMono);
                    SpectrumAnalyzer.InlineSample(mixedMono);

                    if (monBuf != null)
                    {
                        monBuf[i] = SoftLimit(((monApp ? appCompL : 0f) + (monMic ? micCompL : 0f)) * monGain);
                        monBuf[i + 1] = SoftLimit(((monApp ? appCompR : 0f) + (monMic ? micCompR : 0f)) * monGain);
                    }
                }
            }
        }
        _lastMicOutputPeak = micPeakBlock;
        if (alignedBytes < count)
            Array.Clear(buffer, offset + alignedBytes, count - alignedBytes);

        if (monBuf != null && _monitorEnabled)
        {
            int dropped = _monitorBuffer.WriteAndTrimIfEpoch(
                monEpoch,
                monBuf, 0, samplesNeeded,
                MaxLowLatencyQueueSamples,
                TargetLowLatencyQueueSamples,
                AudioFormat.Channels);
            if (dropped > 0)
                Interlocked.Add(ref _monitorDroppedSamplesTotal, dropped);
        }

        return count;
    }

    public void GenerateMonitorStandalone(float[] outBuf, int samplesNeeded)
    {
        if (outBuf == null) throw new ArgumentNullException(nameof(outBuf));
        if (samplesNeeded < 0 || samplesNeeded > outBuf.Length)
            throw new ArgumentOutOfRangeException(nameof(samplesNeeded), "Standalone monitor sample count exceeds destination buffer.");
        if (samplesNeeded == 0) return;

        var appBuf = samplesNeeded <= MaxSamplesPerRead ? _standaloneAppTemp : new float[samplesNeeded];
        var micBuf = samplesNeeded <= MaxSamplesPerRead ? _standaloneMicTemp : new float[samplesNeeded];
        Array.Clear(appBuf, 0, samplesNeeded);
        Array.Clear(micBuf, 0, samplesNeeded);

        int appEpoch = _appBuffer.Epoch;
        int micEpoch = _micBuffer.Epoch;
        if (_appRouteActive)
            _appBuffer.Read(appBuf, 0, samplesNeeded);
        ReadMicWithDriftControl(micBuf, samplesNeeded);

        float appGain = _appGainAmp;
        float micGain = _micGainAmp;

        bool monitorOn = _monitorEnabled;
        bool monApp, monMic;
        if (!monitorOn) { monApp = false; monMic = false; }
        else if (!_monitorApp && !_monitorMic) { monApp = true; monMic = true; }
        else { monApp = _monitorApp; monMic = _monitorMic; }
        float monGain = _monitorGainAmp;

        bool appStillValid = _appRouteActive && _appBuffer.Epoch == appEpoch;
        bool micStillValid = _micBuffer.Epoch == micEpoch;

        float micPeakBlock = 0f;
        int evenSamples = samplesNeeded & ~1;
        for (int i = 0; i < evenSamples; i += 2)
        {
            float appRawL = appStillValid && float.IsFinite(appBuf[i]) ? appBuf[i] : 0f;
            float appRawR = appStillValid && float.IsFinite(appBuf[i + 1]) ? appBuf[i + 1] : 0f;
            float micRawL = micStillValid && float.IsFinite(micBuf[i]) ? micBuf[i] : 0f;
            float micRawR = micStillValid && float.IsFinite(micBuf[i + 1]) ? micBuf[i + 1] : 0f;
            float appCompL = appRawL * appGain;
            float appCompR = appRawR * appGain;
            float micCompL = _micMuted ? 0f : micRawL * micGain;
            float micCompR = _micMuted ? 0f : micRawR * micGain;

            float micOutPk = MathF.Max(MathF.Abs(SoftLimit(micCompL)), MathF.Abs(SoftLimit(micCompR)));
            if (micOutPk > micPeakBlock) micPeakBlock = micOutPk;

            float mixedL = SoftLimit(appCompL + micCompL);
            float mixedR = SoftLimit(appCompR + micCompR);
            float mixedMono = (mixedL + mixedR) * 0.5f;
            WaveformAnalyzer.InlineSample(mixedMono);
            SpectrumAnalyzer.InlineSample(mixedMono);

            outBuf[i] = monitorOn
                ? SoftLimit(((monApp ? appCompL : 0f) + (monMic ? micCompL : 0f)) * monGain)
                : 0f;
            outBuf[i + 1] = monitorOn
                ? SoftLimit(((monApp ? appCompR : 0f) + (monMic ? micCompR : 0f)) * monGain)
                : 0f;
        }
        if (evenSamples < samplesNeeded) outBuf[evenSamples] = 0f;
        _lastMicOutputPeak = micPeakBlock;
    }

    private const float LimiterThreshold = 0.85f;
    private const float LimiterKnee = 0.15f;

    private static float SoftLimit(float x)
    {
        if (!float.IsFinite(x)) return 0f;
        float abs = MathF.Abs(x);
        if (abs <= LimiterThreshold) return x;
        float sign = x > 0 ? 1f : -1f;
        float excess = abs - LimiterThreshold;
        return sign * (LimiterThreshold + (1f - LimiterThreshold) * MathF.Tanh(excess / LimiterKnee));
    }

    private (float[] buf, int len) Resample(float[] input, int inputLen, WaveFormat srcFmt)
    {
        int channels = srcFmt.Channels;
        float[] workBuf = input;
        int workLen = inputLen;

        if (channels > 2)
        {
            int frames = inputLen / channels;
            int stereoLen = frames * 2;
            if (_resampleStereoCache == null || _resampleStereoCache.Length < stereoLen)
                _resampleStereoCache = new float[stereoLen];

            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += input[f * channels + c];
                float avg = sum / channels;
                _resampleStereoCache[f * 2] = avg;
                _resampleStereoCache[f * 2 + 1] = avg;
            }
            workBuf = _resampleStereoCache;
            workLen = stereoLen;
            channels = 2;
        }
        else if (channels == 1)
        {
            int stereoLen = inputLen * 2;
            if (_monoStereoCache == null || _monoStereoCache.Length < stereoLen)
                _monoStereoCache = new float[stereoLen];
            for (int i = 0; i < inputLen; i++)
            {
                _monoStereoCache[i * 2] = input[i];
                _monoStereoCache[i * 2 + 1] = input[i];
            }
            workBuf = _monoStereoCache;
            workLen = stereoLen;
            channels = 2;
        }

        if (srcFmt.SampleRate != AudioFormat.SampleRate)
        {
            if (_micResampler == null || _micResamplerSourceRate != srcFmt.SampleRate)
            {
                _micResampler = new StreamingLinearResampler(srcFmt.SampleRate, AudioFormat.SampleRate, channels);
                _micResamplerSourceRate = srcFmt.SampleRate;
                _micResamplerSourceFramesProcessed = 0;
            }
            int outputLen = _micResampler.Process(workBuf, workLen);
            return (_micResampler.OutputBuffer, outputLen);
        }

        if (_micResampler != null)
        {
            _micResampler.Reset();
            _micResampler = null;
            _micResamplerSourceRate = 0;
            _micResamplerSourceFramesProcessed = 0;
        }

        return (workBuf, workLen);
    }

    public void Reset()
    {
        _appBuffer.Clear();
        _micBuffer.Clear();
        ClearMonitorBuffer();
        _micResampler?.Reset();
        _micResamplerHasEpoch = false;
        _micResamplerSourceFramesProcessed = 0;
        Volatile.Write(ref _micDriftStreak, 0);
        _lastMicOutL = _lastMicOutR = 0f;
        _lastMonitorOutL = _lastMonitorOutR = 0f;
        _lastMicOutputPeak = 0f;
        _micProcessor.Reset();
    }

    /// <summary>仅清空各路环形缓冲与接缝平滑状态；复用同一活跃麦克风重建 Writer 时调用，保留已收敛的 AEC3 与预热好的降噪器状态。</summary>
    public void ResetBuffersPreserveMicProcessing()
    {
        _appBuffer.Clear();
        _micBuffer.Clear();
        ClearMonitorBuffer();
        Volatile.Write(ref _micDriftStreak, 0);
        _lastMicOutL = _lastMicOutR = 0f;
        _lastMonitorOutL = _lastMonitorOutR = 0f;
    }

    /// <summary>仅重置麦克风处理状态；切麦时即使复用 Writer 也必须调用，并清理旧麦已生成的监听缓冲。</summary>
    public void ResetMicProcessing()
    {
        _micBuffer.Clear();
        ClearMonitorBuffer();
        _micResampler?.Reset();
        _micResamplerHasEpoch = false;
        _micResamplerSourceFramesProcessed = 0;
        Volatile.Write(ref _micDriftStreak, 0);
        _lastMicOutL = _lastMicOutR = 0f;
        _lastMonitorOutL = _lastMonitorOutR = 0f;
        _lastMicOutputPeak = 0f;
        _micProcessor.Reset();
    }

    /// <summary>释放麦克风处理链持有的原生状态（WebRTC AEC3 / DeepFilterNet3）。应用退出时由管线调用。</summary>
    public void Dispose()
    {
        _micProcessor.Dispose();
    }
}
