using System.Diagnostics;
using NAudio.Wave;
using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

/// <summary>
/// Block B regression suite covering P1/P2/P3 audit fixes across RingBuffer, AudioMixEngine,
/// MonitorOutput, VirtualMicWriter, EndpointMetadataReader, and PeakMonitor.
/// </summary>
public sealed class BlockBAuditRegressionTests
{
    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(15);
        }
        return predicate();
    }

    private sealed class ScriptedMonitorPlayer : IMonitorWavePlayer
    {
        private readonly Action<ScriptedMonitorPlayer>? _onPlay;
        public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
        public int LatencyMs { get; }
        public RenderDeviceInfo Device { get; }
        public IWaveProvider? BoundProvider { get; private set; }
        public bool Disposed { get; private set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public ScriptedMonitorPlayer(RenderDeviceInfo device, int latencyMs, Action<ScriptedMonitorPlayer>? onPlay = null)
        {
            Device = device;
            LatencyMs = latencyMs;
            _onPlay = onPlay;
        }

        public void Init(IWaveProvider provider) => BoundProvider = provider;

        public void Play()
        {
            PlaybackState = PlaybackState.Playing;
            _onPlay?.Invoke(this);
        }

        public void RaiseStopped(Exception? ex = null)
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(ex));
        }

        public void Stop() => PlaybackState = PlaybackState.Stopped;

        public void Dispose()
        {
            Disposed = true;
            PlaybackState = PlaybackState.Stopped;
        }
    }

    private sealed class ScriptedMonitorResolver : IMonitorDeviceResolver
    {
        public Dictionary<string, RenderDeviceInfo> Devices { get; } = new();
        public RenderDeviceInfo? DefaultDevice { get; set; }
        public Func<RenderDeviceInfo, int, IMonitorWavePlayer>? PlayerFactory { get; set; }
        public List<(string DeviceId, int LatencyMs)> CreateAttempts { get; } = new();
        public ScriptedMonitorPlayer? LastPlayer { get; private set; }

        public RenderDeviceInfo? ResolveExplicit(string deviceId)
            => Devices.TryGetValue(deviceId, out var dev) ? dev : null;

        public RenderDeviceInfo? ResolveDefault() => DefaultDevice;

        public IMonitorWavePlayer CreatePlayer(RenderDeviceInfo device, int latencyMs)
        {
            CreateAttempts.Add((device.Id, latencyMs));
            var player = PlayerFactory != null
                ? PlayerFactory(device, latencyMs)
                : new ScriptedMonitorPlayer(device, latencyMs);
            LastPlayer = player as ScriptedMonitorPlayer;
            return player;
        }
    }

    // ── P1-14: Non-48kHz mic resampler QPC does not drift when DevicePosition is stuck at 0 ──

    [Fact]
    public void P1_14_Non48kMicResamplerQpcDoesNotDriftWithStuckZeroDevicePosition()
    {
        using var engine = new AudioMixEngine();
        var fmt44k = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        const int framesPerPacket = 441; // exact 10 ms at 44.1 kHz
        var samples = new float[framesPerPacket * 2];
        const ulong baseQpc = 100_000_000UL;
        const ulong packetStep100Ns = 100_000UL; // 10 ms

        for (int i = 0; i < 60; i++)
        {
            ulong expectedQpc = baseQpc + (ulong)i * packetStep100Ns;
            var pkt = new MicrophoneCapturePacket(
                samples,
                samples.Length,
                fmt44k,
                DevicePosition: 0, // stuck-zero driver position
                QpcPosition100Ns: expectedQpc,
                HasDiscontinuity: i == 0,
                HasTimestampError: false);
            engine.FeedMic(pkt);

            long drift100Ns = (long)engine.LastMicPipelineQpcPosition100Ns - (long)expectedQpc;
            Assert.InRange(Math.Abs(drift100Ns), 0, 2_000); // within 0.2 ms (old bug drifted +600 ms!)
        }
    }

    // ── P1-15: 1-frame drift uses ultra-short smoothing vs 128-frame emergency crossfade + NaN tail safety ──

    [Fact]
    public void P1_15_DriftMicroSmoothingVsEmergencyCrossfadeAndNanTailSanitization()
    {
        var fmt48k = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        const int blockFrames = 480;
        const int blockSamples = blockFrames * 2;
        var outBytes = new byte[blockSamples * 4];
        var outFloats = new float[blockSamples];

        // 1) 1-frame slow drift drop MUST only smooth <= DriftSmoothFrames (6), NOT smear 128 frames of DC!
        using (var engine = new AudioMixEngine { AppGain = 1.0f, MicGain = 1.0f })
        {
            // Seed 3 blocks of +0.5f (2880) followed by 2 blocks of -0.5f (1920) => 4800 samples (> 3840 watermark, < 7680 emergency).
            var posBlock = Enumerable.Repeat(0.5f, blockSamples).ToArray();
            var negBlock = Enumerable.Repeat(-0.5f, blockSamples).ToArray();
            for (int i = 0; i < 3; i++) engine.FeedMic(posBlock, posBlock.Length, fmt48k);
            for (int i = 0; i < 2; i++) engine.FeedMic(negBlock, negBlock.Length, fmt48k);

            // Reads 0..2 drain the 3 positive blocks (streak reaches 3, no drop yet) while feeding negative blocks so Available stays 4800.
            // After Read 2, _lastMicOutL/R == +0.5f and the entire queued 4800 samples are -0.5f.
            for (int i = 0; i < 3; i++)
            {
                engine.Read(outBytes, 0, outBytes.Length);
                engine.FeedMic(negBlock, negBlock.Length, fmt48k);
            }

            // Read 3 hits streak == 4 -> triggers 1-frame DropOldest(2, 2) (hadDriftDrop=true, hadEmergencyDrop=false) right on the +0.5f -> -0.5f boundary!
            engine.Read(outBytes, 0, outBytes.Length);
            Buffer.BlockCopy(outBytes, 0, outFloats, 0, outBytes.Length);

            Assert.Equal(2, engine.MicDroppedSamplesTotal);
            // Frame 0 is smoothly blended (+0.5 * 6/7 + -0.5 * 1/7 ≈ +0.357f), NOT a hard -0.5f step.
            Assert.InRange(outFloats[0], 0.30f, 0.42f);
            // Frame 6 & Frame 10 (past DriftSmoothFrames=6, well inside old 128-frame DC smear window) MUST already be -0.5f!
            Assert.InRange(outFloats[6 * 2], -0.51f, -0.49f);
            Assert.InRange(outFloats[10 * 2], -0.51f, -0.49f);
        }

        // 2) Emergency trim (>80 ms) MUST apply 128-frame crossfade, and a raw trailing NaN in MicBuffer must NOT poison the fade!
        using (var engine = new AudioMixEngine { AppGain = 1.0f, MicGain = 1.0f })
        {
            var prevWithNanTail = Enumerable.Repeat(0.4f, blockSamples).ToArray();
            prevWithNanTail[^2] = float.NaN;
            prevWithNanTail[^1] = float.PositiveInfinity;
            // Write directly into MicBuffer so ReadMicWithDriftControl actually observes raw NaN/Inf at block tail.
            engine.MicBuffer.Write(prevWithNanTail, 0, prevWithNanTail.Length);
            engine.Read(outBytes, 0, outBytes.Length); // _lastMicOutL/R must sanitize NaN/Inf to 0f

            // Burst > MaxLowLatencyQueueSamples (7680) of +0.4f -> triggers emergency trim (hadEmergencyDrop=true)
            var burst = Enumerable.Repeat(0.4f, AudioMixEngine.MaxLowLatencyQueueSamples + 1000).ToArray();
            engine.FeedMic(burst, burst.Length, fmt48k);
            engine.Read(outBytes, 0, outBytes.Length);
            Buffer.BlockCopy(outBytes, 0, outFloats, 0, outBytes.Length);

            Assert.All(outFloats, s => Assert.True(float.IsFinite(s)));
            // Smooth ramp from sanitized 0f -> +0.4f over 128 frames: midpoint frame 64 MUST be ~0.2f (not 0f silence from NaN poisoning!).
            Assert.InRange(outFloats[64 * 2], 0.16f, 0.24f);
            Assert.InRange(outFloats[128 * 2], 0.39f, 0.41f);
        }

        // 3) Monitor path underrun resets _lastMonitorOutL/R to 0f and raw NaN tail never poisons monitor crossfade.
        using (var engine = new AudioMixEngine())
        {
            var monPos = Enumerable.Repeat(0.6f, 200).ToArray();
            engine.MonitorBuffer.Write(monPos, 0, monPos.Length);
            var monRead = new float[200];
            Assert.Equal(200, engine.ReadMonitorSamples(monRead, 0, 200)); // _lastMonitorOut = 0.6f

            // Underrun read (0 available < 200 requested) -> must reset _lastMonitorOut to 0f
            Assert.Equal(0, engine.ReadMonitorSamples(monRead, 0, 200));

            // Emergency drop write of 0.6f -> frame 0 should ramp from 0f (not stay stuck at 0.6f)
            var monBurst = Enumerable.Repeat(0.6f, 600).ToArray();
            engine.MonitorBuffer.WriteAndTrimToLatest(monBurst, 0, monBurst.Length, maxSamples: 400, keepSamples: 300, frameAlignment: 2);
            var afterDrop = new float[300];
            Assert.Equal(300, engine.ReadMonitorSamples(afterDrop, 0, 300));
            Assert.True(afterDrop[0] < 0.05f, $"Expected ramp from 0f after underrun, got {afterDrop[0]}");
            Assert.All(afterDrop, s => Assert.True(float.IsFinite(s)));
        }
    }

    // ── P1-16 + P2-1 + P2-3: MonitorOutput retry budget, Stop/EnsureStarted reset, offline explicit, bounds ──

    [Fact]
    public async Task P1_16_MonitorFirstPrefillReadDoesNotResetRetryBudgetAndStopEnsureStartedResetsBudget()
    {
        using var engine = new AudioMixEngine { VbCableActive = false, MonitorEnabled = true };
        var flakyDev = new RenderDeviceInfo("flaky-hp", "Flaky USB Headset");
        bool failAfterPrefill = true;

        var resolver = new ScriptedMonitorResolver
        {
            DefaultDevice = flakyDev,
            PlayerFactory = (dev, ms) => new ScriptedMonitorPlayer(dev, ms, p =>
            {
                // Mimic NAudio WasapiOut.PlayThread: 1 pre-fill Read() BEFORE AudioClient.Start() fails!
                var prefill = new byte[480 * 2 * 4];
                p.BoundProvider!.Read(prefill, 0, prefill.Length);
                if (failAfterPrefill)
                {
                    _ = Task.Run(() => p.RaiseStopped(new InvalidOperationException("AudioClient.Start failed")));
                }
            })
        };
        resolver.Devices[flakyDev.Id] = flakyDev;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 15);
        monitor.EnsureStarted();

        // Must exhaust MaxRecoveryAttempts (5) and reach Failed instead of looping forever!
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Failed, timeoutMs: 12000),
            $"Monitor never reached Failed (attempts={resolver.CreateAttempts.Count}, state={monitor.State})");
        Assert.Equal(6, resolver.CreateAttempts.Count); // initial attempt + 5 recoveries

        // Stop() + EnsureStarted() (production path) MUST reset both retry budget AND latency tier back to 15 ms!
        failAfterPrefill = false;
        monitor.Stop();
        monitor.EnsureStarted();
        Assert.Equal(MonitorPlaybackState.Playing, monitor.State);
        Assert.Equal(15, monitor.ActiveLatencyMs);

        // Also verify direct EnsureStarted() from Failed resets budget/tier when device recovers!
        failAfterPrefill = true;
        resolver.LastPlayer!.RaiseStopped(new InvalidOperationException("Drop again"));
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Failed, timeoutMs: 12000));

        failAfterPrefill = false;
        monitor.EnsureStarted();
        Assert.Equal(MonitorPlaybackState.Playing, monitor.State);
        Assert.Equal(15, monitor.ActiveLatencyMs);

        // Sustained healthy playback (>= HealthyReadsBeforeBudgetReset reads) resets budget so a later drop gets full 5 retries.
        var steadyBuf = new byte[480 * 2 * 4];
        for (int i = 0; i < MonitorOutput.HealthyReadsBeforeBudgetReset; i++)
            resolver.LastPlayer!.BoundProvider!.Read(steadyBuf, 0, steadyBuf.Length);

        int attemptsBeforeDrop = resolver.CreateAttempts.Count;
        failAfterPrefill = true;
        resolver.LastPlayer!.RaiseStopped(new InvalidOperationException("Later disconnect"));
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Failed, timeoutMs: 12000));
        Assert.Equal(attemptsBeforeDrop + 5, resolver.CreateAttempts.Count);
    }

    [Fact]
    public void P2_03_OfflineExplicitWindowsEndpointEntersRecoveringInsteadOfPermanentFailed()
    {
        using var engine = new AudioMixEngine();
        // Valid Windows endpoint GUID whose registry Properties key does not exist on host.
        const string offlineWinId = "{0.0.0.00000000}.{22222222-3333-4444-5555-666666666666}";
        var speakers = new RenderDeviceInfo("spk-1", "Speakers (Realtek)");
        var resolver = new ScriptedMonitorResolver { DefaultDevice = speakers };

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 500);
        monitor.TargetDeviceId = offlineWinId;
        monitor.Start();

        // Must enter Recovering (waiting for explicit headset to come back), NOT permanent Failed, and never activate!
        Assert.Equal(MonitorPlaybackState.Recovering, monitor.State);
        Assert.Empty(resolver.CreateAttempts);

        // Once an active device resolves with that unreadable Windows endpoint ID, fail-closed MUST still block activation!
        resolver.Devices[offlineWinId] = new RenderDeviceInfo(offlineWinId, "Renamed Physical Or Virtual");
        monitor.Stop();
        monitor.Start();
        Assert.Equal(MonitorPlaybackState.Failed, monitor.State);
        Assert.Empty(resolver.CreateAttempts);
    }

    [Fact]
    public void P2_01_MonitorProviderReadValidatesBoundsZeroLenAnd8ByteStereoAlignment()
    {
        using var engine = new AudioMixEngine { VbCableActive = true, MonitorEnabled = true };
        var dev = new RenderDeviceInfo("hp-bounds", "Headphones");
        var resolver = new ScriptedMonitorResolver { DefaultDevice = dev };
        resolver.Devices[dev.Id] = dev;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 50);
        monitor.Start();
        var provider = resolver.LastPlayer!.BoundProvider!;

        var buf = new byte[16];
        Assert.Throws<ArgumentNullException>(() => provider.Read(null!, 0, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Read(buf, -1, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Read(buf, 0, -4));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Read(buf, int.MaxValue, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Read(buf, 12, 8));

        // Valid zero-length boundary read at offset == buf.Length must not throw IndexOutOfRangeException!
        Assert.Equal(0, provider.Read(buf, buf.Length, 0));
        Assert.Equal(0, provider.Read(Array.Empty<byte>(), 0, 0));

        // Unaligned 12-byte read (1.5 stereo frames) must align to 8 bytes (1 stereo frame), clear trailing 4 bytes,
        // and preserve stereo L/R alignment on subsequent reads!
        engine.MonitorBuffer.Write(new[] { 0.25f, -0.25f, 0.75f, -0.75f }, 0, 4);
        var unaligned = Enumerable.Repeat((byte)0xFF, 12).ToArray();
        Assert.Equal(12, provider.Read(unaligned, 0, 12));
        Assert.Equal(0.25f, BitConverter.ToSingle(unaligned, 0), 5);
        Assert.Equal(-0.25f, BitConverter.ToSingle(unaligned, 4), 5);
        Assert.Equal(0, unaligned[8]);
        Assert.Equal(0, unaligned[9]);
        Assert.Equal(0, unaligned[10]);
        Assert.Equal(0, unaligned[11]);

        var nextFrame = new byte[8];
        Assert.Equal(8, provider.Read(nextFrame, 0, 8));
        Assert.Equal(0.75f, BitConverter.ToSingle(nextFrame, 0), 5);
        Assert.Equal(-0.75f, BitConverter.ToSingle(nextFrame, 4), 5);
    }

    // ── P1-17 + P2-11 + P3: Renamed VB-Cable A/B & VoiceMeeter isolation + dead DWORD key removed ──

    [Fact]
    public void P1_17_RenamedVbCableABAndVoiceMeeterBlockedOnMonitorAndWriterStaysExact()
    {
        // Monitor exclusion MUST block hyphenless PnP hardware IDs for VB-Cable A/B/C/D and VoiceMeeter.
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("oem12.inf:hash:VBAudioVACAWDM:1.0:vbaudiovacawdm"));
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("oem13.inf:hash:VBAudioVACBWDM:1.0:vbaudiovacbwdm"));
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("oem15.inf:hash:VBAudioVMVAIO:1.0:vbaudiovmvaio"));
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("ROOT\\MEDIA\\0002 VBAudioVMAUX"));
        Assert.False(VirtualMicWriter.IsVirtualCableRenderMetadata("HDAUDIO\\FUNC_01&VEN_10EC Realtek"));

        // Writer exact selector MUST still reject VoiceMeeter PnP IDs and only accept VB-Cable!
        Assert.False(VirtualMicWriter.IsExactVbCableWriterMetadata("oem15.inf:hash:VBAudioVMVAIO:1.0:vbaudiovmvaio"));
        Assert.False(VirtualMicWriter.IsExactVbCableWriterMetadata("ROOT\\MEDIA\\0002 VBAudioVMAUX"));
        Assert.True(VirtualMicWriter.IsExactVbCableWriterMetadata("oem10.inf:hash:VBAudioVACWDM:1.0:vbaudiovacwdm"));

        // EndpointMetadataReader dead DWORD key ,22 removed while verified string keys stay active.
        Assert.False(EndpointMetadataReader.IsDriverIdentityPropertyKey("{a45c254e-df1c-4efd-8020-67d146a850e0},22"));
        Assert.True(EndpointMetadataReader.IsDriverIdentityPropertyKey("{b3f8fa53-0004-438e-9003-51a46e139bfc},2"));
        Assert.True(EndpointMetadataReader.IsDriverIdentityPropertyKey("{a45c254e-df1c-4efd-8020-67d146a850e0},6"));
        Assert.True(EndpointMetadataReader.IsDriverIdentityPropertyKey("{233164c8-1b2c-4c7d-bc68-b671687a2567},1"));

        // VirtualMicWriter.IsAlive safe concurrently with Stop/Dispose
        using var writer = new VirtualMicWriter();
        Assert.False(writer.IsAlive);
        writer.Stop();
        Assert.False(writer.IsAlive);
    }

    // ── P2-2: GenerateMonitorStandalone respects _appRouteActive + bounds validation ──

    [Fact]
    public void P2_02_GenerateMonitorStandaloneMasksInactiveAppRouteAndValidatesBounds()
    {
        using var engine = new AudioMixEngine
        {
            MonitorEnabled = true,
            MonitorApp = true,
            MonitorMic = false,
            AppGain = 1.0f,
            MonitorGain = 1.0f
        };

        engine.SetAppRouteActive(false);
        // Simulate a late App write arriving while App route is inactive.
        engine.FeedApp(Enumerable.Repeat(0.5f, 480 * 2).ToArray(), 480 * 2);

        var outBuf = new float[480 * 2];
        engine.GenerateMonitorStandalone(outBuf, outBuf.Length);
        Assert.All(outBuf, s => Assert.Equal(0f, s));

        // Bounds validation on GenerateMonitorStandalone
        Assert.Throws<ArgumentNullException>(() => engine.GenerateMonitorStandalone(null!, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.GenerateMonitorStandalone(outBuf, -2));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.GenerateMonitorStandalone(outBuf, outBuf.Length + 2));
    }

    // ── P1-18: PeakMonitor concurrent Stop() + StopAsync() waits until loop truly exits ──

    [Fact]
    public async Task P1_18_PeakMonitorConcurrentStopAsyncWaitsForActualLoopExit()
    {
        await PeakMonitor.StopAsync();
        var loopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loopFinished = 0;

        PeakMonitor.CustomLoopForTesting = async (_, _) =>
        {
            loopEntered.TrySetResult();
            await allowExit.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            Interlocked.Exchange(ref loopFinished, 1);
        };

        try
        {
            PeakMonitor.Start();
            await loopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Fire Stop() (first StopAsync) AND immediately await a second StopAsync() concurrently!
            PeakMonitor.Stop();
            var secondStop = PeakMonitor.StopAsync();

            await Task.Delay(80);
            Assert.False(secondStop.IsCompleted, "Second StopAsync returned prematurely while MonitorLoop was still running!");
            Assert.Equal(0, Volatile.Read(ref loopFinished));

            allowExit.TrySetResult();
            bool exited = await secondStop.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited);
            Assert.Equal(1, Volatile.Read(ref loopFinished));
        }
        finally
        {
            allowExit.TrySetResult();
            PeakMonitor.CustomLoopForTesting = null;
            await PeakMonitor.StopAsync();
        }
    }

    // ── RingBuffer P1-15 + P3: distinct drop flags, Write overflow, empty read, negative bounds ──

    [Fact]
    public void RingBufferDropFlagsWriteOverflowEmptyReadAndNegativeBounds()
    {
        var rb = new RingBuffer(16); // capacity = 16

        // Write overflow MUST mark hadEmergencyDrop=true
        var overflow = Enumerable.Range(0, 24).Select(i => (float)i).ToArray();
        rb.Write(overflow, 0, overflow.Length);

        // Zero-count read returns 0 with false flags and preserves pending hadEmergencyDrop for next real read!
        var tmp = new float[16];
        Assert.Equal(0, rb.Read(tmp, 0, 0, out bool em0, out bool dr0));
        Assert.False(em0);
        Assert.False(dr0);

        Assert.Equal(16, rb.Read(tmp, 0, 16, out bool em1, out bool dr1));
        Assert.True(em1);
        Assert.False(dr1);

        // Empty read returns 0 with false flags
        Assert.Equal(0, rb.Read(tmp, 0, 8, out bool emEmpty, out bool drEmpty));
        Assert.False(emEmpty);
        Assert.False(drEmpty);

        // DropOldest sets hadDriftDrop=true and hadEmergencyDrop=false
        rb.Write(new float[8], 0, 8);
        Assert.Equal(2, rb.DropOldest(2, 2));
        Assert.Equal(6, rb.Read(tmp, 0, 6, out bool em2, out bool dr2));
        Assert.False(em2);
        Assert.True(dr2);

        // Legacy Read(int) validates count >= 0 and clears pending drop flag
        Assert.Throws<ArgumentOutOfRangeException>(() => rb.Read(-1));
        rb.Write(new float[8], 0, 8);
        rb.DropOldest(2, 2);
        Assert.Equal(4, rb.Read(4).Length);
        Assert.Equal(2, rb.Read(tmp, 0, 2, out bool emAfterLegacy, out bool drAfterLegacy));
        Assert.False(emAfterLegacy);
        Assert.False(drAfterLegacy);

        // Negative maxSamples rejected cleanly
        Assert.Throws<ArgumentOutOfRangeException>(() => rb.TrimToLatest(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rb.WriteAndTrimToLatest(tmp, 0, 2, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rb.WriteAndTrimIfEpoch(rb.Epoch, tmp, 0, 2, -1, 0));
    }

    private sealed class CountingDenoiser : IAudioFrameDenoiser
    {
        public bool Available => true;
        public int Resets { get; private set; }
        public void ProcessFrame(float[] input, float[] output) => Array.Copy(input, output, MicrophoneFrameProcessor.FrameSize);
        public void Reset() => Resets++;
        public void Dispose() { }
    }

    private sealed class CountingStreamingAec : IStreamingAudioEchoCanceller
    {
        public bool Available => true;
        public int ReferenceChannels { get; private set; } = 2;
        public int Resets { get; private set; }
        public void Configure(int channels) => ReferenceChannels = channels;
        public void ProcessRenderFrame(float[] referenceInterleaved, int referenceChannels) { }
        public void ProcessCaptureFrame(float[] microphone, float[] output) => Array.Copy(microphone, output, MicrophoneFrameProcessor.FrameSize);
        public void ProcessFrame(float[] microphone, float[] referenceInterleaved, int referenceChannels, float[] output) => Array.Copy(microphone, output, MicrophoneFrameProcessor.FrameSize);
        public void Reset() => Resets++;
        public void Dispose() { }
    }

    [Fact]
    public void ResetBuffersPreserveMicProcessing_ClearsQueuesWithoutResettingAecOrDenoiser()
    {
        var denoiser = new CountingDenoiser();
        var aec = new CountingStreamingAec();
        using var processor = new MicrophoneFrameProcessor(denoiser, aec)
        {
            DenoiseEnabled = true,
            EchoCancellationEnabled = true
        };
        using var engine = new AudioMixEngine(processor)
        {
            AppGain = 1.0f,
            MicGain = 1.0f,
            MonitorEnabled = true,
            VbCableActive = true
        };

        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);
        var samples = Enumerable.Repeat(0.25f, 960).ToArray();
        engine.FeedApp(samples, samples.Length);
        engine.FeedMic(samples, samples.Length, fmt);
        var outBytes = new byte[480 * 2 * 4];
        engine.Read(outBytes, 0, outBytes.Length);
        engine.FeedApp(samples, samples.Length);
        engine.FeedMic(samples, samples.Length, fmt);

        int micEpochBefore = engine.MicBuffer.Epoch;
        int monEpochBefore = engine.MonitorBuffer.Epoch;
        int aecResetsBefore = aec.Resets;
        int denoiserResetsBefore = denoiser.Resets;

        engine.ResetBuffersPreserveMicProcessing();

        Assert.Equal(0, engine.MicBuffer.Available);
        Assert.Equal(0, engine.MonitorBuffer.Available);
        Assert.NotEqual(micEpochBefore, engine.MicBuffer.Epoch);
        Assert.NotEqual(monEpochBefore, engine.MonitorBuffer.Epoch);
        Assert.Equal(aecResetsBefore, aec.Resets);
        Assert.Equal(denoiserResetsBefore, denoiser.Resets);

        // Full Reset() still resets AEC and denoiser when mic is actually replaced
        engine.Reset();
        Assert.Equal(aecResetsBefore + 1, aec.Resets);
        Assert.Equal(denoiserResetsBefore + 1, denoiser.Resets);
    }

    [Fact]
    public void MicGain_AllowsUpTo300PercentWithSoftLimit()
    {
        using var engine = new AudioMixEngine { AppGain = 0f, MicGain = 3.0f };
        Assert.Equal(3.0f, engine.MicGain);

        // Values above 300% clamp cleanly to 300%
        engine.MicGain = 5.0f;
        Assert.Equal(3.0f, engine.MicGain);

        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);
        // Quiet mic (-40 dBFS = 0.01) boosted by 3.0^1.7 (~6.473x) => ~0.06473
        var quiet = Enumerable.Repeat(0.01f, 960).ToArray();
        engine.FeedMic(quiet, quiet.Length, fmt);
        var bytes = new byte[960 * 4];
        engine.Read(bytes, 0, bytes.Length);
        float sample = BitConverter.ToSingle(bytes, 0);
        Assert.InRange(sample, 0.060f, 0.068f);

        // Loud mic (0.5) boosted by 6.473x is soft-limited strictly inside [-1, 1]
        var loud = Enumerable.Repeat(0.5f, 960).ToArray();
        engine.FeedMic(loud, loud.Length, fmt);
        engine.Read(bytes, 0, bytes.Length);
        float limited = BitConverter.ToSingle(bytes, 0);
        Assert.True(float.IsFinite(limited) && limited > 0.85f && limited <= 1.0f);
    }
}
