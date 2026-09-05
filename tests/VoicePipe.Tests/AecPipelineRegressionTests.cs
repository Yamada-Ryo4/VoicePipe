using VoicePipe.Audio;
using Xunit;
using Xunit.Abstractions;

namespace VoicePipe.Tests;

public class AecPipelineRegressionTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private readonly ITestOutputHelper _log;
    public AecPipelineRegressionTests(ITestOutputHelper log) => _log = log;

    private sealed class IdentityDenoiser : IAudioFrameDenoiser
    {
        public bool Available => true;
        public void ProcessFrame(float[] input, float[] output) => Array.Copy(input, output, FrameSize);
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class QueueReference : IAecReferenceProvider
    {
        private readonly Queue<float[]> _frames = new();
        public int ChannelCount { get; init; } = 2;
        public int Generation { get; set; } = 1;
        public int MaxFramesPerRead => 32;
        public int Count => _frames.Count;
        public void Enqueue(float[] frame) => _frames.Enqueue((float[])frame.Clone());
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (!_frames.TryDequeue(out var frame))
            {
                Array.Clear(interleaved);
                return false;
            }
            Array.Copy(frame, interleaved, frame.Length);
            return true;
        }
    }

    private sealed class RecordingStreamingAec : IStreamingAudioEchoCanceller
    {
        public bool Available { get; set; } = true;
        public int ReferenceChannels { get; private set; }
        public List<string> Calls { get; } = new();
        public List<float[]> Captured { get; } = new();
        public int ResetCalls { get; private set; }
        public bool FailCapture { get; set; }
        public void Configure(int channels) => ReferenceChannels = channels;
        public void ProcessRenderFrame(float[] reference, int channels) => Calls.Add($"render:{reference[0]}");
        public void ProcessCaptureFrame(float[] microphone, float[] output)
        {
            Calls.Add("capture");
            Captured.Add((float[])microphone.Clone());
            Array.Copy(microphone, output, FrameSize);
            if (FailCapture) Available = false;
        }
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
        {
            ProcessRenderFrame(reference, channels);
            ProcessCaptureFrame(microphone, output);
        }
        public void Reset() => ResetCalls++;
        public void Dispose() { }
    }

    [Fact]
    public void RenderBacklogIsDrainedBeforeCaptureWithoutReplayingLastReference()
    {
        var reference = new QueueReference();
        reference.Enqueue(Enumerable.Repeat(.1f, FrameSize * 2).ToArray());
        reference.Enqueue(Enumerable.Repeat(.2f, FrameSize * 2).ToArray());
        var aec = new RecordingStreamingAec();
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), aec)
        { ReferenceProvider = reference, EchoCancellationEnabled = true };
        processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        Assert.Equal(0, reference.Count);
        Assert.Equal(4, aec.Calls.Count);
        Assert.StartsWith("render:", aec.Calls[0]);
        Assert.StartsWith("render:", aec.Calls[1]);
        Assert.Equal("capture", aec.Calls[2]);
        Assert.Equal("capture", aec.Calls[3]);
        Assert.True(processor.RefSumSq > 0);
    }

    [Fact]
    public void SilentReferencePreservesAdaptationButLongUnknownGapReprimesOnce()
    {
        var reference = new QueueReference();
        var aec = new RecordingStreamingAec();
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), aec)
        { ReferenceProvider = reference, EchoCancellationEnabled = true };
        for (int frame = 0; frame < 60; frame++)
        {
            reference.Enqueue(new float[FrameSize * 2]);
            processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        }
        Assert.Equal(0, aec.ResetCalls);
        for (int frame = 0; frame < 60; frame++)
            processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        Assert.Equal(0, aec.ResetCalls);
        reference.Enqueue(new float[FrameSize * 2]);
        processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        Assert.Equal(1, aec.ResetCalls);
        reference.Enqueue(new float[FrameSize * 2]);
        processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        Assert.Equal(1, aec.ResetCalls);
    }

    [Fact]
    public void ProductionPacketFramingIsIndependentOfPacketPartition()
    {
        float[] input = Enumerable.Range(0, FrameSize * 7).Select(i => (float)Math.Sin(i * .037)).ToArray();
        var whole = RunPartition(input, new[] { FrameSize });
        var chunks = RunPartition(input, new[] { 1, 37, 221, 442, 17, 963 });
        Assert.Equal(input.Length * 2, whole.Count);
        Assert.Equal(whole, chunks);
    }

    private static List<float> RunPartition(float[] input, int[] sizes)
    {
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), new RecordingStreamingAec())
        { DenoiseEnabled = true, DenoiseWetMix = 1 };
        var result = new List<float>();
        for (int offset = 0, chunk = 0; offset < input.Length; chunk++)
        {
            int frames = Math.Min(sizes[chunk % sizes.Length], input.Length - offset);
            var stereo = new float[frames * 2];
            for (int i = 0; i < frames; i++) stereo[i * 2] = stereo[i * 2 + 1] = input[offset + i];
            var output = processor.ProcessPacket(stereo, stereo.Length);
            result.AddRange(output.Samples.Take(output.Count));
            offset += frames;
        }
        return result;
    }

    [Fact]
    public void MicDiscontinuityDiscardsPreGapPartialFrame()
    {
        var reference = new QueueReference();
        var aec = new RecordingStreamingAec();
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), aec)
        { ReferenceProvider = reference, EchoCancellationEnabled = true };
        reference.Enqueue(new float[FrameSize * 2]);
        var first = processor.ProcessPacket(Enumerable.Repeat(.1f, 200 * 2).ToArray(), 400);
        Assert.Equal(0, first.Count);
        reference.Generation++;
        reference.Enqueue(new float[FrameSize * 2]);
        var next = processor.ProcessPacket(Enumerable.Repeat(.9f, FrameSize * 2).ToArray(), FrameSize * 2, hasDiscontinuity: true);
        Assert.Equal(FrameSize * 2, next.Count);
        Assert.All(aec.Captured.Single(), sample => Assert.Equal(.9f, sample));
        Assert.True(aec.ResetCalls > 0);
    }

    [Fact]
    public void InactiveTransitionDiscardsPartialProcessingState()
    {
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), new RecordingStreamingAec())
        { DenoiseEnabled = true, DenoiseWetMix = 1 };
        processor.ProcessPacket(Enumerable.Repeat(.1f, 200).ToArray(), 200);
        processor.DenoiseEnabled = false;
        var dry = Enumerable.Repeat(.5f, 200).ToArray();
        Assert.Equal(200, processor.ProcessPacket(dry, dry.Length).Count);
        processor.DenoiseEnabled = true;
        var output = processor.ProcessPacket(Enumerable.Repeat(.9f, FrameSize * 2).ToArray(), FrameSize * 2);
        Assert.All(output.Samples.Take(output.Count), sample => Assert.Equal(.9f, sample));
    }

    [Fact]
    public async Task RuntimeAecFailureRecoversOffCallbackAndBecomesVisible()
    {
        var reference = new QueueReference();
        var failing = new RecordingStreamingAec { FailCapture = true };
        var replacement = new RecordingStreamingAec();
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), failing,
            recoveryFactory: () => replacement)
        { EchoCancellationEnabled = true, ReferenceProvider = reference };
        reference.Enqueue(new float[FrameSize * 2]);
        processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        Assert.Equal("Recovering", processor.EchoCancellationStatus);
        for (int i = 0; i < 100 && replacement.Captured.Count == 0; i++)
        {
            await Task.Delay(5);
            reference.Enqueue(new float[FrameSize * 2]);
            processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        }
        Assert.NotEmpty(replacement.Captured);
        Assert.Equal("WarmingUp", processor.EchoCancellationStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeShortDelayPipelineSuppressesEchoIncludingAntiphaseStereo(bool antiphase)
    {
        using var aec = new WebRtcAecProcessor();
        Assert.True(aec.Available);
        var reference = new QueueReference();
        using var processor = new MicrophoneFrameProcessor(new IdentityDenoiser(), aec)
        { ReferenceProvider = reference, EchoCancellationEnabled = true };
        var random = new Random(311);
        var history = new float[960];
        var render = new float[FrameSize * 2];
        var mic = new float[FrameSize * 2];
        int position = 0;
        float filtered = 0;
        double inputEnergy = 0, outputEnergy = 0;
        for (int frame = 0; frame < 800; frame++)
        {
            for (int i = 0; i < FrameSize; i++)
            {
                filtered = .72f * filtered + .28f * ((float)random.NextDouble() * 2 - 1) * .65f;
                render[i * 2] = filtered;
                render[i * 2 + 1] = antiphase ? -filtered : filtered;
                float echo = history[position] * (antiphase ? .4f : .5f);
                history[position] = filtered;
                position = (position + 1) % history.Length;
                mic[i * 2] = mic[i * 2 + 1] = echo;
                if (frame >= 400) inputEnergy += echo * echo;
            }
            reference.Enqueue(render);
            var output = processor.ProcessPacket(mic, mic.Length);
            Assert.Equal(FrameSize * 2, output.Count);
            if (frame >= 400)
                for (int i = 0; i < FrameSize; i++) outputEnergy += output.Samples[i * 2] * output.Samples[i * 2];
        }
        double attenuation = 10 * Math.Log10(inputEnergy / outputEnergy);
        _log.WriteLine($"Short 20 ms path, antiphase={antiphase}: {attenuation:F2} dB echo attenuation");
        Assert.True(aec.Available);
        Assert.True(attenuation > 18, $"Echo attenuation was {attenuation:F2} dB");
    }

    [Fact]
    public void NativeHighPassBehaviorMatchesExplicitProfile()
    {
        double low = MeasureTone(40), speechBand = MeasureTone(1000);
        _log.WriteLine($"40Hz={low:F2}dB, 1kHz={speechBand:F2}dB");
        Assert.True(WebRtcAecProcessor.DefaultProfile.HighPassFilterEnabled);
        Assert.True(low < -10);
        Assert.InRange(speechBand, -2, 2);
    }

    private static double MeasureTone(double hz)
    {
        using var aec = new WebRtcAecProcessor();
        aec.Configure(1);
        var mic = new float[FrameSize];
        var reference = new float[FrameSize];
        var output = new float[FrameSize];
        double inputEnergy = 0, outputEnergy = 0;
        for (int frame = 0; frame < 200; frame++)
        {
            for (int i = 0; i < FrameSize; i++) mic[i] = .05f * (float)Math.Sin(2 * Math.PI * hz * (frame * FrameSize + i) / 48000);
            aec.ProcessFrame(mic, reference, 1, output);
            if (frame < 100) continue;
            for (int i = 0; i < FrameSize; i++) { inputEnergy += mic[i] * mic[i]; outputEnergy += output[i] * output[i]; }
        }
        return 10 * Math.Log10(outputEnergy / inputEnergy);
    }
}
