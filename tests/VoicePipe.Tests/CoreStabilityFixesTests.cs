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
    public void MicDiscontinuity_DoesNotResetDenoiserRepeatedly()
    {
        var denoiser = new CountingDenoiser();
        var aec = new RecordingStreamingAec();
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(denoiser, aec)
        {
            DenoiseEnabled = true,
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var mic = Enumerable.Repeat(.1f, FrameSize * 2).ToArray();
        reference.Enqueue(.2f);
        processor.ProcessPacket(mic, mic.Length);
        int resetsAfterWarmup = denoiser.ResetCalls;
        Assert.Equal(1, resetsAfterWarmup);

        // A mic WASAPI DataDiscontinuity must preserve denoiser GRU state (0 extra resets),
        // rather than destroying/recreating RNNoise 3x synchronously on the audio thread.
        reference.Enqueue(.2f);
        processor.ProcessPacket(mic, mic.Length, hasDiscontinuity: true);
        Assert.Equal(resetsAfterWarmup, denoiser.ResetCalls);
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
    public void AppSettings_MigratesLegacy085DefaultOnceWhilePreservingCustomStrength()
    {
        string legacyDefaultFile = System.IO.Path.GetTempFileName();
        string legacyCustomFile = System.IO.Path.GetTempFileName();
        string modern085File = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(legacyDefaultFile, "{ \"DenoiseStrength\": 0.85 }");
            var migrated = VoicePipe.Core.AppSettings.Load(legacyDefaultFile);
            Assert.Equal(1.0f, migrated.DenoiseStrength, 4);
            Assert.Equal(1, migrated.DenoiseEngineVersion);

            System.IO.File.WriteAllText(legacyCustomFile, "{ \"DenoiseStrength\": 0.50 }");
            var custom = VoicePipe.Core.AppSettings.Load(legacyCustomFile);
            Assert.Equal(0.50f, custom.DenoiseStrength, 4);
            Assert.Equal(1, custom.DenoiseEngineVersion);

            System.IO.File.WriteAllText(modern085File, "{ \"DenoiseStrength\": 0.85, \"DenoiseEngineVersion\": 1 }");
            var modern = VoicePipe.Core.AppSettings.Load(modern085File);
            Assert.Equal(0.85f, modern.DenoiseStrength, 4);
            Assert.Equal(1, modern.DenoiseEngineVersion);
        }
        finally
        {
            try { System.IO.File.Delete(legacyDefaultFile); } catch { }
            try { System.IO.File.Delete(legacyCustomFile); } catch { }
            try { System.IO.File.Delete(modern085File); } catch { }
        }
    }
}
