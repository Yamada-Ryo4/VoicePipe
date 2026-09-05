using System.IO;
using NAudio.Wave;
using VoicePipe.Audio;
using Xunit;
using Xunit.Abstractions;

namespace VoicePipe.Tests;

public class AecSpeechDoubleTalkTests
{
    private readonly ITestOutputHelper _output;
    public AecSpeechDoubleTalkTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(.35f)]
    [InlineData(.7f)]
    public void ContinuousRemoteSpeechAndNearSpeech_PreserveNearEndCorrelation(float nearGain)
    {
        float[] far = ReadSpeech("far-end-speech.wav");
        float[] near = ReadSpeech("near-end-speech.wav");
        const int frameSize = 480;
        const int frames = 1600;
        const int nearStartFrame = 500;
        const int delay = 960;
        var result = new float[frames * frameSize];
        var nearTruth = new float[result.Length];
        var reference = new float[frameSize * 2];
        var microphone = new float[frameSize];
        var processed = new float[frameSize];
        double echoEnergy = 0, farOnlyOutput = 0;
        using var aec = new WebRtcAecProcessor();
        Assert.True(aec.Available);
        aec.Configure(2);
        for (int f = 0; f < frames; f++)
        {
            for (int i = 0; i < frameSize; i++)
            {
                int n = f * frameSize + i;
                float render = far[n % far.Length] * .65f;
                reference[i * 2] = reference[i * 2 + 1] = render;
                float echo = n < delay ? 0 : far[(n - delay) % far.Length] * .65f * .45f;
                float local = f < nearStartFrame ? 0 : near[(n - nearStartFrame * frameSize) % near.Length] * nearGain;
                nearTruth[n] = local;
                microphone[i] = echo + local;
                if (f is >= 300 and < nearStartFrame) echoEnergy += echo * echo;
            }
            aec.ProcessFrame(microphone, reference, 2, processed);
            Array.Copy(processed, 0, result, f * frameSize, frameSize);
            if (f is >= 300 and < nearStartFrame)
                foreach (float sample in processed) farOnlyOutput += sample * sample;
        }
        double bestCorrelation = 0, bestGain = 0;
        int bestLag = 0;
        for (int lag = 0; lag < 960; lag++)
        {
            double dot = 0, truthEnergy = 0, outputEnergy = 0;
            for (int n = 650 * frameSize; n < result.Length; n++)
            {
                double truth = nearTruth[n - lag], actual = result[n];
                dot += truth * actual;
                truthEnergy += truth * truth;
                outputEnergy += actual * actual;
            }
            double correlation = dot / Math.Sqrt(Math.Max(truthEnergy * outputEnergy, 1e-30));
            if (correlation > bestCorrelation)
            {
                bestCorrelation = correlation;
                bestGain = dot / Math.Max(truthEnergy, 1e-30);
                bestLag = lag;
            }
        }
        double nearGainDb = 20 * Math.Log10(Math.Max(bestGain, 1e-20));
        double farAttenuation = 10 * Math.Log10(echoEnergy / Math.Max(farOnlyOutput, 1e-30));
        _output.WriteLine($"nearGain={nearGain}, aligned near correlation={bestCorrelation:F3}, projected gain={nearGainDb:F2}dB, lag={bestLag}, far-only attenuation={farAttenuation:F2}dB");
        Assert.True(aec.Available);
        Assert.True(farAttenuation > 12, $"Far-only attenuation {farAttenuation:F2}dB");
        Assert.True(bestCorrelation > .65, $"Near-end correlation {bestCorrelation:F3}");
        Assert.InRange(nearGainDb, -6, 3);
    }

    private static float[] ReadSpeech(string filename)
    {
        using var reader = new WaveFileReader(Path.Combine(AppContext.BaseDirectory, "Fixtures", filename));
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(1, reader.WaveFormat.Channels);
        var samples = new List<float>();
        var provider = reader.ToSampleProvider();
        var buffer = new float[4096];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.Take(read));
        Assert.True(samples.Count > 48000 * 10);
        return samples.ToArray();
    }
}
