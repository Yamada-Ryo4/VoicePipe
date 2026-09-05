using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class MicrophoneFrameProcessorTests
{
    private sealed class ImmediateDenoiser : IAudioFrameDenoiser
    {
        public bool Available => true;
        public void ProcessFrame(float[] input, float[] output) => Array.Copy(input, output, output.Length);
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class RecordingAec : IAudioFrameEchoCanceller
    {
        public bool Available => true;
        public int ReferenceChannels { get; private set; }
        public int Calls { get; private set; }
        public int ResetCalls { get; private set; }
        public int? StreamDelayMs { get; private set; }
        public int SetDelayCalls { get; private set; }

        public void Configure(int referenceChannels) => ReferenceChannels = referenceChannels;

        public void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output)
        {
            Calls++;
            Assert.Equal(ReferenceChannels, referenceChannels);
            Array.Copy(microphone, output, output.Length);
        }

        public void SetStreamDelayMs(int delayMs)
        {
            SetDelayCalls++;
            StreamDelayMs = delayMs;
        }
        public void Reset() => ResetCalls++;
        public void Dispose() { }
    }

    private sealed class ConstantReference : IAecReferenceProvider
    {
        public int ChannelCount { get; set; } = 2;
        public int Generation { get; set; }
        public AudioPacketTiming? Timing { get; set; }
        public bool IncrementGenerationDuringRead { get; set; }
        public bool HasFrame { get; set; } = true;

        public bool TryGetLastPacketTiming(out AudioPacketTiming timing)
        {
            timing = Timing.GetValueOrDefault();
            return Timing.HasValue;
        }

        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (!HasFrame) return false;
            if (IncrementGenerationDuringRead) Generation++;
            Array.Fill(interleaved, 0.1f, 0, frameSize * ChannelCount);
            return true;
        }
    }

    [Fact]
    public void AecEnabled_ProcessesCurrentFrameWithoutAddingAFrameDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference();
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec);
        processor.EchoCancellationEnabled = true;
        processor.ReferenceProvider = reference;

        var frame = StereoFrame(0.3f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(1, aec.Calls);
        Assert.All(frame, sample => Assert.Equal(0.3f, sample, 5));
    }

    [Fact]
    public void AecTelemetry_DoesNotAddDelayWritesResetsOrOutputChanges()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            Timing = new AudioPacketTiming(7_120, 50_000_000, MicrophoneFrameProcessor.FrameSize)
        };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        for (int frameIndex = 0; frameIndex < 12; frameIndex++)
        {
            var frame = StereoFrame(0.3f);
            processor.ProcessStereo48k(
                frame,
                frame.Length,
                devicePosition: (ulong)(10_000 + frameIndex * MicrophoneFrameProcessor.FrameSize),
                qpcPosition100Ns: (ulong)(50_600_000 + frameIndex * 100_000),
                timestampReliable: true);
            Assert.All(frame, sample => Assert.Equal(0.3f, sample, 5));
        }

        Assert.Equal(1, aec.SetDelayCalls);
        Assert.Equal(0, aec.ResetCalls);
        Assert.Equal(12, aec.Calls);
    }

    [Fact]
    public void NativeSpeex_ProcessesZeroFrameWithoutFailure()
    {
        using var aec = new SpeexAecProcessor();
        Assert.True(aec.Available);
        aec.Configure(1);
        Assert.True(aec.Available);
        Assert.Equal(1, aec.ReferenceChannels);

        var mic = new float[MicrophoneFrameProcessor.FrameSize];
        var reference = new float[MicrophoneFrameProcessor.FrameSize];
        var output = new float[MicrophoneFrameProcessor.FrameSize];
        aec.ProcessFrame(mic, reference, 1, output);

        Assert.All(output, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void AecEnabledWithoutReference_FailsOpenToMicrophone()
    {
        var aec = new RecordingAec();
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec);
        processor.EchoCancellationEnabled = true;

        var frame = StereoFrame(-0.25f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(0, aec.Calls);
        Assert.All(frame, sample => Assert.Equal(-0.25f, sample, 5));
    }

    [Fact]
    public void AecDisabledWithReference_StillAdaptsButOutputsDryMicrophone()
    {
        var aec = new RecordingAec();
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec)
        {
            ReferenceProvider = new ConstantReference(),
            EchoCancellationEnabled = false,
            DenoiseEnabled = false
        };

        var frame = StereoFrame(0.3f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(1, aec.Calls);
        Assert.All(frame, sample => Assert.Equal(0.3f, sample, 5));
    }

    [Fact]
    public void ReferenceTemporarilyUnavailable_DoesNotCallOrResetEchoCanceller()
    {
        // 合同：provider 存在但本帧暂时不可用（HasFrame=false，模拟短时 rebuffer）时，
        // AEC 既不被调用也不被 Reset，麦克风直通输出。generation 也不变。
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            HasFrame = false
        };
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true,
            DenoiseEnabled = false
        };

        var frame = StereoFrame(0.45f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(0, aec.Calls);
        Assert.Equal(0, aec.ResetCalls);
        Assert.All(frame, sample => Assert.Equal(0.45f, sample, 5));
    }

    [Fact]
    public void ReferenceUnavailableWhileAecSwitchOff_DoesNotPretendToAdapt()
    {
        // 合同：AEC 开关关闭且本帧 reference 不可用时，AEC 不被调用、不被 Reset，
        // 也不假装在适应（不会因 HasFrame=false 触发任何 AEC 路径）。
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            HasFrame = false
        };
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = false,
            DenoiseEnabled = false
        };

        var frame = StereoFrame(0.55f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(0, aec.Calls);
        Assert.Equal(0, aec.ResetCalls);
        Assert.All(frame, sample => Assert.Equal(0.55f, sample, 5));
    }

    [Fact]
    public void ReferenceGenerationChange_ResetsEchoCancellerBeforeProcessingNewSource()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        var first = StereoFrame(0.2f);
        processor.ProcessStereo48k(first, first.Length);
        int resetsAfterFirstSource = aec.ResetCalls;

        reference.Generation = 2;
        var second = StereoFrame(0.2f);
        processor.ProcessStereo48k(second, second.Length);

        Assert.Equal(resetsAfterFirstSource + 1, aec.ResetCalls);
        Assert.Equal(2, aec.Calls);
    }

    [Fact]
    public void ReferenceGenerationChangingDuringRead_ResetsBeforeProcessingThatFrame()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            IncrementGenerationDuringRead = true
        };
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        var frame = StereoFrame(0.2f);
        processor.ProcessStereo48k(frame, frame.Length);

        Assert.Equal(1, aec.ResetCalls);
        Assert.Equal(1, aec.Calls);
    }

    [Fact]
    public void ReliablePacketQpc_SetsAecStreamDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            Timing = new AudioPacketTiming(7_120, 50_000_000, MicrophoneFrameProcessor.FrameSize)
        };
        // 显式传 ObserveOnlyRaw：本测试验证单帧立即应用 raw delay，
        // 而 Stabilized 模式需要 7 帧 bootstrap。
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.ObserveOnlyRaw)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        var frame = StereoFrame(0.2f);
        processor.ProcessStereo48k(
            frame,
            frame.Length,
            devicePosition: 10_000,
            qpcPosition100Ns: 50_600_000,
            timestampReliable: true);

        Assert.Equal(60, aec.StreamDelayMs);
    }

    [Fact]
    public void ObserveOnlyDelayMode_StillAppliesRawDelayImmediately()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            Timing = new AudioPacketTiming(7_120, 50_000_000, MicrophoneFrameProcessor.FrameSize)
        };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.ObserveOnlyRaw)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        var frame = StereoFrame(0.2f);
        processor.ProcessStereo48k(frame, frame.Length, 10_000, 50_600_000, true);

        Assert.Equal(1, aec.SetDelayCalls);
        Assert.Equal(60, aec.StreamDelayMs);
        Assert.Equal(60, processor.DelaySnapshot.RawDelayMs);
    }

    [Fact]
    public void MissingReferenceTiming_InvalidatesCandidatesWithoutWritingZeroDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Timing = null };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.ObserveOnlyRaw)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        var frame = StereoFrame(0.2f);
        processor.ProcessStereo48k(frame, frame.Length, 10_000, 50_600_000, true);

        Assert.Equal(0, aec.SetDelayCalls);
        Assert.True(processor.DelaySnapshot.InvalidSamples > 0);
    }

    [Fact]
    public void NativeAuto_ObservesQpcDelayButDoesNotWriteExternalDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.NativeAuto)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        FeedReliableFrames(processor, reference, 7, 60);

        Assert.Equal(60, processor.DelaySnapshot.RawDelayMs);
        Assert.Equal(60, processor.DelaySnapshot.MedianDelayMs);
        Assert.Equal(60, processor.DelaySnapshot.AppliedDelayMs);
        Assert.Equal(0, aec.SetDelayCalls);
        Assert.Equal(7, aec.Calls);
    }

    [Fact]
    public void StabilizedDelayMode_WaitsForSevenReliableFrames()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        FeedReliableFrames(processor, reference, 6, 60);
        Assert.Equal(0, aec.SetDelayCalls);

        FeedReliableFrames(processor, reference, 1, 60, startingFrame: 6);
        Assert.Equal(1, aec.SetDelayCalls);
        Assert.Equal(60, aec.StreamDelayMs);
    }

    [Fact]
    public void SourceGenerationChange_ResetsDelayBootstrapWithAec()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        FeedReliableFrames(processor, reference, 7, 60);
        int delayCalls = aec.SetDelayCalls;
        int resetCalls = aec.ResetCalls;

        reference.Generation++;
        FeedReliableFrames(processor, reference, 1, 60, startingFrame: 7);

        Assert.Equal(delayCalls, aec.SetDelayCalls);
        Assert.Equal(resetCalls + 1, aec.ResetCalls);
    }

    [Fact]
    public void TimestampError_PreservesLastAppliedNativeDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        FeedReliableFrames(processor, reference, 7, 60);
        int calls = aec.SetDelayCalls;
        reference.Timing = null;
        var frame = StereoFrame(0.2f);
        processor.ProcessStereo48k(frame, frame.Length, 0, 0, false);

        Assert.Equal(calls, aec.SetDelayCalls);
        Assert.Equal(60, aec.StreamDelayMs);
    }

    [Fact]
    public void DefaultProcessorUsesNativeAutoDelayMode()
    {
        var aec = new RecordingAec();
        using var processor = new MicrophoneFrameProcessor(new ImmediateDenoiser(), aec);
        Assert.Equal(AecDelayMode.NativeAuto, processor.DelayMode);
    }

    [Fact]
    public void GenerationChange_ReLogsColdStartFirstFrameAndFirstStableDelay()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        Assert.Equal(0, processor.ColdStartAecFrameLogCount);
        Assert.Equal(0, processor.ColdStartStableDelayLogCount);

        // 喂 7 帧让首次稳定日志触发（Stabilized bootstrap=7）。
        // 第 1 帧触发 AEC冷启动首帧，第 7 帧触发 AEC延迟首次稳定。
        FeedReliableFrames(processor, reference, 7, 60);
        Assert.Equal(1, processor.ColdStartAecFrameLogCount);
        Assert.Equal(1, processor.ColdStartStableDelayLogCount);

        // generation 变化（真实切源/discontinuity）-> 冷启动日志状态必须重置，
        // 新 generation 的冷启动阶段重新可观测。
        reference.Generation++;
        FeedReliableFrames(processor, reference, 7, 60, startingFrame: 7);

        // 新 epoch：AEC冷启动首帧 +1（在新 generation 首帧处理时触发）
        Assert.Equal(2, processor.ColdStartAecFrameLogCount);
        // 新 epoch：AEC延迟首次稳定 +1（在新 generation 7 帧后触发）
        Assert.Equal(2, processor.ColdStartStableDelayLogCount);
    }

    [Fact]
    public void DoubleTalkDiagnostics_AccumulatesEnergyAcrossFrames()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        Assert.Equal(0, processor.DoubleTalkDiagFrameCount);

        // 喂 3 帧：麦克风=0.3，参考=0.1，AEC mock 输出=麦克风原样（RecordingAec 复制 mic->output）
        FeedReliableFrames(processor, reference, 3, 60);

        Assert.True(processor.DoubleTalkDiagFrameCount >= 3,
            $"应累积至少 3 帧，actual={processor.DoubleTalkDiagFrameCount}");
        Assert.True(processor.MicSumSq > 0, "麦克风能量应非零");
        Assert.True(processor.RefSumSq > 0, "参考能量应非零");
        Assert.True(processor.OutSumSq > 0, "输出能量应非零");
    }

    [Fact]
    public void DoubleTalkDiagnostics_ResetsOnGenerationChange()
    {
        var aec = new RecordingAec();
        var reference = new ConstantReference { ChannelCount = 1, Generation = 1 };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.Stabilized)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true
        };

        FeedReliableFrames(processor, reference, 7, 60);
        int framesBeforeGenChange = processor.DoubleTalkDiagFrameCount;
        Assert.True(framesBeforeGenChange > 0);

        // generation 变化 -> ResetEchoCancellerForGeneration 清零累积器，
        // 随后新 epoch 第一帧重新采集。因此 DoubleTalkDiagFrameCount 应从旧值
        // 重置为 1（而非 0），且旧 epoch 的能量被丢弃。
        reference.Generation++;
        FeedReliableFrames(processor, reference, 1, 60, startingFrame: 7);

        Assert.Equal(1, processor.DoubleTalkDiagFrameCount);
        Assert.True(processor.MicSumSq > 0, "新 epoch 第一帧应重新采集能量");
    }

    [Fact]
    public void DoubleTalkDiagnostics_ComputesErleCorrectly()
    {
        // 用一个自定义 AEC，输出固定衰减的麦克风（模拟 20dB ERLE）。
        // 20dB ERLE: output_amplitude = mic / 10
        var aec = new AttenuatingAec(attenuation: 0.1f);
        var reference = new ConstantReference
        {
            ChannelCount = 1,
            Generation = 1,
            Timing = new AudioPacketTiming(0, 50_000_000, MicrophoneFrameProcessor.FrameSize)
        };
        using var processor = new MicrophoneFrameProcessor(
            new ImmediateDenoiser(), aec, AecDelayMode.ObserveOnlyRaw)
        {
            ReferenceProvider = reference,
            EchoCancellationEnabled = true,
            DenoiseEnabled = false
        };

        // 喂一帧恒定幅值麦克风=0.5
        var frame = StereoFrame(0.5f);
        processor.ProcessStereo48k(frame, frame.Length, 0, 50_600_000, true);

        // 麦克风 RMS = 0.5 -> -6.02 dBFS
        // AEC 输出 RMS = 0.05 -> -26.02 dBFS
        // ERLE = -6.02 - (-26.02) = 20 dB
        double micDb = 20 * Math.Log10(0.5);
        double outDb = 20 * Math.Log10(0.05);
        double expectedErle = micDb - outDb;

        // 验证累积器内部值与预期 ERLE 一致
        double micRms = Math.Sqrt(processor.MicSumSq / processor.DoubleTalkDiagFrameCount / MicrophoneFrameProcessor.FrameSize);
        double outRms = Math.Sqrt(processor.OutSumSq / processor.DoubleTalkDiagFrameCount / MicrophoneFrameProcessor.FrameSize);
        double actualErle = 20 * Math.Log10(micRms) - 20 * Math.Log10(outRms);

        Assert.Equal(0.5, micRms, 4);
        Assert.Equal(0.05, outRms, 4);
        Assert.Equal(expectedErle, actualErle, 1);
    }

    private sealed class AttenuatingAec : IAudioFrameEchoCanceller
    {
        private readonly float _attenuation;
        public AttenuatingAec(float attenuation) => _attenuation = attenuation;
        public bool Available => true;
        public int ReferenceChannels { get; private set; }
        public void Configure(int referenceChannels) => ReferenceChannels = referenceChannels;
        public void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output)
        {
            for (int i = 0; i < microphone.Length; i++)
                output[i] = microphone[i] * _attenuation;
        }
        public void SetStreamDelayMs(int delayMs) { }
        public void Reset() { }
        public void Dispose() { }
    }

    private static void FeedReliableFrames(
        MicrophoneFrameProcessor processor,
        ConstantReference reference,
        int count,
        int delayMs,
        int startingFrame = 0)
    {
        // 每10ms推进两个时钟100_000个100ns单位，保持固定差值 delayMs。
        // mic QPC = refQpc + delayMs*10_000
        for (int i = 0; i < count; i++)
        {
            int frameIdx = startingFrame + i;
            ulong refQpc = 50_000_000UL + (ulong)frameIdx * 100_000UL;
            ulong micQpc = refQpc + (ulong)(delayMs * 10_000);
            ulong micDevice = (ulong)(frameIdx * MicrophoneFrameProcessor.FrameSize);
            reference.Timing = new AudioPacketTiming(
                micDevice, refQpc, MicrophoneFrameProcessor.FrameSize);
            var frame = StereoFrame(0.2f);
            processor.ProcessStereo48k(frame, frame.Length, micDevice, micQpc, true);
        }
    }

    private static float[] StereoFrame(float value)
    {
        var samples = new float[MicrophoneFrameProcessor.FrameSize * 2];
        Array.Fill(samples, value);
        return samples;
    }
}
