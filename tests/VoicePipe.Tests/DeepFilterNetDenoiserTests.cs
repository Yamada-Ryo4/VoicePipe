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

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 30000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(15);
        }
        return predicate();
    }

    [Fact]
    public async Task DefaultMicrophoneProcessor_UsesDeepFilterNet3WithNonBlockingWarmup()
    {
        var sw = Stopwatch.StartNew();
        using var processor = new MicrophoneFrameProcessor();
        long ctorMs = sw.ElapsedMilliseconds;
        // Constructor must kick off background warmup without blocking UI startup for ~500 ms.
        Assert.True(ctorMs < 150, $"Constructor blocked for {ctorMs} ms");

        // Reading DenoiseAvailable during warmup must NEVER block either!
        sw.Restart();
        _ = processor.DenoiseAvailable;
        Assert.True(sw.ElapsedMilliseconds < 50, $"DenoiseAvailable blocked for {sw.ElapsedMilliseconds} ms");
        Assert.False(processor.DenoiseHasFailed);

        bool ready = await WaitUntilAsync(() => !processor.DenoiseInitializing);
        Assert.True(ready, "Background DeepFilterNet3 warmup did not complete in time");
        Assert.True(processor.DenoiseAvailable);
        Assert.False(processor.DenoiseInitializing);
        Assert.False(processor.DenoiseHasFailed);
        Assert.Equal("DeepFilterNet3", processor.ActiveDenoiserName);
        Assert.Equal(DeepFilterNetFrameProcessor.DefaultStrength, processor.DenoiseWetMix);
    }

    [Fact]
    public void QuietSpeech_PreLiftPreventsSwallowingBelowMinus55Dbfs()
    {
        float[] cleanSpeech = ReadSpeech("near-end-speech.wav");
        const int leadFrames = 100;
        const int speechFrames = 400;
        const int totalFrames = leadFrames + speechFrames + 10;
        int totalSamples = totalFrames * FrameSize;

        // Scale speech down to ~ -58 dBFS (previously 99.2% swallowed without pre-lift!)
        var quiet = new float[totalSamples];
        for (int n = leadFrames * FrameSize; n < (leadFrames + speechFrames) * FrameSize; n++)
            quiet[n] = cleanSpeech[(n - leadFrames * FrameSize) % cleanSpeech.Length] * 0.022f;

        using var denoiser = new DeepFilterNetFrameProcessor();
        Assert.True(denoiser.Available);
        Assert.True(denoiser.SupportsNativeStrength);
        denoiser.SetStrength(0.75f); // 18 dB

        var processed = new float[totalSamples];
        var inFrame = new float[FrameSize];
        var outFrame = new float[FrameSize];
        for (int f = 0; f < totalFrames; f++)
        {
            Array.Copy(quiet, f * FrameSize, inFrame, 0, FrameSize);
            denoiser.ProcessFrame(inFrame, outFrame);
            Array.Copy(outFrame, 0, processed, f * FrameSize, FrameSize);
        }

        int lag = denoiser.DelaySamples;
        // near-end-speech.wav starts with 150 ms of digital silence; measure the TRUE first 150 ms word onset (150..300 ms)!
        double onsetInE = 0, onsetOutE = 0;
        for (int n = (leadFrames + 15) * FrameSize; n < (leadFrames + 30) * FrameSize; n++)
        {
            onsetInE += (double)quiet[n] * quiet[n];
            double y = processed[n + lag];
            onsetOutE += y * y;
        }
        double onsetGainDb = 10 * Math.Log10(Math.Max(onsetOutE, 1e-20) / Math.Max(onsetInE, 1e-20));

        int sStart = (leadFrames + 40) * FrameSize;
        int sEnd = (leadFrames + speechFrames - 20) * FrameSize;
        double inE = 0, outE = 0;
        for (int n = sStart; n < sEnd; n++)
        {
            inE += (double)quiet[n] * quiet[n];
            double y = processed[n + lag];
            outE += y * y;
        }
        double gainDb = 10 * Math.Log10(Math.Max(outE, 1e-20) / Math.Max(inE, 1e-20));
        _output.WriteLine($"Quiet speech (~ -58 dBFS): onset={onsetGainDb:+0.00;-0.00} dB, steady={gainDb:+0.00;-0.00} dB");
        Assert.True(onsetGainDb > -6.0, $"Quiet speech onset was swallowed: {onsetGainDb:F2} dB");
        Assert.True(gainDb > -2.5, $"Quiet speech was swallowed too much: {gainDb:F2} dB");
    }

    [Fact]
    public void LoudPhraseShortPauseThenQuietSpeech_PreLiftRecoversAndPreservesOnset()
    {
        float[] cleanSpeech = ReadSpeech("near-end-speech.wav");
        const int loudFrames = 80;   // 800 ms normal/loud speech
        const int pauseFrames = 35;  // 350 ms natural pause
        const int quietFrames = 120; // 1.2 s quiet speech (~ -56 dBFS)
        const int totalFrames = loudFrames + pauseFrames + quietFrames + 10;
        var input = new float[totalFrames * FrameSize];
        for (int n = 0; n < loudFrames * FrameSize; n++)
            input[n] = cleanSpeech[n % cleanSpeech.Length] * 0.75f;
        int quietStart = (loudFrames + pauseFrames) * FrameSize;
        for (int n = 0; n < quietFrames * FrameSize; n++)
            input[quietStart + n] = cleanSpeech[n % cleanSpeech.Length] * 0.028f;

        using var denoiser = new DeepFilterNetFrameProcessor();
        Assert.True(denoiser.Available);
        denoiser.SetStrength(0.75f);
        var output = new float[input.Length];
        var inF = new float[FrameSize];
        var outF = new float[FrameSize];
        for (int f = 0; f < totalFrames; f++)
        {
            Array.Copy(input, f * FrameSize, inF, 0, FrameSize);
            denoiser.ProcessFrame(inF, outF);
            Array.Copy(outF, 0, output, f * FrameSize, FrameSize);
        }

        int lag = denoiser.DelaySamples;
        double inE = 0, outE = 0;
        for (int n = quietStart; n < quietStart + 50 * FrameSize; n++)
        {
            inE += (double)input[n] * input[n];
            double y = output[n + lag];
            outE += y * y;
        }
        double quietAfterLoudDb = 10 * Math.Log10(Math.Max(outE, 1e-20) / Math.Max(inE, 1e-20));
        _output.WriteLine($"Quiet speech after loud+350ms pause: gain={quietAfterLoudDb:+0.00;-0.00} dB");
        Assert.True(quietAfterLoudDb > -4.5, $"Quiet speech after short pause was swallowed: {quietAfterLoudDb:F2} dB");
    }

    [Fact]
    public void LiveStrengthTransition_MidStreamOnSingleInstanceChangesSuppressionWithoutReset()
    {
        var rng = new Random(20261212);
        const int totalFrames = 320;
        var noise = new float[totalFrames * FrameSize];
        float pink = 0f;
        for (int i = 0; i < noise.Length; i++)
        {
            float w = (float)(rng.NextDouble() * 2 - 1);
            pink = 0.97f * pink + 0.03f * w;
            noise[i] = pink * 0.2f + w * 0.015f;
        }

        using var df = new DeepFilterNetFrameProcessor();
        Assert.True(df.Available);
        int genBefore = df.SessionGeneration;
        df.SetStrength(0.35f);

        var outAll = new float[noise.Length];
        var inF = new float[FrameSize];
        var outF = new float[FrameSize];
        for (int f = 0; f < totalFrames; f++)
        {
            if (f == 160) df.SetStrength(1.0f);
            Array.Copy(noise, f * FrameSize, inF, 0, FrameSize);
            df.ProcessFrame(inF, outF);
            Array.Copy(outF, 0, outAll, f * FrameSize, FrameSize);
        }

        double floorGentle = RmsDb(outAll, 60 * FrameSize, 150 * FrameSize);
        double floorStrong = RmsDb(outAll, 220 * FrameSize, 310 * FrameSize);
        _output.WriteLine($"Live single-instance transition: 35%={floorGentle:F1} dBFS -> 100%={floorStrong:F1} dBFS");
        Assert.Equal(genBefore, df.SessionGeneration);
        Assert.True(floorStrong < floorGentle - 3.0, $"Live strength ramp did not deepen suppression: {floorGentle:F1} -> {floorStrong:F1}");
    }

    [Fact]
    public void LiveStrengthControl_MapsToNativeAttenuationLimit()
    {
        var rng = new Random(1257);
        var noise = new float[200 * FrameSize];
        float pink = 0f;
        for (int i = 0; i < noise.Length; i++)
        {
            float w = (float)(rng.NextDouble() * 2 - 1);
            pink = 0.97f * pink + 0.03f * w;
            noise[i] = pink * 0.2f + w * 0.015f;
        }

        double RunFloor(float strength)
        {
            using var df = new DeepFilterNetFrameProcessor();
            df.SetStrength(strength);
            var outAll = new float[noise.Length];
            var inF = new float[FrameSize];
            var outF = new float[FrameSize];
            for (int f = 0; f < 200; f++)
            {
                Array.Copy(noise, f * FrameSize, inF, 0, FrameSize);
                df.ProcessFrame(inF, outF);
                Array.Copy(outF, 0, outAll, f * FrameSize, FrameSize);
            }
            return RmsDb(outAll, 80 * FrameSize, 195 * FrameSize);
        }

        double floorGentle = RunFloor(0.4f);
        double floorStrong = RunFloor(1.0f);
        _output.WriteLine($"Strength 40% floor={floorGentle:F1} dBFS, 100% floor={floorStrong:F1} dBFS");
        Assert.True(floorStrong < floorGentle - 3.0, $"Expected 100% ({floorStrong:F1}) to suppress >3 dB more than 40% ({floorGentle:F1})");
    }

    [Fact]
    public async Task StrengthZeroToNonZero_KeepsTimelineContinuousAndNeverReplaysStaleAudio()
    {
        using var df = new DeepFilterNetFrameProcessor(asyncInit: false);
        Assert.True(df.Available);
        using var processor = new MicrophoneFrameProcessor(df)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.75f
        };
        var loud = new float[FrameSize * 2];
        for (int i = 0; i < FrameSize; i++)
            loud[i * 2] = loud[i * 2 + 1] = 0.4f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f);
        var silence = new float[FrameSize * 2];

        // Fill DeepFilterNet3's 3-frame (30 ms) internal buffer with loud audio.
        for (int f = 0; f < 10; f++) processor.ProcessPacket(loud, loud.Length);

        // Drag strength to 0%: remaining 30 ms tail of loud audio must drain cleanly (no hard timeline skip!),
        // followed by silence once the 3-frame tail completes.
        processor.DenoiseWetMix = 0f;
        double tailPeak = 0;
        for (int f = 0; f < 3; f++)
        {
            var tail = processor.ProcessPacket(silence, silence.Length);
            tailPeak = Math.Max(tailPeak, tail.Samples.Take(tail.Count).Max(s => Math.Abs(s)));
        }
        Assert.True(tailPeak > 0.05, $"Expected 30 ms tail to finish smoothly instead of skipping (peak={tailPeak})");

        var settledSilence = processor.ProcessPacket(silence, silence.Length);
        Assert.All(settledSilence.Samples.Take(settledSilence.Count), s => Assert.True(Math.Abs(s) < 0.001f));

        // Drag strength back up on silence: must NOT block audio callback and must NOT replay pre-0% loud audio!
        var sw = Stopwatch.StartNew();
        processor.DenoiseWetMix = 0.75f;
        for (int f = 0; f < 5; f++)
        {
            var res = processor.ProcessPacket(silence, silence.Length);
            double maxAbs = res.Samples.Take(res.Count).Max(s => Math.Abs(s));
            Assert.True(maxAbs < 0.001, $"Stale pre-0% audio leaked on frame {f}: peak={maxAbs}");
        }
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 100, $"0% -> 75% transition blocked audio thread for {sw.ElapsedMilliseconds} ms");

        // Wait for background rebuild to finish and verify fresh denoiser is Ready without ever failing.
        Assert.True(await WaitUntilAsync(() => !processor.DenoiseInitializing));
        Assert.True(processor.DenoiseAvailable);
        Assert.False(processor.DenoiseHasFailed);

        // Continue feeding silence through the freshly rebuilt session (covering 3-frame warmup,
        // 10 ms crossfade, and steady wet output): zero stale pre-0% audio may ever leak out!
        for (int f = 0; f < 8; f++)
        {
            var postRebuild = processor.ProcessPacket(silence, silence.Length);
            double maxAbs = postRebuild.Samples.Take(postRebuild.Count).Max(s => Math.Abs(s));
            Assert.True(maxAbs < 0.001, $"Post-rebuild stale pre-0% audio leaked on frame {f}: peak={maxAbs}");
        }
        Assert.True(processor.DenoiseAvailable);
        Assert.False(processor.DenoiseHasFailed);
    }

    [Fact]
    public void LoudSpeechNearFullScale_PreLiftStaysAtUnityWithoutOscillation()
    {
        float[] cleanSpeech = ReadSpeech("near-end-speech.wav");
        float rawPeak = cleanSpeech.Max(s => Math.Abs(s));
        float scale = 0.96f / Math.Max(rawPeak, 1e-6f); // Push peaks to 0.96 (> 0.75 ceiling)
        const int frames = 400;
        var loud = new float[(frames + 10) * FrameSize];
        for (int i = 0; i < frames * FrameSize; i++)
            loud[i] = Math.Clamp(cleanSpeech[i % cleanSpeech.Length] * scale, -0.99f, 0.99f);

        using var denoiser = new DeepFilterNetFrameProcessor();
        denoiser.SetStrength(0.75f);
        var processed = new float[loud.Length];
        var inF = new float[FrameSize];
        var outF = new float[FrameSize];
        for (int f = 0; f < frames + 10; f++)
        {
            Array.Copy(loud, f * FrameSize, inF, 0, FrameSize);
            denoiser.ProcessFrame(inF, outF);
            Array.Copy(outF, 0, processed, f * FrameSize, FrameSize);
        }

        int lag = denoiser.DelaySamples;
        int sStart = 40 * FrameSize, sEnd = (frames - 20) * FrameSize;
        double dot = 0, cleanE = 0, outE = 0, errE = 0;
        for (int i = sStart; i < sEnd; i++)
        {
            double c = loud[i], y = processed[i + lag];
            dot += c * y; cleanE += c * c; outE += y * y;
            double d = y - c; errE += d * d;
        }
        double corr = dot / Math.Sqrt(Math.Max(cleanE * outE, 1e-20));
        double snr = 10 * Math.Log10(cleanE / Math.Max(errE, 1e-20));
        _output.WriteLine($"Loud speech (peak 0.96): corr={corr:F4}, snr={snr:F1} dB");
        Assert.True(corr >= 0.99, $"Loud speech distorted: corr={corr:F4}");
        Assert.True(snr >= 18.0, $"Loud speech SNR degraded: {snr:F1} dB");
    }

    private sealed class DeferredDisposeTestBackend : IDeepFilterNativeBackend
    {
        public ManualResetEventSlim CreateEntered { get; } = new(false);
        public ManualResetEventSlim AllowCreateFinish { get; } = new(false);
        public int CreateCalls;
        public int FreeCalls;

        public IntPtr Create(string modelPath, float attenLimDb)
        {
            Interlocked.Increment(ref CreateCalls);
            CreateEntered.Set();
            AllowCreateFinish.Wait(TimeSpan.FromSeconds(5));
            return (IntPtr)1234;
        }

        public void Free(IntPtr state) => Interlocked.Increment(ref FreeCalls);
        public int GetFrameLength(IntPtr state) => FrameSize;
        public void SetAttenLim(IntPtr state, float limDb) { }

        public unsafe float ProcessFrame(IntPtr state, float* input, float* output)
        {
            for (int i = 0; i < FrameSize; i++) output[i] = input[i];
            return 0f;
        }
    }

    private sealed class CaptureInputDelayBackend : IDeepFilterNativeBackend
    {
        private readonly Queue<float> _delay = new();
        public List<float[]> FedInputs { get; } = new();

        public IntPtr Create(string modelPath, float attenLimDb) => (IntPtr)4321;
        public void Free(IntPtr state) { }
        public int GetFrameLength(IntPtr state) => FrameSize;
        public void SetAttenLim(IntPtr state, float limDb) { }

        public unsafe float ProcessFrame(IntPtr state, float* input, float* output)
        {
            var captured = new float[FrameSize];
            for (int i = 0; i < FrameSize; i++)
            {
                float s = input[i];
                captured[i] = s;
                _delay.Enqueue(s);
                output[i] = _delay.Count > DeepFilterNetFrameProcessor.AlgorithmicDelaySamples
                    ? _delay.Dequeue()
                    : 0f;
            }
            FedInputs.Add(captured);
            return 0f;
        }
    }

    [Fact]
    public async Task ImmediateDisposeDuringAsyncInit_IsSafeAndRaceFree()
    {
        string tempModel = Path.GetTempFileName();
        try
        {
            var backend = new DeferredDisposeTestBackend();
            var deterministic = new DeepFilterNetFrameProcessor(backend, tempModel, asyncInit: true);
            Assert.True(backend.CreateEntered.Wait(TimeSpan.FromSeconds(5)), "Background df_create never started");
            Assert.True(deterministic.IsInitializing);
            Assert.False(deterministic.Available);

            // Dispose while df_create is actively in-flight; once df_create returns, the discarded
            // native handle must be freed off-lock with zero leak and zero resurrection.
            deterministic.Dispose();
            Assert.False(deterministic.Available);
            Assert.False(deterministic.IsInitializing);
            Assert.True(deterministic.HasFailed);

            backend.AllowCreateFinish.Set();
            Assert.True(await WaitUntilAsync(() => Volatile.Read(ref backend.FreeCalls) == 1, timeoutMs: 5000),
                $"Expected discarded in-flight native handle to be freed exactly once, FreeCalls={Volatile.Read(ref backend.FreeCalls)}");
            Assert.Equal(1, Volatile.Read(ref backend.CreateCalls));
            Assert.False(deterministic.Available);

            var inBuf = Enumerable.Repeat(0.2f, FrameSize).ToArray();
            var outBuf = new float[FrameSize];
            Assert.False(deterministic.TryProcessFrame(inBuf, outBuf));
            Assert.All(outBuf, s => Assert.True(float.IsFinite(s)));
        }
        finally
        {
            try { File.Delete(tempModel); } catch { }
        }

        // Also stress real native DeepFilterNet3 asyncInit + immediate Dispose.
        var sampleIn = new float[FrameSize];
        var sampleOut = new float[FrameSize];
        for (int i = 0; i < 3; i++)
        {
            var denoiser = new DeepFilterNetFrameProcessor(asyncInit: true);
            denoiser.Dispose();
            Assert.False(denoiser.Available);
            Assert.False(denoiser.IsInitializing);
            Assert.True(denoiser.HasFailed);
            Assert.False(denoiser.TryProcessFrame(sampleIn, sampleOut));
            Assert.All(sampleOut, s => Assert.True(float.IsFinite(s)));
        }
    }

    [Fact]
    public void QuietPreLift_FrameBoundarySuddenTransient_NoStepCliffOrDistortion()
    {
        string tempModel = Path.GetTempFileName();
        try
        {
            var backend = new CaptureInputDelayBackend();
            using var df = new DeepFilterNetFrameProcessor(backend, tempModel, asyncInit: false);
            Assert.True(df.Available);
            Assert.Equal(1440, df.DelaySamples);

            var quiet = Enumerable.Repeat(0.0005f, FrameSize).ToArray();
            var outBuf = new float[FrameSize];
            // Ramp Pre-Lift gain close to MaxPreLiftGain (6x) over 250 quiet frames (2.5 s).
            for (int f = 0; f < 250; f++)
                Assert.True(df.TryProcessFrame(quiet, outBuf));

            // Frame 250 ends with 0.12 (lifted ~0.71); Frame 251 rises monotonically across the boundary (0.15 -> 0.40 -> 0.72).
            var edgeFrame = Enumerable.Repeat(0.0005f, FrameSize).ToArray();
            edgeFrame[FrameSize - 1] = 0.12f;
            Assert.True(df.TryProcessFrame(edgeFrame, outBuf));

            var transientFrame = Enumerable.Repeat(0.72f, FrameSize).ToArray();
            transientFrame[0] = 0.15f;
            transientFrame[1] = 0.40f;
            Assert.True(df.TryProcessFrame(transientFrame, outBuf));

            float prevBoundary = backend.FedInputs[250][FrameSize - 1];
            float nextBoundary = backend.FedInputs[251][0];
            // Must NOT drop backward into a 5-6x gain cliff across the frame boundary!
            Assert.True(nextBoundary >= prevBoundary,
                $"Pre-Lift injected downward cliff across frame boundary: prev={prevBoundary:F4} -> next={nextBoundary:F4}");
            Assert.All(backend.FedInputs[251], s =>
            {
                Assert.True(float.IsFinite(s));
                Assert.InRange(s, -0.99f, 0.99f);
            });

            // Drain 4 frames of steady 0.72 so the delayed transient emerges and gain settles cleanly at unity.
            var steadyLoud = Enumerable.Repeat(0.72f, FrameSize).ToArray();
            for (int f = 0; f < 4; f++)
            {
                Assert.True(df.TryProcessFrame(steadyLoud, outBuf));
                Assert.All(outBuf, s =>
                {
                    Assert.True(float.IsFinite(s));
                    Assert.InRange(s, -1f, 1f);
                });
            }
            Assert.Equal(0.72f, outBuf[FrameSize - 1], 4);
        }
        finally
        {
            try { File.Delete(tempModel); } catch { }
        }

        // Verify real native DeepFilterNet3 handles quiet-6x -> sudden boundary transient cleanly too.
        using var nativeDf = new DeepFilterNetFrameProcessor(asyncInit: false);
        Assert.True(nativeDf.Available);
        var nativeQuiet = Enumerable.Repeat(0.0005f, FrameSize).ToArray();
        var nativeOut = new float[FrameSize];
        for (int f = 0; f < 200; f++) nativeDf.ProcessFrame(nativeQuiet, nativeOut);
        var nativeBurst = Enumerable.Repeat(0.72f, FrameSize).ToArray();
        nativeBurst[0] = 0.15f;
        nativeBurst[1] = 0.40f;
        nativeDf.ProcessFrame(nativeBurst, nativeOut);
        for (int f = 0; f < 6; f++)
        {
            nativeDf.ProcessFrame(nativeBurst, nativeOut);
            Assert.All(nativeOut, s =>
            {
                Assert.True(float.IsFinite(s));
                Assert.InRange(s, -1f, 1f);
            });
        }
        Assert.True(nativeDf.Available);
    }

    [Fact]
    public async Task DeepFilterNet3_InitializeResetAndSanitizeAcrossFullDelayWorkCleanly()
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

        // Verify output stays 100% finite through and beyond the full 1440-sample (3-frame) delay!
        var clean = new float[FrameSize];
        for (int f = 0; f < 8; f++)
        {
            denoiser.ProcessFrame(clean, output);
            Assert.All(output, s => Assert.True(float.IsFinite(s)));
        }

        // Hot async reset returns immediately and completes cleanly in background.
        sw.Restart();
        denoiser.BeginAsyncReset();
        Assert.True(sw.ElapsedMilliseconds < 50, $"BeginAsyncReset blocked for {sw.ElapsedMilliseconds} ms");
        Assert.True(await WaitUntilAsync(() => !denoiser.IsInitializing));
        Assert.True(denoiser.Available);
        Assert.False(denoiser.HasFailed);
        denoiser.ProcessFrame(clean, output);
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
