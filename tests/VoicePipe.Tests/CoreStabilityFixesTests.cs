using System.Diagnostics;
using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public sealed class CoreStabilityFixesTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;

    private sealed class CountingDenoiser : IAudioFrameDenoiser
    {
        private readonly int _delaySamples;
        private readonly Queue<float> _delayLine = new();
        public CountingDenoiser(int delaySamples = FrameSize) => _delaySamples = delaySamples;
        public bool Available => true;
        public int DelaySamples => _delaySamples;
        public int ResetCalls { get; private set; }
        public void ProcessFrame(float[] input, float[] output)
        {
            if (_delaySamples == 0)
            {
                Array.Copy(input, output, FrameSize);
                return;
            }
            for (int i = 0; i < FrameSize; i++)
            {
                _delayLine.Enqueue(input[i]);
                output[i] = _delayLine.Count > _delaySamples ? _delayLine.Dequeue() : 0f;
            }
        }
        public void Reset()
        {
            ResetCalls++;
            _delayLine.Clear();
        }
        public void Dispose() { }
    }

    private sealed class RecordingStreamingAec : IStreamingAudioEchoCanceller
    {
        public bool Available => true;
        public int ReferenceChannels { get; private set; }
        public int ResetCalls { get; private set; }
        public List<float> RenderFirstSamples { get; } = new();
        public int CaptureCalls { get; private set; }
        public void Configure(int channels) => ReferenceChannels = channels;
        public void ProcessRenderFrame(float[] reference, int channels) => RenderFirstSamples.Add(reference[0]);
        public void ProcessCaptureFrame(float[] microphone, float[] output)
        {
            CaptureCalls++;
            Array.Copy(microphone, output, FrameSize);
        }
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
        {
            ProcessRenderFrame(reference, channels);
            ProcessCaptureFrame(microphone, output);
        }
        public void Reset() => ResetCalls++;
        public void Dispose() { }
    }

    private sealed class QueueReference : IAecReferenceProvider
    {
        private readonly Queue<float[]> _frames = new();
        public int ChannelCount => 2;
        public int Generation { get; set; } = 1;
        public int MaxFramesPerRead => 32;
        public void Enqueue(float value) => _frames.Enqueue(Enumerable.Repeat(value, FrameSize * 2).ToArray());
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (!_frames.TryDequeue(out var frame)) return false;
            Array.Copy(frame, interleaved, frame.Length);
            return true;
        }
    }

    [Fact]
    public void SmallPositionRoundingJitter_DoesNotTriggerDiscontinuity()
    {
        var channel = new RenderReferenceChannel("test", "test");
        var input = Enumerable.Repeat(.25f, FrameSize).ToArray();
        var output = new float[FrameSize];

        channel.Write(input, FrameSize, 1000, 10_000_000, true);
        Assert.True(channel.ReadFrame(output, 0, FrameSize, 0, 1));

        // +1 and -1 sample rounding jitter (common on SRC/APO endpoints) must not flush queue.
        channel.Write(input, FrameSize, 1000 + FrameSize + 1, 10_100_000, true);
        var r1 = channel.ReadFrameDetailed(output, 0, FrameSize, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Ready, r1.Status);
        Assert.Equal(0, r1.Events.PositionGaps);

        channel.Write(input, FrameSize, 1000 + FrameSize * 2, 10_200_000, true);
        var r2 = channel.ReadFrameDetailed(output, 0, FrameSize, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Ready, r2.Status);
        Assert.Equal(0, r2.Events.PositionGaps);
        Assert.Equal(0, channel.GetStats().Discontinuities);
    }

    [Fact]
    public void StuckZeroDevicePosition_DoesNotCauseFalsePositionGapStorm()
    {
        var channel = new RenderReferenceChannel("test", "test");
        var input = Enumerable.Repeat(.2f, FrameSize).ToArray();
        var output = new float[FrameSize];

        for (int i = 0; i < 50; i++)
        {
            channel.Write(input, FrameSize, devicePosition: 0, qpcPosition100Ns: 10_000_000UL + (ulong)i * 100_000UL, timestampReliable: true);
            var res = channel.ReadFrameDetailed(output, 0, FrameSize, 0, 1);
            Assert.Equal(RenderReferenceReadStatus.Ready, res.Status);
            Assert.Equal(0, res.Events.PositionGaps);
        }
        Assert.Equal(0, channel.GetStats().Discontinuities);
    }

    [Fact]
    public void RealRestartBackToZeroAfterAdvancing_StillDetectsPositionGap()
    {
        var channel = new RenderReferenceChannel("test", "test");
        var input = Enumerable.Repeat(.2f, FrameSize).ToArray();
        var output = new float[FrameSize];

        channel.Write(input, FrameSize, devicePosition: 4800, qpcPosition100Ns: 10_000_000UL, timestampReliable: true);
        Assert.True(channel.ReadFrame(output, 0, FrameSize, 0, 1));

        channel.Write(input, FrameSize, devicePosition: 0, qpcPosition100Ns: 10_100_000UL, timestampReliable: true);
        var res = channel.ReadFrameDetailed(output, 0, FrameSize, 0, 1);
        Assert.Equal(RenderReferenceReadStatus.Discontinuity, res.Status);
        Assert.Equal(1, res.Events.PositionGaps);
    }

    [Fact]
    public void MicDiscontinuity_DoesNotBlockAudioThreadAndQuarantinesStaleAudio()
    {
        var denoiser = new CountingDenoiser(FrameSize * 3);
        var aec = new RecordingStreamingAec();
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(denoiser, aec)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 1.0f,
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var loud = Enumerable.Repeat(.5f, FrameSize * 2).ToArray();
        var silence = new float[FrameSize * 2];

        // Fill denoiser delay buffer with loud pre-gap audio.
        for (int i = 0; i < 6; i++)
        {
            reference.Enqueue(.2f);
            processor.ProcessPacket(loud, loud.Length);
        }

        // After a mic WASAPI DataDiscontinuity on silence, stale pre-gap loud audio must NOT leak out.
        for (int i = 0; i < 6; i++)
        {
            reference.Enqueue(.2f);
            var outPkt = processor.ProcessPacket(silence, silence.Length, hasDiscontinuity: i == 0);
            double peak = outPkt.Samples.Take(outPkt.Count).Max(s => Math.Abs(s));
            Assert.True(peak < 0.001, $"Pre-discontinuity loud audio leaked on frame {i}: peak={peak}");
        }
    }

    private sealed class BlockingAsyncRebuildDenoiser : IAudioFrameDenoiser
    {
        private readonly object _sync = new();
        private readonly Queue<float> _delayLine = new();
        private readonly int _delaySamples;
        private volatile bool _initializing;
        private int _sessionGeneration;
        public ManualResetEventSlim RebuildGate { get; } = new(false);
        public int BeginAsyncResetCalls;
        public int SyncResetCalls;

        public BlockingAsyncRebuildDenoiser(int delaySamples = FrameSize * 3) => _delaySamples = delaySamples;
        public bool Available => !_initializing;
        public bool IsInitializing => _initializing;
        public bool SupportsNativeStrength => true;
        public int DelaySamples => _delaySamples;
        public int SessionGeneration => Volatile.Read(ref _sessionGeneration);

        public void ProcessFrame(float[] input, float[] output) => TryProcessFrame(input, output);

        public bool TryProcessFrame(float[] input, float[] output)
        {
            lock (_sync)
            {
                if (_initializing)
                {
                    IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                    return false;
                }
                for (int i = 0; i < FrameSize; i++)
                {
                    _delayLine.Enqueue(input[i]);
                    output[i] = _delayLine.Count > _delaySamples ? _delayLine.Dequeue() : 0f;
                }
                return true;
            }
        }

        public void BeginAsyncReset()
        {
            Interlocked.Increment(ref BeginAsyncResetCalls);
            _initializing = true;
            _ = Task.Run(() =>
            {
                RebuildGate.Wait(TimeSpan.FromSeconds(5));
                lock (_sync)
                {
                    _delayLine.Clear();
                    Interlocked.Increment(ref _sessionGeneration);
                    _initializing = false;
                }
            });
        }

        public void Reset()
        {
            Interlocked.Increment(ref SyncResetCalls);
            throw new InvalidOperationException("Synchronous Reset() must not be called on audio thread during discontinuity");
        }

        public void Dispose() => RebuildGate.Set();
    }

    private sealed class ToggleFailDenoiser : IAudioFrameDenoiser
    {
        private readonly Queue<float> _delay = new();
        private readonly int _delaySamples;
        public bool Failed { get; set; }
        public ToggleFailDenoiser(int delaySamples = FrameSize * 3) => _delaySamples = delaySamples;
        public bool Available => !Failed;
        public bool HasFailed => Failed;
        public bool SupportsNativeStrength => true;
        public int DelaySamples => _delaySamples;
        public void ProcessFrame(float[] input, float[] output) => TryProcessFrame(input, output);
        public bool TryProcessFrame(float[] input, float[] output)
        {
            if (Failed)
            {
                IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                return false;
            }
            for (int i = 0; i < FrameSize; i++)
            {
                _delay.Enqueue(input[i]);
                output[i] = _delay.Count > _delaySamples ? _delay.Dequeue() : 0f;
            }
            return true;
        }
        public void Reset() => _delay.Clear();
        public void Dispose() { }
    }

    private sealed class RawNanReference : IAecReferenceProvider
    {
        public int ChannelCount => 2;
        public int Generation => 1;
        public int MaxFramesPerRead => 32;
        public bool EmitNonFinite { get; set; } = true;
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (EmitNonFinite)
            {
                for (int i = 0; i < frameSize * 2; i++)
                {
                    interleaved[i] = (i % 4) switch
                    {
                        0 => float.NaN,
                        1 => float.PositiveInfinity,
                        2 => float.NegativeInfinity,
                        _ => 0.25f
                    };
                }
            }
            else
            {
                Array.Fill(interleaved, 0.05f, 0, frameSize * 2);
            }
            return true;
        }
    }

    private sealed class TimedQueueReference : IAecReferenceProvider
    {
        private readonly Queue<(float Tag, ulong Qpc)> _frames = new();
        private AudioPacketTiming _lastTiming;
        public int ChannelCount => 2;
        public int Generation => 1;
        public int MaxFramesPerRead => 32;
        public void Enqueue(float tag, ulong qpc) => _frames.Enqueue((tag, qpc));
        public bool TryGetLastPacketTiming(out AudioPacketTiming timing)
        {
            timing = _lastTiming;
            return timing.QpcPosition100Ns != 0;
        }
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (!_frames.TryDequeue(out var item)) return false;
            Array.Fill(interleaved, item.Tag, 0, frameSize * 2);
            _lastTiming = new AudioPacketTiming(0, item.Qpc, frameSize);
            return true;
        }
    }

    [Fact]
    public async Task MicDiscontinuity_WithBlockingAsyncRebuildDenoiser_NeverBlocksAudioThreadOrLeaksStaleAudio()
    {
        using var denoiser = new BlockingAsyncRebuildDenoiser(FrameSize * 3);
        var aec = new RecordingStreamingAec();
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(denoiser, aec)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.75f,
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var loud = Enumerable.Repeat(0.5f, FrameSize * 2).ToArray();
        var silence = new float[FrameSize * 2];

        for (int i = 0; i < 6; i++)
        {
            reference.Enqueue(0.2f);
            processor.ProcessPacket(loud, loud.Length);
        }

        // Trigger DataDiscontinuity while background rebuild gate is blocked: audio thread MUST NOT block!
        var sw = Stopwatch.StartNew();
        reference.Enqueue(0.2f);
        var firstPostGap = processor.ProcessPacket(silence, silence.Length, hasDiscontinuity: true);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 100, $"Discontinuity blocked audio thread for {sw.ElapsedMilliseconds} ms");
        Assert.Equal(1, Volatile.Read(ref denoiser.BeginAsyncResetCalls));
        Assert.Equal(0, Volatile.Read(ref denoiser.SyncResetCalls));
        Assert.True(processor.DenoiseInitializing);
        Assert.True(firstPostGap.Samples.Take(firstPostGap.Count).Max(s => Math.Abs(s)) < 0.001);

        // Continue processing silence while rebuild is blocked: zero stale pre-gap loud audio may leak.
        for (int i = 0; i < 5; i++)
        {
            reference.Enqueue(0.2f);
            var outPkt = processor.ProcessPacket(silence, silence.Length);
            Assert.True(outPkt.Samples.Take(outPkt.Count).Max(s => Math.Abs(s)) < 0.001);
        }

        // Complete background rebuild and verify post-rebuild wet frames emit zero stale audio too.
        denoiser.RebuildGate.Set();
        var waitSw = Stopwatch.StartNew();
        while (processor.DenoiseInitializing && waitSw.ElapsedMilliseconds < 5000)
            await Task.Delay(10);
        Assert.False(processor.DenoiseInitializing);

        for (int i = 0; i < 6; i++)
        {
            reference.Enqueue(0.2f);
            var outPkt = processor.ProcessPacket(silence, silence.Length);
            Assert.True(outPkt.Samples.Take(outPkt.Count).Max(s => Math.Abs(s)) < 0.001,
                $"Stale audio leaked after async rebuild completed on frame {i}");
        }

        // Verify fresh rebuilt session passes new post-gap audio cleanly after its 3-frame delay.
        var freshTone = Enumerable.Repeat(0.25f, FrameSize * 2).ToArray();
        (float[] Samples, int Count) latest = (Array.Empty<float>(), 0);
        for (int i = 0; i < 4; i++)
        {
            reference.Enqueue(0.2f);
            latest = processor.ProcessPacket(freshTone, freshTone.Length);
        }
        Assert.Equal(0.25f, latest.Samples[FrameSize], 4);
    }

    [Fact]
    public void AecReferenceAndOutput_NonFiniteSamples_NeverSilenceMicOrSpikeSpeex()
    {
        // 1) RenderReferenceChannel strips non-finite floats to 0 while keeping finite samples intact.
        var channel = new RenderReferenceChannel("nan-test", "nan-test", channelCount: 2);
        var badInterleaved = new float[FrameSize * 2];
        for (int i = 0; i < badInterleaved.Length; i += 4)
        {
            badInterleaved[i] = float.NaN;
            badInterleaved[i + 1] = float.PositiveInfinity;
            badInterleaved[i + 2] = float.NegativeInfinity;
            badInterleaved[i + 3] = 0.25f;
        }
        channel.WriteInterleaved(badInterleaved, badInterleaved.Length, 2);
        var readBack = new float[FrameSize * 2];
        Assert.True(channel.ReadInterleavedFrame(readBack, 0, FrameSize).IsReady);
        Assert.Equal(0f, readBack[0]);
        Assert.Equal(0f, readBack[1]);
        Assert.Equal(0f, readBack[2]);
        Assert.Equal(0.25f, readBack[3]);

        // 2) AecOutputTransition falls back to microphone whenever aecOutput contains NaN/Inf (even mid-fade or wet==0).
        var transition = new AecOutputTransition();
        var micMono = Enumerable.Repeat(0.3f, FrameSize).ToArray();
        var nanAec = Enumerable.Repeat(float.NaN, FrameSize).ToArray();
        var dst = new float[FrameSize];
        transition.Reset(startWet: true);
        transition.Process(micMono, nanAec, dst, useAec: true, healthyAecOutput: true);
        Assert.All(dst, s => Assert.Equal(0.3f, s, 5));
        for (int f = 0; f < 6; f++)
        {
            transition.Process(micMono, nanAec, dst, useAec: false, healthyAecOutput: true);
            Assert.All(dst, s => Assert.Equal(0.3f, s, 5));
        }

        // 3) Real WebRTC AEC3 fed NaN/Inf reference frames via MicrophoneFrameProcessor and directly stays healthy & audible.
        using var webrtc = new WebRtcAecProcessor();
        Assert.True(webrtc.Available);
        var rawNanRef = new RawNanReference { EmitNonFinite = true };
        using var processor = new MicrophoneFrameProcessor(new CountingDenoiser(0), webrtc)
        {
            EchoCancellationEnabled = true,
            DenoiseEnabled = false,
            ReferenceProvider = rawNanRef
        };

        var speechFrame = new float[FrameSize * 2];
        for (int i = 0; i < FrameSize; i++)
            speechFrame[i * 2] = speechFrame[i * 2 + 1] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);

        for (int f = 0; f < 10; f++)
        {
            var res = processor.ProcessPacket(speechFrame, speechFrame.Length);
            Assert.All(res.Samples.Take(res.Count), s => Assert.True(float.IsFinite(s)));
        }
        Assert.True(webrtc.Available);

        rawNanRef.EmitNonFinite = false;
        double speechSumSq = 0;
        int speechCount = 0;
        for (int f = 0; f < 10; f++)
        {
            var res = processor.ProcessPacket(speechFrame, speechFrame.Length);
            Assert.All(res.Samples.Take(res.Count), s => Assert.True(float.IsFinite(s)));
            for (int i = 0; i < res.Count; i++) speechSumSq += res.Samples[i] * res.Samples[i];
            speechCount += res.Count;
        }
        double rms = Math.Sqrt(speechSumSq / Math.Max(1, speechCount));
        Assert.True(rms > 0.05, $"WebRTC AEC3 mic output was silenced after NaN render frames: rms={rms:F5}");

        // Direct WebRtcAecProcessor non-finite render + capture sanitization check.
        webrtc.ProcessRenderFrame(badInterleaved, 2);
        var badMic = new float[FrameSize];
        badMic[0] = float.NaN;
        badMic[1] = float.PositiveInfinity;
        badMic[2] = float.NegativeInfinity;
        var directOut = new float[FrameSize];
        webrtc.ProcessCaptureFrame(badMic, directOut);
        Assert.True(webrtc.Available);
        Assert.All(directOut, s => Assert.True(float.IsFinite(s)));

        // 4) Real SpeexAecProcessor converts NaN/+Inf/-Inf to 0 instead of full-scale -32768 impulse spikes.
        using var speex = new SpeexAecProcessor();
        Assert.True(speex.Available);
        speex.Configure(2);
        var speexOut = new float[FrameSize];
        var speexRef = new float[FrameSize * 2];
        speexRef[0] = float.NaN;
        speexRef[1] = float.PositiveInfinity;
        speexRef[2] = float.NegativeInfinity;
        speex.ProcessFrame(badMic, speexRef, 2, speexOut);
        Assert.True(speex.Available);
        Assert.All(speexOut, s =>
        {
            Assert.True(float.IsFinite(s));
            Assert.True(MathF.Abs(s) < 0.05f, $"Speex emitted impulse spike on non-finite sample: {s}");
        });
    }

    [Fact]
    public void CoalescedMicDiscontinuityStorm_PreservesAecFifoCreditsAndSubFrameAccumulation()
    {
        var aec = new RecordingStreamingAec();
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(new CountingDenoiser(0), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var mic10ms = Enumerable.Repeat(0.2f, FrameSize * 2).ToArray();
        // Warm up 2 frames so AEC has active render history.
        for (int i = 0; i < 2; i++)
        {
            reference.Enqueue(0.1f);
            processor.ProcessPacket(mic10ms, mic10ms.Length);
        }

        int resetsBefore = aec.ResetCalls;
        int capturesBefore = aec.CaptureCalls;
        int rendersBefore = aec.RenderFirstSamples.Count;

        // 10 ms mic packets under continuous discontinuity flag storm, paired with 20 ms render bursts (2 frames every even packet).
        for (int i = 0; i < 10; i++)
        {
            if (i % 2 == 0)
            {
                reference.Enqueue(0.11f);
                reference.Enqueue(0.22f);
            }
            processor.ProcessPacket(mic10ms, mic10ms.Length, hasDiscontinuity: true);
        }

        Assert.Equal(resetsBefore + 1, aec.ResetCalls);
        Assert.Equal(capturesBefore + 10, aec.CaptureCalls);
        Assert.Equal(rendersBefore + 10, aec.RenderFirstSamples.Count);

        // Sub-10 ms chunks (240 stereo frames = 5 ms) during a coalesced storm must keep accumulating frames instead of dropping 100% of audio.
        var mic5ms = Enumerable.Repeat(0.3f, (FrameSize / 2) * 2).ToArray();
        int totalSamplesOut = 0;
        for (int i = 0; i < 10; i++)
        {
            if (i % 2 == 0) reference.Enqueue(0.15f);
            var pkt = processor.ProcessPacket(mic5ms, mic5ms.Length, hasDiscontinuity: true);
            totalSamplesOut += pkt.Count;
        }
        Assert.True(totalSamplesOut >= 4 * FrameSize * 2,
            $"Coalesced discontinuity storm dropped sub-frame audio accumulation: totalSamplesOut={totalSamplesOut}");
    }

    [Fact]
    public void RenderReferenceChannel_RecoversReliableReadTimingWithoutEmptyingQueue()
    {
        var channel = new RenderReferenceChannel("non-empty", "non-empty");
        var writeBuf = Enumerable.Repeat(0.1f, 488).ToArray();
        var readBuf = new float[480];
        ulong pos = 0;
        ulong qpc = 10_000_000UL;

        // Packet 0: healthy baseline (leaves 8 frames buffered).
        channel.Write(writeBuf, 488, pos, qpc, true);
        Assert.True(channel.ReadFrame(readBuf, 0, 480, 0, 1));
        Assert.Equal(8, channel.BufferedSamples);
        Assert.True(channel.TryGetLastReadFrameTiming(out _));

        // Packet 1: +20 ms QPC jitter anomaly invalidates read timing while queue remains non-empty.
        pos += 488;
        qpc = 10_121_667UL;
        channel.Write(writeBuf, 488, pos, qpc, true);
        Assert.True(channel.ReadFrame(readBuf, 0, 480, 0, 1));
        Assert.Equal(16, channel.BufferedSamples);
        Assert.False(channel.TryGetLastReadFrameTiming(out _));

        // 6 consecutive clean packets (488 written / 480 read -> queue NEVER empties to 0!).
        ulong anchorQpc = qpc;
        bool recovered = false;
        AudioPacketTiming lastRecovered = default;
        for (int k = 1; k <= 6; k++)
        {
            pos += 488;
            ulong nextQpc = anchorQpc + (ulong)((long)k * 488 * 10_000_000 / 48000);
            channel.Write(writeBuf, 488, pos, nextQpc, true);
            Assert.True(channel.ReadFrame(readBuf, 0, 480, 0, 1));
            Assert.True(channel.BufferedSamples > 0, "Queue unexpectedly emptied");
            if (channel.TryGetLastReadFrameTiming(out var timing))
            {
                recovered = true;
                lastRecovered = timing;
            }
        }

        Assert.True(recovered, "Read timing stayed permanently false while queue remained non-empty");
        Assert.Equal(7UL * 480UL, lastRecovered.DevicePosition);
    }

    [Fact]
    public void PermanentDenoiserFailure_ColdAndMidStream_RestoresStereoDryWithout30msLatency()
    {
        var asymmetricStereo = new float[FrameSize * 2];
        for (int i = 0; i < FrameSize; i++)
        {
            asymmetricStereo[i * 2] = 0.6f;
            asymmetricStereo[i * 2 + 1] = -0.2f;
        }

        // 1) Cold permanent failure: zero latency, pure stereo preserved immediately even with DenoiseEnabled=true.
        var coldFailed = new ToggleFailDenoiser(FrameSize * 3) { Failed = true };
        using var coldProc = new MicrophoneFrameProcessor(coldFailed)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.75f
        };
        var coldOut = coldProc.ProcessPacket(asymmetricStereo, asymmetricStereo.Length);
        Assert.Equal(FrameSize * 2, coldOut.Count);
        Assert.Equal(0.6f, coldOut.Samples[0], 5);
        Assert.Equal(-0.2f, coldOut.Samples[1], 5);

        // 2) Mid-stream permanent failure: stays continuous during speech, then reclaims 30 ms delay & restores stereo after 300 ms silence.
        var runtimeFail = new ToggleFailDenoiser(FrameSize * 3);
        using var proc = new MicrophoneFrameProcessor(runtimeFail)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.75f
        };
        for (int f = 0; f < 5; f++) proc.ProcessPacket(asymmetricStereo, asymmetricStereo.Length);
        runtimeFail.Failed = true;
        var midSpeech = proc.ProcessPacket(asymmetricStereo, asymmetricStereo.Length);
        Assert.Equal(0.2f, midSpeech.Samples[0], 4); // aligned mono dry during continuous speech (no 30 ms skip)

        var silence = new float[FrameSize * 2];
        for (int f = 0; f < 35; f++) proc.ProcessPacket(silence, silence.Length);

        var restoredStereo = proc.ProcessPacket(asymmetricStereo, asymmetricStereo.Length);
        Assert.Equal(0.6f, restoredStereo.Samples[0], 5);
        Assert.Equal(-0.2f, restoredStereo.Samples[1], 5);
    }

    [Fact]
    public void StaleDedupedRenderFrame_DoesNotGrantExtraGraceFrames()
    {
        var aec = new RecordingStreamingAec();
        var reference = new TimedQueueReference();
        using var processor = new MicrophoneFrameProcessor(new CountingDenoiser(0), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var mic = Enumerable.Repeat(0.1f, FrameSize * 2).ToArray();
        const ulong t0 = 10_000_000UL;
        const ulong frameHns = 100_000UL;

        reference.Enqueue(0.10f, t0);
        processor.ProcessPacket(mic, mic.Length, 0, t0, true);

        // 3 frames stall: 2 grace + 1 synthetic silent render frame injected at frame 3.
        for (int f = 1; f <= 3; f++)
            processor.ProcessPacket(mic, mic.Length, (ulong)(f * FrameSize), t0 + (ulong)f * frameHns, true);
        Assert.Equal(new[] { 0.10f, 0f }, aec.RenderFirstSamples);

        // Frame 4: ONLY 1 stale historical frame arrives (30 ms behind current mic -> deducted, no live frame).
        // Must NOT reset _captureFramesWithoutRender to 0 and skip synthetic silence!
        reference.Enqueue(0.20f, t0 + frameHns);
        processor.ProcessPacket(mic, mic.Length, 4 * FrameSize, t0 + 4 * frameHns, true);
        Assert.Equal(new[] { 0.10f, 0f, 0f }, aec.RenderFirstSamples);
    }

    [Fact]
    public void BriefRenderCallbackJitter_DoesNotInjectFakeSilenceIntoAec()
    {
        var aec = new RecordingStreamingAec();
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(new CountingDenoiser(), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var mic = Enumerable.Repeat(.1f, FrameSize * 2).ToArray();

        // Frame 1: render arrives normally.
        reference.Enqueue(0.11f);
        processor.ProcessPacket(mic, mic.Length);

        // Frame 2: render callback is 1 frame late (jitter). Must NOT inject fake 0.0f render frame!
        processor.ProcessPacket(mic, mic.Length);

        // Frame 3: late Frame 2 + current Frame 3 arrive together.
        reference.Enqueue(0.22f);
        reference.Enqueue(0.33f);
        processor.ProcessPacket(mic, mic.Length);

        Assert.Equal(new[] { 0.11f, 0.22f, 0.33f }, aec.RenderFirstSamples);
        Assert.Equal(3, aec.CaptureCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(480)]
    [InlineData(960)]
    public void DryWetMix_AlignsDrySignalToDenoiserAlgorithmicDelay(int delaySamples)
    {
        var denoiser = new CountingDenoiser(delaySamples);
        using var processor = new MicrophoneFrameProcessor(denoiser)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.5f
        };

        int delayFrames = delaySamples / FrameSize;
        for (int f = 0; f < delayFrames + 2; f++)
        {
            float value = (f + 1) * 0.1f;
            var frame = Enumerable.Repeat(value, FrameSize * 2).ToArray();
            var output = processor.ProcessPacket(frame, frame.Length);
            Assert.Equal(FrameSize * 2, output.Count);
            float expected = f >= delayFrames ? (f - delayFrames + 1) * 0.1f : 0f;
            Assert.Equal(expected, output.Samples[0], 5);
        }
    }

    [Fact]
    public void DeepFilterNet3_SanitizesNonFiniteInputSamples()
    {
        using var df3 = new DeepFilterNetFrameProcessor();
        Assert.True(df3.Available);
        var input = new float[FrameSize];
        var output = new float[FrameSize];
        input[0] = float.NaN;
        input[1] = float.PositiveInfinity;
        input[2] = float.NegativeInfinity;
        input[3] = 10f;
        df3.ProcessFrame(input, output);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void StandbyAggregateChannel_TrimsStaleBacklogBeforeOverflowAndOnSwitch()
    {
        using var manager = new SystemRenderReferenceManager(automaticCapture: false);
        var primary = new RenderReferenceChannel("primary", "Primary", channelCount: 2);
        var aggregate = new RenderReferenceChannel("aggregate", "Aggregate", channelCount: 2);
        manager.ReferenceDeviceId = "primary";
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        manager.SetEndpointChannelsForTest(new[] { primary });
        manager.SetAggregateChannelForTest(aggregate);

        var scratch = new float[FrameSize * 2];
        var readBuf = new float[FrameSize * 2];

        // Primary is active; aggregate receives 100 packets in standby while unread.
        for (int i = 0; i < 100; i++)
        {
            var pSamples = Enumerable.Repeat(0.1f, FrameSize * 2).ToArray();
            primary.WriteInterleaved(pSamples, pSamples.Length, 2);
            Assert.True(manager.TryReadFrame(readBuf, FrameSize));

            var aggSamples = Enumerable.Repeat((i + 1) * 0.001f, FrameSize * 2).ToArray();
            manager.WriteAggregatePacket(aggregate, scratch,
                new LoopbackCapturePacket(aggSamples, aggSamples.Length, (ulong)(i * FrameSize),
                    10_000_000UL + (ulong)i * 100_000UL, false, false, false));
        }

        // Aggregate must stay trimmed (<= 3 frames) with zero buffer overflows instead of 500 ms stale backlog.
        Assert.True(aggregate.BufferedSamples <= FrameSize * 3, $"Standby buffered {aggregate.BufferedSamples} samples");
        Assert.Equal(0, aggregate.OverrunSamples);
    }

    [Fact]
    public void RingBuffer_TrimToLatestKeepsNewestStereoAlignedSamples()
    {
        var rb = new RingBuffer(4096);
        var input = Enumerable.Range(0, 2000).Select(i => (float)i).ToArray();
        rb.Write(input, 0, input.Length);
        int dropped = rb.TrimToLatest(maxSamples: 1000, keepSamples: 500, frameAlignment: 2);
        Assert.Equal(1500, dropped);
        Assert.Equal(500, rb.Available);
        var read = new float[500];
        Assert.Equal(500, rb.Read(read, 0, 500));
        Assert.Equal(1500f, read[0]);
        Assert.Equal(1999f, read[^1]);
    }

    [Fact]
    public void AppSettings_MigratesLegacyDefaultStrengthBySourceVersionAndNormalizesBounds()
    {
        string legacy085File = System.IO.Path.GetTempFileName();
        string legacyCustom100File = System.IO.Path.GetTempFileName();
        string v1256FullFile = System.IO.Path.GetTempFileName();
        string v1256Custom085File = System.IO.Path.GetTempFileName();
        string modern100File = System.IO.Path.GetTempFileName();
        string outOfBoundsFile = System.IO.Path.GetTempFileName();
        string missingFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vp-missing-{Guid.NewGuid():N}.json");
        try
        {
            // v0 default (0.85) migrates to 0.75
            System.IO.File.WriteAllText(legacy085File, "{ \"DenoiseStrength\": 0.85 }");
            var migrated085 = VoicePipe.Core.AppSettings.Load(legacy085File);
            Assert.Equal(0.75f, migrated085.DenoiseStrength, 4);
            Assert.Equal(2, migrated085.DenoiseEngineVersion);

            // v0 explicit custom 1.0 must NOT be overwritten
            System.IO.File.WriteAllText(legacyCustom100File, "{ \"DenoiseStrength\": 1.0 }");
            var v0Custom = VoicePipe.Core.AppSettings.Load(legacyCustom100File);
            Assert.Equal(1.0f, v0Custom.DenoiseStrength, 4);
            Assert.Equal(2, v0Custom.DenoiseEngineVersion);

            // v1 default (1.0) migrates to 0.75
            System.IO.File.WriteAllText(v1256FullFile, "{ \"DenoiseStrength\": 1.0, \"DenoiseEngineVersion\": 1 }");
            var migrated100 = VoicePipe.Core.AppSettings.Load(v1256FullFile);
            Assert.Equal(0.75f, migrated100.DenoiseStrength, 4);
            Assert.Equal(2, migrated100.DenoiseEngineVersion);

            // v1 explicit custom 0.85 must NOT be overwritten
            System.IO.File.WriteAllText(v1256Custom085File, "{ \"DenoiseStrength\": 0.85, \"DenoiseEngineVersion\": 1 }");
            var v1Custom = VoicePipe.Core.AppSettings.Load(v1256Custom085File);
            Assert.Equal(0.85f, v1Custom.DenoiseStrength, 4);
            Assert.Equal(2, v1Custom.DenoiseEngineVersion);

            // v2 explicit 1.0 stays 1.0
            System.IO.File.WriteAllText(modern100File, "{ \"DenoiseStrength\": 1.0, \"DenoiseEngineVersion\": 2 }");
            var modern = VoicePipe.Core.AppSettings.Load(modern100File);
            Assert.Equal(1.0f, modern.DenoiseStrength, 4);
            Assert.Equal(2, modern.DenoiseEngineVersion);

            // Out-of-bounds manual edits are normalized on load
            System.IO.File.WriteAllText(outOfBoundsFile, "{ \"DenoiseStrength\": 5.5, \"DenoiseEngineVersion\": 2 }");
            var clamped = VoicePipe.Core.AppSettings.Load(outOfBoundsFile);
            Assert.Equal(1.0f, clamped.DenoiseStrength, 4);

            // Missing file returns current version 2 immediately
            var fresh = VoicePipe.Core.AppSettings.Load(missingFile);
            Assert.Equal(0.75f, fresh.DenoiseStrength, 4);
            Assert.Equal(2, fresh.DenoiseEngineVersion);
        }
        finally
        {
            foreach (var p in new[] { legacy085File, legacyCustom100File, v1256FullFile, v1256Custom085File, modern100File, outOfBoundsFile })
            {
                try { System.IO.File.Delete(p); } catch { }
            }
        }
    }
}
