using VoicePipe.Audio;
using Xunit;
using Xunit.Abstractions;

namespace VoicePipe.Tests;

public class AecPauseTransitionTests
{
    private const int FrameSize = 480;
    private readonly ITestOutputHelper _output;
    public AecPauseTransitionTests(ITestOutputHelper output) => _output = output;

    private sealed class PauseReference : IAecReferenceProvider
    {
        public int ChannelCount => 2;
        public float[]? Frame { get; set; }
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (Frame == null) return false;
            Array.Copy(Frame, interleaved, Frame.Length);
            Frame = null;
            return true;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PauseAndResume_OfflineTransitionMeasurement(bool sendSilentPackets, bool denoise)
    {
        using var aec = new WebRtcAecProcessor();
        using var processor = new MicrophoneFrameProcessor(new DeepFilterNetFrameProcessor(), aec)
        { DenoiseEnabled = denoise, EchoCancellationEnabled = true };
        var provider = new PauseReference();
        processor.ReferenceProvider = provider;
        var random = new Random(47361);
        var echo = new float[4800];
        int echoIndex = 0;
        float colored = 0;
        var reference = new float[FrameSize * 2];
        var mic = new float[FrameSize * 2];
        var inputEnergy = new double[12];
        var outputEnergy = new double[12];
        for (int frame = 0; frame < 1200; frame++)
        {
            bool playing = frame < 500 || frame >= 1000;
            for (int i = 0; i < FrameSize; i++)
            {
                float render = playing ? ((float)random.NextDouble() * 2 - 1) * .2f : 0;
                reference[i * 2] = reference[i * 2 + 1] = render;
                float residual = echo[echoIndex] * .5f;
                echo[echoIndex] = render;
                echoIndex = (echoIndex + 1) % echo.Length;
                colored = .99f * colored + .01f * ((float)random.NextDouble() * 2 - 1);
                float nearNoise = colored * .015f + ((float)random.NextDouble() * 2 - 1) * .0003f;
                float sample = residual + nearNoise;
                mic[i * 2] = mic[i * 2 + 1] = sample;
                inputEnergy[frame / 100] += sample * sample;
            }
            provider.Frame = playing || sendSilentPackets ? reference : null;
            var output = processor.ProcessPacket(mic, mic.Length);
            Assert.Equal(mic.Length, output.Count);
            for (int i = 0; i < FrameSize; i++)
            {
                float sample = output.Samples[i * 2];
                Assert.True(float.IsFinite(sample));
                outputEnergy[frame / 100] += sample * sample;
            }
        }
        for (int second = 0; second < inputEnergy.Length; second++)
            _output.WriteLine($"zeroPackets={sendSilentPackets} rnnoise={denoise} second={second}: mic={Db(inputEnergy[second]):F2}dBFS out={Db(outputEnergy[second]):F2}dBFS");
        Assert.True(aec.Available);
        Assert.True(Db(outputEnergy[5]) < (denoise ? -60 : -45),
            $"Post-pause tail leaked: {Db(outputEnergy[5]):F2} dBFS");
        Assert.True(Db(outputEnergy[10]) < (denoise ? -60 : -45),
            $"Resume leaked: {Db(outputEnergy[10]):F2} dBFS");
        Assert.True(Db(outputEnergy[6]) <= Db(inputEnergy[6]) + .5,
            "Settled pause must not amplify the microphone noise floor.");
    }

    [Fact]
    public void MissingReferenceAfterPause_DoesNotMuteNewNearEndSpeech()
    {
        using var aec = new WebRtcAecProcessor();
        using var processor = new MicrophoneFrameProcessor(new DeepFilterNetFrameProcessor(), aec)
        { EchoCancellationEnabled = true };
        var provider = new PauseReference();
        processor.ReferenceProvider = provider;
        var reference = Enumerable.Repeat(.05f, FrameSize * 2).ToArray();
        for (int frame = 0; frame < 60; frame++)
        {
            provider.Frame = frame < 10 ? reference : null;
            processor.ProcessPacket(new float[FrameSize * 2], FrameSize * 2);
        }
        const int speechFrames = 30;
        var truth = new float[speechFrames * FrameSize];
        var captured = new float[truth.Length];
        for (int frame = 0; frame < speechFrames; frame++)
        {
            var mic = new float[FrameSize * 2];
            for (int i = 0; i < FrameSize; i++)
            {
                int n = frame * FrameSize + i;
                truth[n] = .1f * (float)Math.Sin(2 * Math.PI * 700 * n / 48000);
                mic[i * 2] = mic[i * 2 + 1] = truth[n];
            }
            var output = processor.ProcessPacket(mic, mic.Length);
            for (int i = 0; i < FrameSize; i++) captured[frame * FrameSize + i] = output.Samples[i * 2];
        }
        double inputEnergy = truth.Skip(960).Sum(x => (double)x * x);
        double outputEnergy = captured.Skip(960).Sum(x => (double)x * x);
        Assert.InRange(10 * Math.Log10(outputEnergy / inputEnergy), -2, 2);
        Assert.True(captured.Take(960).Any(x => Math.Abs(x) > .01f),
            "Near-end onset must survive the matched native latency; it must not be gated away.");
    }

    private static double Db(double energy) => 10 * Math.Log10(Math.Max(energy / 48000, 1e-30));
}
