using System.Diagnostics;
using System.IO;
using NAudio.Wave;
using VoicePipe.Audio;
using Xunit;
using Xunit.Abstractions;

namespace VoicePipe.Tests;

public sealed class DeepFilterNetDenoiserTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;
    private readonly ITestOutputHelper _output;

    public DeepFilterNetDenoiserTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void DefaultMicrophoneProcessor_UsesDeepFilterNet3AtFullWetMix()
    {
        var sw = Stopwatch.StartNew();
        using var processor = new MicrophoneFrameProcessor();
        long ctorMs = sw.ElapsedMilliseconds;
        // Constructor must kick off background warmup without blocking UI startup for ~500 ms.
        Assert.True(ctorMs < 150, $"Constructor blocked for {ctorMs} ms");
        Assert.True(processor.DenoiseAvailable);
        Assert.False(processor.DenoiseInitializing);
        Assert.Equal("DeepFilterNet3", processor.ActiveDenoiserName);
        Assert.Equal(1.0f, processor.DenoiseWetMix);
    }

    [Fact]
    public void ImmediateDisposeDuringAsyncInit_IsSafeAndRaceFree()
    {
        for (int i = 0; i < 5; i++)
        {
            var denoiser = new DeepFilterNetFrameProcessor();
            denoiser.Dispose();
        }
    }

    [Fact]
    public void DeepFilterNet3_InitializeResetAndSanitizeWorkCleanly()
    {
        using var denoiser = new DeepFilterNetFrameProcessor();
        Assert.True(denoiser.Available);
        Assert.Equal(1440, denoiser.DelaySamples);

        // Freshly initialized session must skip redundant reload on Reset().
        var sw = Stopwatch.StartNew();
        denoiser.Reset();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 50, $"Idle reset took {sw.ElapsedMilliseconds} ms");

        var input = new float[FrameSize];
        var output = new float[FrameSize];
        input[0] = float.NaN;
        input[1] = float.PositiveInfinity;
        input[2] = float.NegativeInfinity;
        input[3] = 5f;
        denoiser.ProcessFrame(input, output);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));

        denoiser.Reset();
        Assert.True(denoiser.Available);
        denoiser.ProcessFrame(new float[FrameSize], output);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void DeepFilterNet3_RealSpeechSuppressesNoiseWithExactDelayAndHighFidelity()
    {
        float[] cleanSpeech = ReadSpeech("near-end-speech.wav");
        const int noiseOnlyFrames = 250;
        const int speechFrames = 600;
        const int tailFrames = 150;
        const int totalFrames = noiseOnlyFrames + speechFrames + tailFrames;
        int totalSamples = totalFrames * FrameSize;

        var rng = new Random(20261211);
        var clean = new float[totalSamples];
        var noisy = new float[totalSamples];
        float pink = 0f;
        for (int n = 0; n < totalSamples; n++)
        {
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            pink = 0.97f * pink + 0.03f * white;
            float bg = pink * 0.22f + white * 0.015f;
            int frame = n / FrameSize;
            float speech = frame >= noiseOnlyFrames && frame < noiseOnlyFrames + speechFrames
                ? cleanSpeech[(n - noiseOnlyFrames * FrameSize) % cleanSpeech.Length] * 0.72f
                : 0f;
            clean[n] = speech;
            noisy[n] = Math.Clamp(speech + bg, -0.99f, 0.99f);
        }

        using var denoiser = new DeepFilterNetFrameProcessor();
        Assert.True(denoiser.Available);
        var processed = new float[totalSamples];
        var inFrame = new float[FrameSize];
        var outFrame = new float[FrameSize];

        var sw = Stopwatch.StartNew();
        for (int f = 0; f < totalFrames; f++)
        {
            Array.Copy(noisy, f * FrameSize, inFrame, 0, FrameSize);
            denoiser.ProcessFrame(inFrame, outFrame);
            Array.Copy(outFrame, 0, processed, f * FrameSize, FrameSize);
        }
        sw.Stop();

        int lag = denoiser.DelaySamples;
        double rawNoiseDb = RmsDb(noisy, 50 * FrameSize, noiseOnlyFrames * FrameSize);
        double outNoiseDb = RmsDb(processed, 50 * FrameSize + lag, noiseOnlyFrames * FrameSize);
        double noiseSuppressionDb = rawNoiseDb - outNoiseDb;

        int sStart = (noiseOnlyFrames + 50) * FrameSize;
        int sEnd = (noiseOnlyFrames + speechFrames - 50) * FrameSize;
        double dot = 0, cleanE = 0, outE = 0, errE = 0;
        for (int n = sStart; n < sEnd; n++)
        {
            double c = clean[n];
            double y = processed[n + lag];
            dot += c * y;
            cleanE += c * c;
            outE += y * y;
            double d = y - c;
            errE += d * d;
        }
        double corr = dot / Math.Sqrt(Math.Max(cleanE * outE, 1e-20));
        double snrDb = 10 * Math.Log10(cleanE / Math.Max(errE, 1e-20));
        double msPerFrame = sw.Elapsed.TotalMilliseconds / totalFrames;

        _output.WriteLine($"DeepFilterNet3: noiseSupp={noiseSuppressionDb:F1} dB, corr={corr:F3}, snr={snrDb:F1} dB, wall={msPerFrame:F3} ms/10ms");
        Assert.True(noiseSuppressionDb >= 15.0, $"Noise suppression too low: {noiseSuppressionDb:F2} dB");
        Assert.True(corr >= 0.90, $"Speech correlation too low: {corr:F3}");
        Assert.True(snrDb >= 10.0, $"Output SNR too low: {snrDb:F2} dB");
    }

    private static double RmsDb(float[] samples, int start, int end)
    {
        double sumSq = 0;
        int count = Math.Max(1, end - start);
        for (int i = start; i < end; i++) sumSq += (double)samples[i] * samples[i];
        return 10 * Math.Log10(Math.Max(sumSq / count, 1e-20));
    }

    private static float[] ReadSpeech(string filename)
    {
        using var reader = new WaveFileReader(Path.Combine(AppContext.BaseDirectory, "Fixtures", filename));
        var samples = new List<float>();
        var provider = reader.ToSampleProvider();
        var buffer = new float[4096];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.Take(read));
        return samples.ToArray();
    }
}
