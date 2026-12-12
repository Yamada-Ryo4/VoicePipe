using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public sealed class AecReferenceRecoveryTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ContinuousFlagsKeepMicFlowingAndBoundNativeResets(bool native, bool enabled)
    {
        using var h = new Harness(native, enabled);
        h.Warm();
        int resets = h.Aec.Resets, captures = h.Aec.Captures;
        int denoiserResets = h.Denoiser.Resets;
        for (int i = 0; i < 1000; i++)
        {
            var output = h.Step(flag: true);
            Assert.Equal(960, output.Count);
            Assert.All(output.Samples.Take(output.Count), x => Assert.True(float.IsFinite(x)));
            if (!native) Assert.All(output.Samples.Take(output.Count), x => Assert.Equal(.03f, x, 6));
        }
        Assert.Equal(1, h.Aec.Resets - resets);
        Assert.Equal(1, h.Aec.Captures - captures);
        Assert.Equal(denoiserResets, h.Denoiser.Resets);
        Assert.Equal(enabled ? "Recovering" : "Disabled", h.Processor.EchoCancellationStatus);
        var snapshot = h.Diagnostics.TakePipelineSnapshot();
        Assert.Equal(1000, snapshot.Frames);
        Assert.Equal(999, snapshot.RecoveringFrames);
        Assert.Equal(1000, snapshot.Events.NativeDiscontinuities);
        Assert.Equal(1, snapshot.AecResets);
        Assert.Equal(enabled ? 999 : 1000, snapshot.BypassFrames);
        Assert.Equal("offline", snapshot.SourceId);

        for (int i = 0; i < AecReferenceRecoveryGate.StableReferenceFrames - 1; i++) h.Step();
        Assert.Equal(resets + 1, h.Aec.Resets);
        h.Step();
        Assert.Equal(resets + 2, h.Aec.Resets);
        Assert.Equal(captures + 2, h.Aec.Captures);
        Assert.Equal(enabled ? "WarmingUp" : "Disabled", h.Processor.EchoCancellationStatus);
        Assert.True(h.Aec.Available);
        for (int i = 0; i < 100; i++) h.Step();
        Assert.Equal(resets + 2, h.Aec.Resets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContiguousAudioWithQpcJitterNeverResetsOrLosesReference(bool native)
    {
        using var h = new Harness(native);
        h.Warm();
        int resets = h.Aec.Resets, captures = h.Aec.Captures, generation = h.Manager.Generation;
        for (int i = 0; i < 1000; i++) h.Step(qpcOffset: i % 2 == 0 ? 20_000 : 0);
        Assert.Equal(resets, h.Aec.Resets);
        Assert.Equal(captures + 1000, h.Aec.Captures);
        Assert.Equal(generation, h.Manager.Generation);
        var snapshot = h.Diagnostics.TakePipelineSnapshot();
        Assert.Equal(1000, snapshot.Frames);
        Assert.Equal(0, snapshot.BypassFrames);
        Assert.Equal(1000, snapshot.Events.TimestampAnomalies);
        Assert.Equal(0, snapshot.Events.DroppedFrames);
        Assert.Equal(0, snapshot.AecResets);
    }

    [Fact]
    public void SingleGapResetsAndProcessesPostGapAudioInSameCall()
    {
        using var h = new Harness();
        h.Warm();
        int resets = h.Aec.Resets, captures = h.Aec.Captures;
        h.Step(flag: true);
        Assert.Equal(resets + 1, h.Aec.Resets);
        Assert.Equal(captures + 1, h.Aec.Captures);
        var s = h.Diagnostics.TakePipelineSnapshot();
        Assert.Equal(1, s.Frames);
        Assert.Equal(0, s.BypassFrames);
        Assert.Equal(0, s.MissingFrames);
        Assert.Equal("Active", s.ReferenceState);
    }

    [Fact]
    public void SingleMinorBoundedPositionGapPreservesAecWhileRepeatedOrLargeGapsEscalate()
    {
        // Overflow boundary check: long.MinValue must never throw and must not be treated as minor.
        Assert.False(SystemRenderReferenceManager.IsMinorBoundedPositionGap(new RenderReferenceEvents(
            PositionGaps: 1, DevicePositionDelta: long.MinValue, QpcDelta100Ns: 0)));
        Assert.False(SystemRenderReferenceManager.IsMinorBoundedPositionGap(new RenderReferenceEvents(
            PositionGaps: 1, DevicePositionDelta: 384, QpcDelta100Ns: long.MinValue)));

        using var h = new Harness();
        h.Warm();
        int resets = h.Aec.Resets, generation = h.Manager.Generation, captures = h.Aec.Captures;

        // 1st minor 8 ms gap (exact match to real-world WASAPI loopback glitch: delta=384, qpc=80ms/10 = 80_000, flag=true)
        h.StepWithPositionJump(jumpFrames: 384, flag: true);
        Assert.Equal(resets, h.Aec.Resets);
        Assert.Equal(generation, h.Manager.Generation);
        Assert.Equal(captures + 1, h.Aec.Captures);

        // 2nd minor 8 ms gap within burst window still preserves live AEC3
        h.StepWithPositionJump(jumpFrames: 384, flag: true);
        Assert.Equal(resets, h.Aec.Resets);
        Assert.Equal(generation, h.Manager.Generation);
        Assert.Equal(captures + 2, h.Aec.Captures);

        // 3rd minor gap inside 2 s burst window escalates to normal generation bump + AEC reset
        h.StepWithPositionJump(jumpFrames: 384, flag: true);
        Assert.Equal(resets + 1, h.Aec.Resets);
        Assert.NotEqual(generation, h.Manager.Generation);

        // Large 100 ms position gap (4800 frames > 40 ms cap) ALWAYS escalates immediately
        for (int i = 0; i < 60; i++) h.Step();
        int resetsBeforeLarge = h.Aec.Resets, genBeforeLarge = h.Manager.Generation;
        h.StepWithPositionJump(jumpFrames: 4800, flag: false);
        Assert.Equal(resetsBeforeLarge + 1, h.Aec.Resets);
        Assert.NotEqual(genBeforeLarge, h.Manager.Generation);
    }

    [Fact]
    public void StableRecoveryCannotBeSatisfiedByBacklogOrSeparatedGoodPackets()
    {
        using var h = new Harness();
        h.Warm();
        h.Step(flag: true);
        h.Step(flag: true);
        int resets = h.Aec.Resets;
        h.Step(referenceFrames: 480 * 32);
        Assert.Equal("Recovering", h.Processor.EchoCancellationStatus);
        for (int i = 0; i < 100; i++) h.Step(writeReference: false);
        Assert.Equal(resets, h.Aec.Resets);
        for (int i = 0; i < 19; i++) h.Step();
        Assert.Equal(resets, h.Aec.Resets);
        h.Step(writeReference: false);
        for (int i = 0; i < 19; i++) h.Step();
        Assert.Equal(resets, h.Aec.Resets);
        h.Step();
        Assert.Equal(resets + 1, h.Aec.Resets);
    }

    [Theory]
    [InlineData(240, 480)]
    [InlineData(960, 960)]
    [InlineData(240, 960)]
    public void RecoveryWorksWithSplitAndBatchedMicrophonePackets(int chunkFrames, int packetFrames)
    {
        using var h = new Harness();
        h.Warm();
        h.Step(flag: true);
        h.Step(flag: true);
        int resets = h.Aec.Resets;
        for (int i = 0; i < 30; i++)
        {
            var output = h.Step(referenceFrames: packetFrames, microphoneFrames: packetFrames, chunkFrames: chunkFrames);
            Assert.Equal(packetFrames * 2, output.Count);
        }
        Assert.Equal(resets + 1, h.Aec.Resets);
        Assert.NotEqual("Recovering", h.Processor.EchoCancellationStatus);
    }

    [Fact]
    public void MissingProviderBreaksRecoveryStabilityRun()
    {
        using var h = new Harness();
        h.Warm();
        h.Step(flag: true);
        h.Step(flag: true);
        for (int i = 0; i < 19; i++) h.Step();
        int resets = h.Aec.Resets;
        h.Processor.ReferenceProvider = null;
        h.Step(writeReference: false);
        h.Processor.ReferenceProvider = h.Manager;
        h.Step();
        Assert.Equal(resets, h.Aec.Resets);
        Assert.Equal("Recovering", h.Processor.EchoCancellationStatus);
        for (int i = 0; i < 19; i++) h.Step();
        Assert.Equal(resets + 1, h.Aec.Resets);
    }

    [Fact]
    public void SilentReferenceRemainsValidAndMissingReferenceDoesNotChangeGeneration()
    {
        using var h = new Harness();
        h.Warm();
        int generation = h.Manager.Generation, resets = h.Aec.Resets;
        for (int i = 0; i < 1000; i++) h.Step(silent: true);
        var silent = h.Diagnostics.TakePipelineSnapshot();
        Assert.Equal(1000, silent.SilentFrames);
        Assert.Equal(0, silent.BypassFrames);
        for (int i = 0; i < 1000; i++) h.Step(writeReference: false);
        var missing = h.Diagnostics.TakePipelineSnapshot();
        Assert.Equal("MissingBypass", missing.ReferenceState);
        Assert.Equal(1000, missing.Frames);
        Assert.Equal(1000, missing.MissingRunFrames);
        Assert.Equal(970, missing.BypassFrames);
        Assert.Equal(generation, h.Manager.Generation);
        Assert.Equal(resets, h.Aec.Resets);
    }

    [Fact]
    public void LegacyFallbackAlsoBoundsReferenceResetStormAndRecovers()
    {
        using var manager = new SystemRenderReferenceManager(automaticCapture: false);
        var channel = new RenderReferenceChannel("legacy", "Legacy reference", channelCount: 2);
        manager.ReferenceDeviceId = "legacy";
        manager.SetEnabled(true);
        manager.SetEndpointChannelsForTest(new[] { channel });
        var counted = new CountAec(false);
        using var processor = new MicrophoneFrameProcessor(new CountDenoiser(false), new LegacyAec(counted))
        { ReferenceProvider = manager, EchoCancellationEnabled = true };
        var frame = Enumerable.Repeat(.1f, 960).ToArray();
        void Step(bool discontinuity)
        {
            channel.WriteInterleaved(frame, frame.Length, 2, hasDiscontinuity: discontinuity);
            Assert.Equal(960, processor.ProcessPacket(frame, frame.Length).Count);
        }
        for (int i = 0; i < 100; i++) Step(false);
        int resets = counted.Resets, captures = counted.Captures;
        for (int i = 0; i < 1000; i++) Step(true);
        Assert.Equal(resets + 1, counted.Resets);
        Assert.Equal(captures + 1, counted.Captures);
        Assert.Equal("Recovering", processor.EchoCancellationStatus);
        for (int i = 0; i < 20; i++) Step(false);
        Assert.Equal(resets + 2, counted.Resets);
        Assert.Equal(captures + 2, counted.Captures);
    }

    private sealed class LegacyAec(CountAec inner) : IAudioFrameEchoCanceller
    {
        public bool Available => inner.Available;
        public int ReferenceChannels => inner.ReferenceChannels;
        public void Configure(int channels) => inner.Configure(channels);
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
            => inner.ProcessFrame(microphone, reference, channels, output);
        public void Reset() => inner.Reset();
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void GateCountsDistinctObservationsAndRestartsOnMissingOrAnotherDiscontinuity()
    {
        var gate = new AecReferenceRecoveryGate();
        Assert.True(gate.OnDiscontinuity(0));
        Assert.False(gate.OnDiscontinuity(1));
        for (int i = 0; i < 100; i++) Assert.False(gate.OnReferenceFrame(2));
        for (int i = 3; i < 10; i++) Assert.False(gate.OnReferenceFrame(i));
        gate.OnMissingReference();
        for (int i = 10; i < 29; i++) Assert.False(gate.OnReferenceFrame(i));
        Assert.False(gate.OnDiscontinuity(29));
        for (int i = 30; i < 49; i++) Assert.False(gate.OnReferenceFrame(i));
        Assert.True(gate.OnReferenceFrame(49));
        Assert.False(gate.IsRecovering);
        Assert.False(gate.OnDiscontinuity(50));
        gate.Reset();
        Assert.True(gate.OnDiscontinuity(51));
    }

    private sealed class Harness : IDisposable
    {
        public RenderReferenceChannel Channel { get; } = new("offline", "Offline reference", channelCount: 2);
        public SystemRenderReferenceManager Manager { get; } = new(automaticCapture: false);
        public AecDiagnostics Diagnostics { get; } = new(automaticReporting: false);
        public CountAec Aec { get; }
        public CountDenoiser Denoiser { get; }
        public MicrophoneFrameProcessor Processor { get; }
        private ulong _position;
        private readonly float[] _mic = Enumerable.Repeat(.03f, 960).ToArray();
        public Harness(bool native = false, bool enabled = true)
        {
            Aec = new CountAec(native);
            Denoiser = new CountDenoiser(native);
            Assert.True(Aec.Available);
            Assert.True(Denoiser.Available);
            Manager.ReferenceDeviceId = "offline";
            Manager.SetEnabled(true);
            Manager.SetEndpointChannelsForTest(new[] { Channel });
            Processor = new MicrophoneFrameProcessor(Denoiser, Aec, diagnostics: Diagnostics)
            { ReferenceProvider = Manager, EchoCancellationEnabled = enabled, DenoiseEnabled = true, DenoiseWetMix = 1 };
        }
        public void Warm()
        {
            for (int i = 0; i < 100; i++) Step();
            Diagnostics.TakePipelineSnapshot();
        }
        public (float[] Samples, int Count) Step(bool flag = false, long qpcOffset = 0, bool writeReference = true, int referenceFrames = 480, bool silent = false, int microphoneFrames = 480, int chunkFrames = 480)
        {
            if (writeReference)
            {
                var reference = Enumerable.Repeat(silent ? 0 : .1f, referenceFrames * 2).ToArray();
                ulong qpc = (ulong)((long)(10_000_000 + _position * 10_000_000 / 48000) + qpcOffset);
                Channel.WriteInterleaved(reference, reference.Length, 2, _position, qpc, true, flag);
                _position += (ulong)referenceFrames;
            }
            if (microphoneFrames == 480 && chunkFrames == 480) return Processor.ProcessPacket(_mic, _mic.Length);
            var combined = new List<float>();
            for (int offset = 0; offset < microphoneFrames; offset += chunkFrames)
            {
                var chunk = Enumerable.Repeat(.03f, Math.Min(chunkFrames, microphoneFrames - offset) * 2).ToArray();
                var output = Processor.ProcessPacket(chunk, chunk.Length);
                combined.AddRange(output.Samples.Take(output.Count));
            }
            return (combined.ToArray(), combined.Count);
        }
        public (float[] Samples, int Count) StepWithPositionJump(ulong jumpFrames, bool flag = false)
        {
            _position += jumpFrames;
            return Step(flag: flag);
        }
        public void Dispose() { Processor.Dispose(); Manager.Dispose(); }
    }

    private sealed class CountAec(bool native) : IStreamingAudioEchoCanceller
    {
        private readonly WebRtcAecProcessor? _native = native ? new() : null;
        private int _channels;
        public bool Available => _native?.Available ?? true;
        public int ReferenceChannels => _native?.ReferenceChannels ?? _channels;
        public int Resets { get; private set; }
        public int Captures { get; private set; }
        public void Configure(int channels) { _channels = channels; _native?.Configure(channels); }
        public void Reset() { Resets++; _native?.Reset(); }
        public void ProcessRenderFrame(float[] reference, int channels) => _native?.ProcessRenderFrame(reference, channels);
        public void ProcessCaptureFrame(float[] microphone, float[] output)
        {
            Captures++;
            if (_native != null) _native.ProcessCaptureFrame(microphone, output);
            else Array.Copy(microphone, output, 480);
        }
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
        { ProcessRenderFrame(reference, channels); ProcessCaptureFrame(microphone, output); }
        public void Dispose() => _native?.Dispose();
    }

    private sealed class CountDenoiser(bool native) : IAudioFrameDenoiser
    {
        private readonly DeepFilterNetFrameProcessor? _native = native ? new() : null;
        public int Resets { get; private set; }
        public bool Available => _native?.Available ?? true;
        public int DelaySamples => _native?.DelaySamples ?? MicrophoneFrameProcessor.FrameSize;
        public void ProcessFrame(float[] input, float[] output)
        {
            if (_native != null) _native.ProcessFrame(input, output);
            else Array.Copy(input, output, 480);
        }
        public void Reset() { Resets++; _native?.Reset(); }
        public void Dispose() => _native?.Dispose();
    }
}
