using System.Diagnostics;
using System.IO;
using NAudio.Wave;
using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

/// <summary>
/// Full regression suite covering every P1/P2/P3 finding from the independent v1.2.57 audit:
/// non-blocking DF3 warmup/rebuild, continuous denoiser timeline, RingBuffer atomic trim & crossfade,
/// MonitorOutput CABLE Input hard isolation & tiered latency fallback, MicCapturer Stop/RecordingStopped
/// deadlock freedom & init-failure retry, AEC3 late reference deduplication, stereo dry preservation,
/// batched recovery & mic discontinuity coalescing, atomic route read, large-block monitor output, and NaN safety.
/// </summary>
public sealed class FullAuditRegressionTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(15);
        }
        return predicate();
    }

    // ── Fake blocking DeepFilterNet backend (P1-02 / P2-08) ──

    private sealed class BlockingDeepFilterBackend : IDeepFilterNativeBackend
    {
        private int _nextHandle = 100;
        public ManualResetEventSlim CreateGate { get; } = new(false);
        public int CreateCalls;
        public int FreeCalls;
        public bool ThrowOnProcess;

        public IntPtr Create(string modelPath, float attenLimDb)
        {
            Interlocked.Increment(ref CreateCalls);
            CreateGate.Wait(TimeSpan.FromSeconds(5));
            return (IntPtr)Interlocked.Increment(ref _nextHandle);
        }

        public void Free(IntPtr state) => Interlocked.Increment(ref FreeCalls);
        public int GetFrameLength(IntPtr state) => FrameSize;
        public void SetAttenLim(IntPtr state, float limDb) { }

        public unsafe float ProcessFrame(IntPtr state, float* input, float* output)
        {
            if (ThrowOnProcess) throw new InvalidOperationException("Simulated native failure");
            for (int i = 0; i < FrameSize; i++) output[i] = input[i];
            return 0f;
        }
    }

    // ── Exact 3-frame delaying fake denoiser for sample-index timeline proof (P1-03) ──

    private sealed class ExactDelayDenoiser : IAudioFrameDenoiser
    {
        private readonly Queue<float> _queue = new();
        private readonly int _delaySamples;
        private readonly float _wetGain;
        public bool ThrowNext { get; set; }
        public bool Available { get; private set; } = true;
        public bool SupportsNativeStrength => true;
        public int DelaySamples => _delaySamples;
        public int SessionGeneration { get; private set; }

        public ExactDelayDenoiser(int delaySamples = FrameSize * 3, float wetGain = 1.0f)
        {
            _delaySamples = delaySamples;
            _wetGain = wetGain;
        }

        public void ProcessFrame(float[] input, float[] output) => TryProcessFrame(input, output);

        public bool TryProcessFrame(float[] input, float[] output)
        {
            if (!Available)
            {
                IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                return false;
            }
            if (ThrowNext)
            {
                ThrowNext = false;
                Available = false;
                IAudioFrameDenoiser.SanitizeCopy(input, output, FrameSize);
                return false;
            }
            for (int i = 0; i < FrameSize; i++)
            {
                _queue.Enqueue(input[i]);
                output[i] = _queue.Count > _delaySamples ? _queue.Dequeue() * _wetGain : 0f;
            }
            return true;
        }

        public void Reset()
        {
            _queue.Clear();
            SessionGeneration++;
            Available = true;
        }

        public void Dispose() { }
    }

    // ── Fake MonitorOutput backend (P1-05 / P1-06) ──

    private sealed class FakeMonitorPlayer : IMonitorWavePlayer
    {
        public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
        public int LatencyMs { get; }
        public RenderDeviceInfo Device { get; }
        public bool Disposed { get; private set; }
        public IWaveProvider? BoundProvider { get; private set; }
        public bool StopWorkerExited { get; private set; }
        private Thread? _pumpThread;
        private volatile bool _stopPump;
        private readonly bool _pumpUnderrunsOnStart;
        private readonly ManualResetEventSlim? _underrunReached;
        private readonly int _underrunSignalRead;
        private readonly int _maxReads;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public FakeMonitorPlayer(
            RenderDeviceInfo device,
            int latencyMs,
            bool pumpUnderrunsOnStart = false,
            ManualResetEventSlim? underrunReached = null,
            int underrunSignalRead = 13,
            int maxReads = 40)
        {
            Device = device;
            LatencyMs = latencyMs;
            _pumpUnderrunsOnStart = pumpUnderrunsOnStart;
            _underrunReached = underrunReached;
            _underrunSignalRead = underrunSignalRead;
            _maxReads = maxReads;
        }

        public void Init(IWaveProvider provider) => BoundProvider = provider;
        public void Play()
        {
            PlaybackState = PlaybackState.Playing;
            if (_pumpUnderrunsOnStart && BoundProvider != null)
            {
                _pumpThread = new Thread(() =>
                {
                    var buf = new byte[480 * 2 * 4];
                    int reads = 0;
                    while (!_stopPump && reads < _maxReads)
                    {
                        BoundProvider.Read(buf, 0, buf.Length);
                        reads++;
                        if (reads == _underrunSignalRead) _underrunReached?.Set();
                        Thread.Sleep(5);
                    }
                    StopWorkerExited = true;
                })
                { IsBackground = true };
                _pumpThread.Start();
            }
        }
        public void Stop()
        {
            _stopPump = true;
            PlaybackState = PlaybackState.Stopped;
            if (_pumpThread != null)
            {
                bool joined = _pumpThread.Join(TimeSpan.FromSeconds(5));
                if (!joined) throw new TimeoutException("Playback pump thread did not exit during Stop()");
            }
        }
        public void SimulateUnexpectedStop(Exception? ex = null)
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(ex));
        }
        public void Dispose()
        {
            Disposed = true;
            Stop();
        }
    }

    private sealed class FakeMonitorResolver : IMonitorDeviceResolver
    {
        public Dictionary<string, RenderDeviceInfo> Devices { get; } = new();
        public RenderDeviceInfo? DefaultDevice { get; set; }
        public Func<RenderDeviceInfo, int, bool>? ShouldRejectLatency { get; set; }
        public Func<RenderDeviceInfo, int, IMonitorWavePlayer>? CustomPlayerFactory { get; set; }
        public List<(string DeviceId, int LatencyMs)> CreateAttempts { get; } = new();
        public FakeMonitorPlayer? LastCreatedPlayer { get; private set; }

        public RenderDeviceInfo? ResolveExplicit(string deviceId)
            => Devices.TryGetValue(deviceId, out var d) ? d : null;

        public RenderDeviceInfo? ResolveDefault() => DefaultDevice;

        public IMonitorWavePlayer CreatePlayer(RenderDeviceInfo device, int latencyMs)
        {
            CreateAttempts.Add((device.Id, latencyMs));
            if (ShouldRejectLatency?.Invoke(device, latencyMs) == true)
                throw new InvalidOperationException($"Driver rejected {latencyMs} ms");
            if (CustomPlayerFactory != null)
            {
                var custom = CustomPlayerFactory(device, latencyMs);
                LastCreatedPlayer = custom as FakeMonitorPlayer;
                return custom;
            }
            LastCreatedPlayer = new FakeMonitorPlayer(device, latencyMs);
            return LastCreatedPlayer;
        }
    }

    // ── Fake MicCaptureSession (P1-07 / P1-08) ──

    private sealed class FakeMicSession : IMicCaptureSession
    {
        private readonly ManualResetEventSlim? _stopGate;
        private readonly ManualResetEventSlim? _reachedCallback;
        private Thread? _worker;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event EventHandler<WasapiCapturePacket>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public FakeMicSession(ManualResetEventSlim? reachedCallback = null, ManualResetEventSlim? stopGate = null)
        {
            _reachedCallback = reachedCallback;
            _stopGate = stopGate;
        }

        public void StartRecording()
        {
            if (_stopGate == null) return;
            _worker = new Thread(() =>
            {
                _reachedCallback?.Set();
                _stopGate.Wait(TimeSpan.FromSeconds(5));
                RecordingStopped?.Invoke(this, new StoppedEventArgs(new InvalidOperationException("Simulated disconnect")));
            })
            { IsBackground = true };
            _worker.Start();
        }

        public void EmitPacket(float value = 0.25f)
        {
            var bytes = new byte[FrameSize * 2 * 4];
            var floats = new float[FrameSize * 2];
            Array.Fill(floats, value);
            Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
            DataAvailable?.Invoke(this, new WasapiCapturePacket(bytes, bytes.Length, WaveFormat, 0, 10_000_000, false, false));
        }

        public bool WorkerExited { get; private set; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        private int _disposeCount;

        public void StopRecording()
        {
            _stopGate?.Set();
            if (_worker != null)
            {
                bool exited = _worker.Join(TimeSpan.FromSeconds(5));
                if (!exited) throw new TimeoutException("FakeMicSession capture worker deadlocked!");
                WorkerExited = true;
            }
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            StopRecording();
        }
    }

    // ── P1-02: Non-blocking warmup & background hot rebuild ──

    [Fact]
    public async Task P1_02_WarmupAndHotRebuildNeverBlockAudioThreadOrReportFailure()
    {
        string tempModel = Path.GetTempFileName();
        try
        {
            var backend = new BlockingDeepFilterBackend();
            using var df = new DeepFilterNetFrameProcessor(backend, tempModel, asyncInit: true);
            using var processor = new MicrophoneFrameProcessor(df) { DenoiseEnabled = true, DenoiseWetMix = 0.75f };

            // While warming behind blocked gate: callbacks must NOT block and DenoiseHasFailed must stay false.
            Assert.True(processor.DenoiseInitializing);
            Assert.False(processor.DenoiseAvailable);
            Assert.False(processor.DenoiseHasFailed);

            var frame = Enumerable.Repeat(0.2f, FrameSize * 2).ToArray();
            var sw = Stopwatch.StartNew();
            var outWarming = processor.ProcessPacket(frame, frame.Length);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 100, $"Audio callback blocked during warmup: {sw.ElapsedMilliseconds} ms");
            Assert.Equal(FrameSize * 2, outWarming.Count);

            // Release warmup gate -> becomes Ready.
            backend.CreateGate.Set();
            Assert.True(await WaitUntilAsync(() => processor.DenoiseAvailable && !processor.DenoiseInitializing));

            // Process frames so denoiser is hot, then block CreateGate again and cycle 0% -> 75%.
            for (int i = 0; i < 4; i++) processor.ProcessPacket(frame, frame.Length);
            backend.CreateGate.Reset();
            processor.DenoiseWetMix = 0f;
            processor.ProcessPacket(frame, frame.Length);

            sw.Restart();
            processor.DenoiseWetMix = 0.75f;
            processor.ProcessPacket(frame, frame.Length);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 100, $"Hot 0%->75% rebuild blocked audio thread: {sw.ElapsedMilliseconds} ms");
            Assert.True(processor.DenoiseInitializing);
            Assert.False(processor.DenoiseHasFailed); // UI timer must NOT flip preference to false!

            backend.CreateGate.Set();
            Assert.True(await WaitUntilAsync(() => processor.DenoiseAvailable && !processor.DenoiseInitializing));
            Assert.True(backend.CreateCalls >= 2);
            Assert.True(backend.FreeCalls >= 1);

            // Simulate native ProcessFrame exception with NaN input -> must sanitize and mark HasFailed!
            backend.ThrowOnProcess = true;
            var nanFrame = Enumerable.Repeat(float.NaN, FrameSize * 2).ToArray();
            var safeOut = processor.ProcessPacket(nanFrame, nanFrame.Length);
            Assert.All(safeOut.Samples.Take(safeOut.Count), s => Assert.True(float.IsFinite(s)));
            Assert.True(processor.DenoiseHasFailed);
            Assert.False(processor.DenoiseAvailable);
        }
        finally
        {
            try { File.Delete(tempModel); } catch { }
        }
    }

    // ── P1-03: Timeline continuity across ON/OFF, 0%/pos, and exception bypass ──

    [Fact]
    public void P1_03_DenoiseTransitionsAndExceptionBypassKeepContinuousMonotonicTimeline()
    {
        // Use distinct wet gain (0.5x) vs dry (1.0x) so the 10 ms crossfade ramp slope is directly verified!
        const float wetGain = 0.5f;
        var denoiser = new ExactDelayDenoiser(FrameSize * 3, wetGain);
        using var processor = new MicrophoneFrameProcessor(denoiser)
        {
            DenoiseEnabled = true,
            DenoiseWetMix = 0.75f
        };

        var frame = new float[FrameSize * 2];
        var leftPerFrame = new float[30][];

        // Encode exact frame index as amplitude (f * 0.01f) for frames 1..30.
        // Toggle OFF at frame 10, back ON at frame 14 (3-frame warmup -> fade-in at frame 17),
        // 0% at frame 19, 75% at frame 23 (3-frame warmup -> fade-in at frame 26), throw at frame 27.
        for (int f = 1; f <= 30; f++)
        {
            if (f == 10) processor.DenoiseEnabled = false;
            else if (f == 14) processor.DenoiseEnabled = true;
            else if (f == 19) processor.DenoiseWetMix = 0f;
            else if (f == 23) processor.DenoiseWetMix = 0.75f;
            else if (f == 27) denoiser.ThrowNext = true;

            float tag = f * 0.01f;
            Array.Fill(frame, tag);
            var res = processor.ProcessPacket(frame, frame.Length);
            Assert.Equal(FrameSize * 2, res.Count);

            var left = new float[FrameSize];
            for (int i = 0; i < FrameSize; i++) left[i] = res.Samples[i * 2];
            leftPerFrame[f - 1] = left;
        }

        // First 3 frames are cold-start algorithmic delay (0).
        for (int f = 1; f <= 3; f++)
            Assert.All(leftPerFrame[f - 1], s => Assert.Equal(0f, s, 5));

        for (int f = 4; f <= 30; f++)
        {
            float expectedDry = (f - 3) * 0.01f;
            float expectedWet = expectedDry * wetGain;
            float[] s = leftPerFrame[f - 1];
            float maxStep = ((expectedDry - expectedWet) / FrameSize) * 1.5f + 1e-5f;

            if (f is 10 or 19)
            {
                // 10 ms smooth crossfade from wet (0.5x) -> dry (1.0x)
                Assert.InRange(s[0], expectedWet, expectedWet + maxStep * 2f);
                Assert.InRange(s[FrameSize / 2 - 1], (expectedWet + expectedDry) * 0.5f - 0.001f, (expectedWet + expectedDry) * 0.5f + 0.001f);
                Assert.InRange(s[FrameSize - 1], expectedDry - 0.0002f, expectedDry + 0.0002f);
                for (int i = 1; i < FrameSize; i++)
                {
                    Assert.True(s[i] >= s[i - 1] - 1e-6f, $"Fade-out not monotonic at frame {f} sample {i}");
                    Assert.True(s[i] - s[i - 1] <= maxStep, $"Fade-out step click at frame {f} sample {i}: {s[i] - s[i - 1]}");
                }
            }
            else if (f is 17 or 26)
            {
                // 10 ms smooth crossfade from dry (1.0x) -> wet (0.5x) after 3-frame fresh-session warmup
                Assert.InRange(s[0], expectedDry - maxStep * 2f, expectedDry);
                Assert.InRange(s[FrameSize / 2 - 1], (expectedWet + expectedDry) * 0.5f - 0.001f, (expectedWet + expectedDry) * 0.5f + 0.001f);
                Assert.InRange(s[FrameSize - 1], expectedWet - 0.0002f, expectedWet + 0.0002f);
                for (int i = 1; i < FrameSize; i++)
                {
                    Assert.True(s[i] <= s[i - 1] + 1e-6f, $"Fade-in not monotonic at frame {f} sample {i}");
                    Assert.True(s[i - 1] - s[i] <= maxStep, $"Fade-in step click at frame {f} sample {i}: {s[i - 1] - s[i]}");
                }
            }
            else if ((f >= 4 && f <= 9) || f == 18)
            {
                // Steady wet on exact delayed sample index
                Assert.All(s, v => Assert.InRange(v, expectedWet - 0.0002f, expectedWet + 0.0002f));
            }
            else
            {
                // Steady aligned dry (OFF, warmup, or post-exception bypass) — zero 30 ms timeline skip!
                Assert.All(s, v => Assert.InRange(v, expectedDry - 0.0002f, expectedDry + 0.0002f));
            }
        }
    }

    // ── P1-04 & P2-06 & P2-08: Atomic RingBuffer trim, smooth seam, large monitor read, NaN safety ──

    [Fact]
    public void P1_04_RingBufferWriteAndTrimIsAtomicStereoAlignedAcrossWrapAround()
    {
        var rb = new RingBuffer(1024);
        var warmup = Enumerable.Repeat(1f, 800).ToArray();
        rb.Write(warmup, 0, warmup.Length);
        var discard = new float[600];
        Assert.Equal(600, rb.Read(discard, 0, 600)); // advance _readPos/_writePos near wrap

        var burst = Enumerable.Range(0, 700).Select(i => (float)i).ToArray();
        int dropped = rb.WriteAndTrimToLatest(burst, 0, burst.Length, maxSamples: 400, keepSamples: 200, frameAlignment: 2);
        Assert.Equal(700, dropped); // 200 existing + 700 new = 900 -> keep 200 -> drop 700
        Assert.Equal(200, rb.Available);

        var read = new float[200];
        Assert.Equal(200, rb.Read(read, 0, 200));
        Assert.Equal(500f, read[0]);
        Assert.Equal(699f, read[^1]);
    }

    [Fact]
    public void P2_06_And_P2_08_LargeReadStillProducesMonitorAudioAndSanitizesNonFiniteSamples()
    {
        using var engine = new AudioMixEngine
        {
            MonitorEnabled = true,
            MonitorApp = true,
            AppGain = 1.0f,
            MicGain = 1.0f,
            MonitorGain = 1.0f
        };

        const int largeSamples = 5040; // > MaxSamplesPerRead (4096)
        var app = Enumerable.Repeat(0.25f, largeSamples).ToArray();
        app[10] = float.NaN;
        app[11] = float.PositiveInfinity;
        app[12] = float.NegativeInfinity;
        engine.FeedApp(app, app.Length);

        var outBytes = new byte[largeSamples * 4];
        int bytesRead = engine.Read(outBytes, 0, outBytes.Length);
        Assert.Equal(outBytes.Length, bytesRead);

        var outFloats = new float[largeSamples];
        Buffer.BlockCopy(outBytes, 0, outFloats, 0, outBytes.Length);
        Assert.All(outFloats, s => Assert.True(float.IsFinite(s)));

        // Monitor buffer MUST contain audio (not silently skipped because 5040 > 4096!)
        Assert.True(engine.MonitorBuffer.Available > 0, "Large Read(>4096) silently skipped monitor production");
        var monFloats = new float[engine.MonitorBuffer.Available];
        int got = engine.MonitorBuffer.Read(monFloats, 0, monFloats.Length);
        Assert.True(got > 0);
        Assert.All(monFloats, s => Assert.True(float.IsFinite(s)));
        Assert.Contains(monFloats, s => Math.Abs(s) > 0.1f);
    }

    // ── P1-05 & P1-06: MonitorOutput CABLE Input isolation, tiered latency fallback, recovery ──

    [Fact]
    public void P1_06_MonitorOutputHardBlocksVirtualCableOnExplicitAndDefaultPaths()
    {
        using var engine = new AudioMixEngine();
        var cable = new RenderDeviceInfo("cable-id", "CABLE Input (VB-Audio Virtual Cable)");
        var resolver = new FakeMonitorResolver { DefaultDevice = cable };
        resolver.Devices[cable.Id] = cable;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 20);
        monitor.Start(); // system default is CABLE Input -> MUST refuse!
        Assert.Equal(MonitorPlaybackState.Failed, monitor.State);
        Assert.Empty(resolver.CreateAttempts);

        // Explicit CABLE Input selection -> MUST refuse!
        monitor.TargetDeviceId = cable.Id;
        monitor.Start();
        Assert.Equal(MonitorPlaybackState.Failed, monitor.State);
        Assert.Empty(resolver.CreateAttempts);

        // Explicit offline physical device must NOT silently fall back to speakers/default!
        var speakers = new RenderDeviceInfo("spk-id", "Speakers (Realtek High Definition Audio)");
        resolver.DefaultDevice = speakers;
        monitor.TargetDeviceId = "offline-headset-id";
        monitor.Start();
        Assert.Equal(MonitorPlaybackState.Recovering, monitor.State);
        Assert.Empty(resolver.CreateAttempts);
    }

    [Fact]
    public async Task P1_05_MonitorOutputFallsBackLatencyTierAndRecoversOnUnexpectedStopAndDefaultChange()
    {
        using var engine = new AudioMixEngine();
        var headphones = new RenderDeviceInfo("hp-1", "Headphones (USB DAC)");
        var speakers = new RenderDeviceInfo("spk-2", "Speakers (Realtek)");
        var resolver = new FakeMonitorResolver
        {
            DefaultDevice = headphones,
            ShouldRejectLatency = (_, ms) => ms == 15 // Reject 15 ms -> must auto-escalate to 30 ms!
        };
        resolver.Devices[headphones.Id] = headphones;
        resolver.Devices[speakers.Id] = speakers;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 30);
        monitor.Start();

        Assert.Equal(MonitorPlaybackState.Playing, monitor.State);
        Assert.Equal(30, monitor.ActiveLatencyMs);
        Assert.Equal(headphones.Id, monitor.ActiveDeviceId);
        Assert.Equal(new[] { ("hp-1", 15), ("hp-1", 30) }, resolver.CreateAttempts);

        // Simulate unexpected PlaybackStopped mid-stream -> must auto-recover (escalated to 50 ms on error).
        resolver.LastCreatedPlayer!.SimulateUnexpectedStop(new InvalidOperationException("Device reset"));
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Playing && monitor.ActiveLatencyMs == 50));

        // Change Windows default render device -> EnsureStarted must detect default change and switch!
        resolver.DefaultDevice = speakers;
        monitor.EnsureStarted();
        Assert.Equal(MonitorPlaybackState.Playing, monitor.State);
        Assert.Equal(speakers.Id, monitor.ActiveDeviceId);
    }

    // ── P1-07 & P1-08: MicCapturer deadlock freedom, init-failure retry & first-packet discontinuity ──

    [Fact]
    public async Task P1_07_MicCapturerStopDoesNotDeadlockWithConcurrentRecordingStopped()
    {
        var reached = new ManualResetEventSlim(false);
        var gate = new ManualResetEventSlim(false);
        FakeMicSession? created = null;
        using var capturer = new MicCapturer(_ =>
        {
            created = new FakeMicSession(reached, gate);
            return created;
        }, reconnectDelayMs: 50, maxReconnectAttempts: 2);
        capturer.Start("mic-1");
        Assert.True(await WaitUntilAsync(() => reached.IsSet));

        // Stop() while capture worker is about to invoke RecordingStopped must exit the thread cleanly with zero deadlock.
        await Task.Run(() => capturer.Stop()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(created);
        Assert.True(created!.WorkerExited, "Worker thread did not actually exit!");
        Assert.Equal(1, created.DisposeCount);
    }

    [Fact]
    public async Task P1_08_MicCapturerRetriesInitFailuresMarksFirstPacketDiscontinuityAndReportsExhaustion()
    {
        int attempts = 0;
        FakeMicSession? liveSession = null;
        using var capturer = new MicCapturer(_ =>
        {
            int n = Interlocked.Increment(ref attempts);
            if (n < 3) throw new InvalidOperationException("Device still booting");
            liveSession = new FakeMicSession();
            return liveSession;
        }, reconnectDelayMs: 25, maxReconnectAttempts: 5);

        var packets = new List<MicrophoneCapturePacket>();
        capturer.SamplesAvailable += (_, p) => packets.Add(p);
        capturer.Start("mic-boot");

        Assert.True(await WaitUntilAsync(() => liveSession != null && capturer.IsAlive));
        Assert.Equal(3, attempts);

        liveSession!.EmitPacket(0.3f);
        liveSession.EmitPacket(0.3f);
        Assert.Equal(2, packets.Count);
        Assert.True(packets[0].HasDiscontinuity, "First packet after stream start/reconnect must carry discontinuity");
        Assert.False(packets[1].HasDiscontinuity);

        // Verify exhausted retries raise CaptureFailed so UI does not stay silently Running.
        string? failedMsg = null;
        using var alwaysFailing = new MicCapturer(_ => throw new InvalidOperationException("Unplugged"),
            reconnectDelayMs: 15, maxReconnectAttempts: 2);
        alwaysFailing.CaptureFailed += (_, msg) => failedMsg = msg;
        alwaysFailing.Start("mic-missing");
        Assert.True(await WaitUntilAsync(() => failedMsg != null));
    }

    // ── P1-10, P2-03, P2-04: AEC late reference deduplication, stereo dry preservation, batched recovery ──

    private sealed class RecordingAec : IStreamingAudioEchoCanceller
    {
        public bool Available => true;
        public int ReferenceChannels { get; private set; }
        public int Resets { get; private set; }
        public List<float> RenderTags { get; } = new();
        public int CaptureCount { get; private set; }
        public void Configure(int channels) => ReferenceChannels = channels;
        public void ProcessRenderFrame(float[] reference, int channels) => RenderTags.Add(reference[0]);
        public void ProcessCaptureFrame(float[] microphone, float[] output)
        {
            CaptureCount++;
            Array.Fill(output, 0.99f); // distinct wet marker so any spurious wet leak is immediately caught!
        }
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
        {
            ProcessRenderFrame(reference, channels);
            ProcessCaptureFrame(microphone, output);
        }
        public void Reset() => Resets++;
        public void Dispose() { }
    }

    private sealed class ScriptedReference : IAecReferenceProvider
    {
        private readonly Queue<float> _frames = new();
        public int ChannelCount => 2;
        public int Generation { get; set; } = 1;
        public int MaxFramesPerRead => 32;
        public void Push(params float[] tags) { foreach (var t in tags) _frames.Enqueue(t); }
        public bool TryReadFrame(float[] interleaved, int frameSize)
        {
            if (!_frames.TryDequeue(out float tag)) return false;
            Array.Fill(interleaved, tag, 0, frameSize * 2);
            return true;
        }
    }

    [Fact]
    public void P1_10_LateReferenceBeyondGraceDeductsSyntheticSilenceInsteadOfDoubleFeedingAec()
    {
        var aec = new RecordingAec();
        var reference = new ScriptedReference();
        using var processor = new MicrophoneFrameProcessor(new ExactDelayDenoiser(0), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var mic = Enumerable.Repeat(0.1f, FrameSize * 2).ToArray();

        // Frame 1: real render 0.10
        reference.Push(0.10f);
        processor.ProcessPacket(mic, mic.Length);

        // Frames 2..5: render stalls for 4 frames (2 grace + 2 synthetic silent frames fed to AEC3)
        for (int i = 0; i < 4; i++) processor.ProcessPacket(mic, mic.Length);
        Assert.Equal(new[] { 0.10f, 0f, 0f }, aec.RenderTags);

        // Frame 6: all 5 late+current render frames arrive together: [0.20, 0.30, 0.40, 0.50, 0.60].
        // The 2 oldest frames whose slots were already filled with synthetic silence must be deducted!
        reference.Push(0.20f, 0.30f, 0.40f, 0.50f, 0.60f);
        processor.ProcessPacket(mic, mic.Length);

        Assert.Equal(6, aec.CaptureCount);
        Assert.Equal(6, aec.RenderTags.Count);
        Assert.Equal(new[] { 0.10f, 0f, 0f, 0.40f, 0.50f, 0.60f }, aec.RenderTags);
    }

    [Fact]
    public void P2_03_BothEffectsOffPreservesStereoAndNeverMixesWetAecOnGenerationReset()
    {
        var aec = new RecordingAec();
        var reference = new ScriptedReference();
        using var processor = new MicrophoneFrameProcessor(new ExactDelayDenoiser(0), aec)
        {
            EchoCancellationEnabled = false,
            DenoiseEnabled = false,
            ReferenceProvider = reference
        };

        // Out-of-phase stereo (L = +0.5, R = -0.5): mono downmix would cancel to 0!
        var stereo = new float[FrameSize * 2];
        for (int i = 0; i < FrameSize; i++)
        {
            stereo[i * 2] = 0.5f;
            stereo[i * 2 + 1] = -0.5f;
        }

        // Run normally AND across a reference generation change while AEC is OFF.
        for (int f = 0; f < 5; f++)
        {
            if (f == 2) reference.Generation++;
            reference.Push(0.1f);
            var outPkt = processor.ProcessPacket(stereo, stereo.Length);
            Assert.Equal(FrameSize * 2, outPkt.Count);
            for (int i = 0; i < FrameSize; i++)
            {
                Assert.Equal(0.5f, outPkt.Samples[i * 2], 5);
                Assert.Equal(-0.5f, outPkt.Samples[i * 2 + 1], 5);
            }
        }
        // Background AEC adaptation still ran!
        Assert.Equal(5, aec.CaptureCount);
    }

    [Fact]
    public void P2_04_Batched20msPacketsRecoverIn200msAndMicDiscontinuityStormCoalescesAecResets()
    {
        var aec = new RecordingAec();
        var reference = new ScriptedReference();
        using var processor = new MicrophoneFrameProcessor(new ExactDelayDenoiser(0), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = reference
        };

        var packet20ms = new float[FrameSize * 4]; // 2 frames (20 ms)
        Array.Fill(packet20ms, 0.1f);

        // Trigger burst of 2 discontinuities to enter AecReferenceRecoveryGate.
        reference.Generation = 1; reference.Push(0.1f, 0.1f); processor.ProcessPacket(packet20ms, packet20ms.Length);
        reference.Generation = 2; reference.Push(0.1f, 0.1f); processor.ProcessPacket(packet20ms, packet20ms.Length);
        reference.Generation = 3; reference.Push(0.1f, 0.1f); processor.ProcessPacket(packet20ms, packet20ms.Length);
        Assert.Equal("Recovering", processor.EchoCancellationStatus);

        int resetsBefore = aec.Resets;
        // 10 packets of 20 ms (= 20 frames = 200 ms) must satisfy 20-frame recovery instead of needing 400 ms!
        for (int p = 0; p < 10; p++)
        {
            reference.Push(0.1f, 0.1f);
            processor.ProcessPacket(packet20ms, packet20ms.Length);
        }
        Assert.Equal(resetsBefore + 1, aec.Resets);
        Assert.NotEqual("Recovering", processor.EchoCancellationStatus);

        // Rapid consecutive mic discontinuity flags must coalesce native AEC resets instead of hammering Reset() every packet!
        int resetsBeforeStorm = aec.Resets;
        for (int i = 0; i < 20; i++)
        {
            reference.Push(0.1f, 0.1f);
            processor.ProcessPacket(packet20ms, packet20ms.Length, hasDiscontinuity: true);
        }
        Assert.Equal(resetsBeforeStorm + 1, aec.Resets);
    }

    [Fact]
    public async Task P2_05_SystemRenderReferenceManagerSetEnabledToggleIsRaceSafe()
    {
        using var manager = new SystemRenderReferenceManager(automaticCapture: false);
        var primary = new RenderReferenceChannel("primary", "Primary", channelCount: 2);
        var aggregate = new RenderReferenceChannel("aggregate", "Aggregate", channelCount: 2);
        manager.ReferenceDeviceId = "primary";
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        manager.SetEndpointChannelsForTest(new[] { primary });
        manager.SetAggregateChannelForTest(aggregate);

        using var startBarrier = new Barrier(3);
        int stop = 0;
        Exception? readerError = null;
        Exception? writerError = null;

        var toggler = Task.Factory.StartNew(() =>
        {
            try
            {
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                for (int i = 0; i < 120; i++)
                {
                    manager.SetEnabled((i & 1) == 0);
                    if (i % 5 == 0) manager.AllowAggregateFallback = (i % 10) == 0;
                    if (i % 7 == 0) manager.ReferenceDeviceId = (i % 14) == 0 ? "primary" : "";
                    if ((i & 7) == 0) Thread.Yield();
                }
            }
            finally
            {
                Volatile.Write(ref stop, 1);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var writer = Task.Factory.StartNew(() =>
        {
            try
            {
                var pSamples = Enumerable.Repeat(0.15f, FrameSize * 2).ToArray();
                var aSamples = Enumerable.Repeat(0.25f, FrameSize * 2).ToArray();
                var scratch = new float[FrameSize * 2];
                ulong seq = 0;
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                while (Volatile.Read(ref stop) == 0)
                {
                    primary.WriteInterleaved(pSamples, pSamples.Length, 2);
                    manager.WriteAggregatePacket(aggregate, scratch,
                        new LoopbackCapturePacket(aSamples, aSamples.Length, seq * (ulong)FrameSize,
                            10_000_000UL + seq * 100_000UL, false, false, false));
                    seq++;
                    Thread.Yield();
                }
            }
            catch (Exception ex) { writerError = ex; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var reader = Task.Factory.StartNew(() =>
        {
            try
            {
                var readBuf = new float[FrameSize * 2];
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                while (Volatile.Read(ref stop) == 0)
                {
                    int ch = manager.ChannelCount;
                    Assert.True(ch is 0 or 2, $"Unexpected ChannelCount under concurrent toggle: {ch}");
                    _ = manager.Generation;
                    _ = manager.TryReadFrame(readBuf, FrameSize);
                    _ = manager.TryGetLastPacketTiming(out _);
                    Thread.Yield();
                }
            }
            catch (Exception ex) { readerError = ex; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(toggler, writer, reader).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(writerError);
        Assert.Null(readerError);

        manager.ReferenceDeviceId = "primary";
        manager.SetEnabled(true);
        Assert.Equal(2, manager.ChannelCount);
    }

    // ── Re-audit P0/P1/P2 strict regression tests ──

    [Fact]
    public void P0_MainViewModel_StaStartupSmokeTest_DefaultAndNonDefaultSettingsDoNotCrashOrSave()
    {
        string temp1 = Path.Combine(Path.GetTempPath(), $"vp-smoke-1-{Guid.NewGuid():N}.json");
        string temp2 = Path.Combine(Path.GetTempPath(), $"vp-smoke-2-{Guid.NewGuid():N}.json");
        try
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    // 1) Default fresh settings (MonitorGain = 1.0f != backing field 0f) with isolated temp path
                    var fresh = new VoicePipe.Core.AppSettings { DenoiseEngineVersion = 2, StoragePath = temp1 };
                    var vm1 = new VoicePipe.ViewModels.MainViewModel(fresh, startBackgroundServices: false);
                    Assert.Equal(1.0f, vm1.MonitorGain);
                    Assert.False(vm1.IsRunning);
                    vm1.Cleanup();

                    // 2) Saved non-default settings (AllowAggregateAecReference = true, MonitorGain = 1.5f)
                    var custom = new VoicePipe.Core.AppSettings
                    {
                        DenoiseEngineVersion = 2,
                        AllowAggregateAecReference = true,
                        MonitorGain = 1.5f,
                        DenoiseStrength = 0.80f,
                        MicPassthrough = true,
                        StoragePath = temp2
                    };
                    var vm2 = new VoicePipe.ViewModels.MainViewModel(custom, startBackgroundServices: false);
                    Assert.True(vm2.AllowAggregateAecReference);
                    Assert.Equal(1.5f, vm2.MonitorGain);
                    vm2.Cleanup();
                }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA MainViewModel smoke test hung!");
            Assert.Null(failure);

            // Neither startup nor Cleanup without user edits may write settings to disk.
            Assert.False(File.Exists(temp1), "Default MainViewModel startup unexpectedly wrote settings to disk.");
            Assert.False(File.Exists(temp2), "Custom MainViewModel startup unexpectedly wrote settings to disk.");
        }
        finally
        {
            foreach (string p in new[] { temp1, temp1 + ".bak", temp2, temp2 + ".bak" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    [Fact]
    public async Task P1_Reaudit_MonitorOutputDeviceSwitchDuringPlaybackThreadUnderrunNeverDeadlocks()
    {
        using var engine = new AudioMixEngine { VbCableActive = true, MonitorEnabled = true };
        var outBytes = new byte[480 * 2 * 4];
        // Feed 1 healthy block first so Player 1 observes a healthy read, then hits >=12 consecutive underruns.
        engine.Read(outBytes, 0, outBytes.Length);

        var secondUnderrunReached = new ManualResetEventSlim(false);
        var dev1 = new RenderDeviceInfo("hp-1", "Headphones A");
        var dev2 = new RenderDeviceInfo("hp-2", "Headphones B");
        FakeMonitorPlayer? firstPlayer = null;
        FakeMonitorPlayer? secondPlayer = null;
        var resolver = new FakeMonitorResolver
        {
            DefaultDevice = dev1,
            CustomPlayerFactory = (dev, ms) =>
            {
                if (dev.Id == dev1.Id && firstPlayer == null)
                {
                    firstPlayer = new FakeMonitorPlayer(dev, ms, pumpUnderrunsOnStart: true, underrunSignalRead: 13, maxReads: 60);
                    return firstPlayer;
                }
                if (dev.Id == dev1.Id && secondPlayer == null)
                {
                    // Seed 1 healthy block for the escalated 30 ms session so it also hits >=12 underruns.
                    engine.Read(outBytes, 0, outBytes.Length);
                    secondPlayer = new FakeMonitorPlayer(dev, ms, pumpUnderrunsOnStart: true,
                        underrunReached: secondUnderrunReached, underrunSignalRead: 13, maxReads: 60);
                    return secondPlayer;
                }
                return new FakeMonitorPlayer(dev, ms);
            }
        };
        resolver.Devices[dev1.Id] = dev1;
        resolver.Devices[dev2.Id] = dev2;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 25);
        monitor.Start();
        Assert.Equal(15, monitor.ActiveLatencyMs);

        // 1) >=12 consecutive underruns on the 15 ms session must escalate to 30 ms without deadlocking Player 1!
        Assert.True(await WaitUntilAsync(() => monitor.ActiveLatencyMs == 30 && firstPlayer!.StopWorkerExited),
            "12 consecutive underruns did not escalate latency from 15 ms to 30 ms.");

        // 2) Wait until the 30 ms session hits its 12th underrun (triggering concurrent escalation to 50 ms),
        //    then concurrently switch device -> zero deadlock and clean worker exit!
        Assert.True(await WaitUntilAsync(() => secondUnderrunReached.IsSet));
        monitor.TargetDeviceId = dev2.Id;
        Assert.True(await WaitUntilAsync(() => monitor.ActiveDeviceId == dev2.Id && monitor.State == MonitorPlaybackState.Playing));
        Assert.True(secondPlayer!.StopWorkerExited, "Escalated monitor playback thread did not exit cleanly on switch");
    }

    [Fact]
    public async Task P1_Reaudit_MicCapturerStaleRetryCannotOverrideStopOrNewDevice()
    {
        var requestedIds = new List<string>();
        using var capturer = new MicCapturer(id =>
        {
            lock (requestedIds) requestedIds.Add(id);
            if (id == "old-mic") throw new InvalidOperationException("Old mic offline");
            return new FakeMicSession();
        }, reconnectDelayMs: 60, maxReconnectAttempts: 5);

        capturer.Start("old-mic");
        Assert.True(await WaitUntilAsync(() => { lock (requestedIds) return requestedIds.Contains("old-mic"); }));

        // Switch to new-mic BEFORE old-mic's 60 ms retry fires -> old retry must NOT overwrite new-mic!
        capturer.Start("new-mic");
        Assert.True(await WaitUntilAsync(() => capturer.CurrentDeviceId == "new-mic" && capturer.IsAlive));
        await Task.Delay(150);
        Assert.Equal("new-mic", capturer.CurrentDeviceId);
        Assert.True(capturer.IsAlive);

        // Stop() must prevent any further retries.
        capturer.Stop();
        Assert.False(capturer.IsAlive);
        await Task.Delay(120);
        Assert.False(capturer.IsAlive);
    }

    [Fact]
    public void P1_Reaudit_CommittedTimelineDoesNotJump30msDuringWarmupToggle()
    {
        string tempModel = Path.GetTempFileName();
        try
        {
            var backend = new BlockingDeepFilterBackend();
            using var df = new DeepFilterNetFrameProcessor(backend, tempModel, asyncInit: true);
            using var processor = new MicrophoneFrameProcessor(df) { DenoiseEnabled = true, DenoiseWetMix = 0.75f };

            var frame = new float[FrameSize * 2];
            var outputs = new List<float>();
            // Process 6 frames while DF3 is still Warming (aligned dry timeline committed at 30 ms!),
            // then turn DenoiseEnabled OFF at frame 7 -> must NOT skip frames 4..6!
            for (int f = 1; f <= 10; f++)
            {
                if (f == 7) processor.DenoiseEnabled = false;
                Array.Fill(frame, f * 0.05f);
                var res = processor.ProcessPacket(frame, frame.Length);
                outputs.Add(res.Samples[FrameSize]);
            }
            for (int idx = 3; idx < outputs.Count; idx++)
            {
                float expected = (idx - 2) * 0.05f;
                Assert.InRange(outputs[idx], expected - 0.001f, expected + 0.001f);
            }
        }
        finally
        {
            try { File.Delete(tempModel); } catch { }
        }
    }

    [Fact]
    public void P2_Reaudit_BadAppNanDoesNotWipeValidMicAndAppSettingsBackupSurvivesCorruptPrimary()
    {
        // 1) App NaN at index i must NOT wipe valid Mic audio at index i!
        using var engine = new AudioMixEngine { AppGain = 1.0f, MicGain = 1.0f };
        var app = Enumerable.Repeat(float.NaN, 480 * 2).ToArray();
        var mic = Enumerable.Repeat(0.3f, 480 * 2).ToArray();
        engine.FeedApp(app, app.Length);
        engine.FeedMic(mic, mic.Length, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        var outBytes = new byte[480 * 2 * 4];
        engine.Read(outBytes, 0, outBytes.Length);
        var outFloats = new float[480 * 2];
        Buffer.BlockCopy(outBytes, 0, outFloats, 0, outBytes.Length);
        Assert.All(outFloats, s => Assert.InRange(s, 0.29f, 0.31f));

        // 2) AppSettings rejects JSON "null" and does NOT overwrite good .bak with corrupt primary on Save!
        string primary = Path.Combine(Path.GetTempPath(), $"vp-settings-{Guid.NewGuid():N}.json");
        string backup = primary + ".bak";
        try
        {
            var good = new VoicePipe.Core.AppSettings { AppGain = 1.25f, DenoiseStrength = 0.6f, DenoiseEngineVersion = 2 };
            good.Save(primary);
            good.AppGain = 1.35f;
            good.Save(primary); // creates valid .bak (AppGain=1.25f)
            Assert.True(File.Exists(backup));

            // Corrupt primary with JSON null -> Load recovers .bak!
            File.WriteAllText(primary, "null");
            var recovered = VoicePipe.Core.AppSettings.Load(primary);
            Assert.Equal(1.25f, recovered.AppGain, 3);

            // Saving recovered settings must NOT overwrite .bak with "null"!
            recovered.Save(primary);
            string bakText = File.ReadAllText(backup);
            Assert.NotEqual("null", bakText.Trim());
            Assert.Contains("1.25", bakText);
            // Corrupt primary with wrong field type -> Load recovers .bak AND Save must NOT overwrite .bak!
            File.WriteAllText(primary, "{ \"AppGain\": \"not-a-number\" }");
            var recoveredTypeErr = VoicePipe.Core.AppSettings.Load(primary);
            Assert.Equal(1.25f, recoveredTypeErr.AppGain, 3);
            recoveredTypeErr.Save(primary);
            string bakAfterTypeErr = File.ReadAllText(backup);
            Assert.DoesNotContain("not-a-number", bakAfterTypeErr);
            Assert.Contains("1.25", bakAfterTypeErr);
        }
        finally
        {
            try { File.Delete(primary); } catch { }
            try { File.Delete(backup); } catch { }
        }
    }

    [Fact]
    public async Task P1_Final_AudioLifecycleGateBeginCloseCancelsWaitersAndRunsCleanupExactlyOnce()
    {
        // 1) Idle synchronous cleanup
        var idleGate = new AudioLifecycleGate();
        int idleCleanup = 0;
        Assert.True(idleGate.BeginClose(() => Interlocked.Increment(ref idleCleanup)));
        Assert.Equal(1, idleCleanup);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => idleGate.WaitAsync());

        // 2) Active holder + multiple queued waiters
        var gate = new AudioLifecycleGate();
        await gate.WaitAsync(); // active holder

        var waiter1 = gate.WaitAsync();
        var waiter2 = gate.WaitAsync();
        Assert.False(waiter1.IsCompleted);
        Assert.False(waiter2.IsCompleted);

        int cleanupRuns = 0;
        bool ranSync = gate.BeginClose(() => Interlocked.Increment(ref cleanupRuns));
        Assert.False(ranSync);
        Assert.Equal(0, cleanupRuns);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter1);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter2);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gate.WaitAsync());

        gate.Release();
        Assert.Equal(1, cleanupRuns);
        gate.Dispose();
        Assert.Equal(1, cleanupRuns);
    }

    [Fact]
    public async Task P1_Final_MicCapturerFirstPacketConcurrentWithStopNeverDeadlocks()
    {
        var firstPacketEntered = new ManualResetEventSlim(false);
        var allowCallbackFinish = new ManualResetEventSlim(false);
        FakeMicSession? live = null;
        using var capturer = new MicCapturer(_ =>
        {
            live = new FakeMicSession();
            return live;
        }, reconnectDelayMs: 50, maxReconnectAttempts: 2);

        capturer.SamplesAvailable += (_, _) =>
        {
            firstPacketEntered.Set();
            allowCallbackFinish.Wait(TimeSpan.FromSeconds(5));
        };
        capturer.Start("mic-first-pkt");
        Assert.True(await WaitUntilAsync(() => live != null && capturer.IsAlive));

        // Emit FIRST packet on a capture thread, pause inside SamplesAvailable, and call Stop() concurrently!
        var captureThread = Task.Run(() => live!.EmitPacket(0.4f));
        Assert.True(await WaitUntilAsync(() => firstPacketEntered.IsSet));

        var stopTask = Task.Run(() => capturer.Stop());
        await Task.Delay(30); // let Stop() enter lock(_sync) -> Revoke()
        allowCallbackFinish.Set();

        await Task.WhenAll(captureThread, stopTask).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(capturer.IsAlive);
    }

    [Fact]
    public void P1_Final_LateReferenceTimestampComparesAgainstCurrentMicPacketQpc()
    {
        var aec = new RecordingAec();
        var timedRef = new TimedScriptedReference();
        using var processor = new MicrophoneFrameProcessor(new ExactDelayDenoiser(0), aec)
        {
            EchoCancellationEnabled = true,
            ReferenceProvider = timedRef
        };

        var mic = Enumerable.Repeat(0.1f, FrameSize * 2).ToArray();
        const ulong t0 = 10_000_000UL;
        const ulong frameHns = 100_000UL; // 10 ms

        // Frame 0: render arrives at t0.
        timedRef.Push(0.10f, t0);
        processor.ProcessPacket(mic, mic.Length, devicePosition: 0, qpcPosition100Ns: t0, timestampReliable: true);

        // Frames 1..3: 3 frames stall (2 grace + 1 synthetic silent frame injected at frame 3).
        for (int f = 1; f <= 3; f++)
            processor.ProcessPacket(mic, mic.Length, devicePosition: (ulong)(f * FrameSize), qpcPosition100Ns: t0 + (ulong)f * frameHns, timestampReliable: true);
        Assert.Equal(new[] { 0.10f, 0f }, aec.RenderTags);

        // Frame 4 (current mic QPC = t0 + 40 ms; previous mic frame was t0 + 30 ms):
        // Place late historical frame at t0 + 20 ms -> 20 ms behind current mic (deducted!),
        // whereas buggy comparison against previous mic (t0 + 30 ms) would see only 10 ms <= 15 ms and KEEP it!
        timedRef.Push(0.20f, t0 + 2 * frameHns); // 20 ms behind current mic -> MUST be deducted!
        timedRef.Push(0.50f, t0 + 4 * frameHns); // live current -> MUST be kept!
        processor.ProcessPacket(mic, mic.Length, devicePosition: 4 * FrameSize, qpcPosition100Ns: t0 + 4 * frameHns, timestampReliable: true);

        Assert.Equal(new[] { 0.10f, 0f, 0.50f }, aec.RenderTags);
    }

    private sealed class TimedScriptedReference : IAecReferenceProvider
    {
        private readonly Queue<(float Tag, ulong Qpc)> _frames = new();
        private AudioPacketTiming _lastTiming;
        public int ChannelCount => 2;
        public int Generation => 1;
        public int MaxFramesPerRead => 32;
        public void Push(float tag, ulong qpc) => _frames.Enqueue((tag, qpc));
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
    public void P1_Final_VirtualCableClassifierAndAppRouteMaskAndOverflowSafeBounds()
    {
        // 1) Driver PnP metadata detects renamed VB-Cable even when friendlyName is customized or mentions CABLE Output;
        //    display-name keys (,2 / ,6) alone do NOT count as driver identity, and real Windows endpoints without driver
        //    identity fail closed on BOTH MonitorOutput and VirtualMicWriter!
        Assert.True(EndpointMetadataReader.IsDriverIdentityPropertyKey("{a8b865dd-2e3d-4094-ad97-e593a70c75d6},8"));
        Assert.True(EndpointMetadataReader.IsDriverIdentityPropertyKey("{83da6326-97a6-4088-9453-a1923f573b29},3"));
        Assert.False(EndpointMetadataReader.IsDriverIdentityPropertyKey("{a45c254e-df1c-4efd-8020-67d146a850e0},2"));
        Assert.False(EndpointMetadataReader.IsDriverIdentityPropertyKey("{b3f8fa53-0004-438e-9003-51a46e139bfc},6"));
        Assert.False(EndpointMetadataReader.IsDriverIdentityPropertyKey("{a45c254e-df1c-4efd-8020-67d146a850e0},24"));

        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("ROOT\\VBAudioVACWDM\\0000 vbaudio_cable64_win10.sys CABLE Output"));
        Assert.True(VirtualMicWriter.IsExactVbCableWriterMetadata("ROOT\\VBAudioVACWDM\\0000 vbaudio_cable64_win10.sys"));
        Assert.False(VirtualMicWriter.IsExactVbCableWriterMetadata("VB-Audio VoiceMeeter Input"));
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("VB-Audio VoiceMeeter Input"));
        Assert.True(VirtualMicWriter.IsVirtualCableRenderMetadata("Service=VBAudioVACMME"));
        Assert.False(VirtualMicWriter.IsVirtualCableRenderMetadata("HDAUDIO\\FUNC_01 Realtek High Definition Audio"));
        // Fail-closed for unreadable real Windows endpoint GUID on BOTH Monitor (blocked) AND Writer (rejected despite fake name!)
        string fakeGuidEndpoint = "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}";
        Assert.True(VirtualMicWriter.IsVirtualCableRenderDevice("My Renamed Device", fakeGuidEndpoint, failClosedOnUnreadableMetadata: true));
        Assert.False(VirtualMicWriter.IsVerifiedCableInputRenderEndpoint("CABLE Input (VB-Audio Virtual Cable)", fakeGuidEndpoint));

        // 2) AudioMixEngine SetAppRouteActive(false) masks App audio immediately & checks integer-overflow bounds
        using var engine = new AudioMixEngine { AppGain = 1.0f, MicGain = 1.0f };
        engine.FeedApp(Enumerable.Repeat(0.4f, 480 * 2).ToArray(), 480 * 2);
        engine.SetAppRouteActive(false);
        var buf = new byte[480 * 2 * 4];
        engine.Read(buf, 0, buf.Length);
        var floats = new float[480 * 2];
        Buffer.BlockCopy(buf, 0, floats, 0, buf.Length);
        Assert.All(floats, s => Assert.Equal(0f, s));

        // Overflow-safe bounds check (int.MaxValue + 1 must throw ArgumentOutOfRangeException, never corrupt memory or mutate drift state)
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Read(buf, int.MaxValue, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.ReadMonitorSamples(new float[16], int.MaxValue, 4));
        var rb = new RingBuffer(64);
        Assert.Throws<ArgumentOutOfRangeException>(() => rb.Read(new float[16], int.MaxValue, 4, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RingBuffer(0));
    }

    [Fact]
    public async Task P1_Final_MonitorTargetSwitchResetsExhaustedOldRouteBudgetEvenIfRecoveryRunsFirst()
    {
        using var engine = new AudioMixEngine();
        var badDev = new RenderDeviceInfo("bad-hp", "Flaky Headphones");
        var goodDev1 = new RenderDeviceInfo("good-hp-1", "Healthy Headphones 1");
        var goodDev2 = new RenderDeviceInfo("good-hp-2", "Healthy Headphones 2");
        int bad50MsFailures = 0;
        int good1Calls = 0;
        int good2Calls = 0;
        var fifthBadFailure = new ManualResetEventSlim(false);

        var resolver = new FakeMonitorResolver
        {
            DefaultDevice = badDev,
            ShouldRejectLatency = (dev, ms) =>
            {
                if (dev.Id == badDev.Id)
                {
                    if (ms == 50 && Interlocked.Increment(ref bad50MsFailures) == 5)
                        fifthBadFailure.Set();
                    return true; // always fails -> exhausts 5 retries
                }
                if (dev.Id == goodDev1.Id)
                {
                    // Reject ALL 3 tiers on attempt #1 so goodDev1 MUST schedule a fresh recovery retry
                    // (which would immediately fail if old route's _recoveryAttempts==5 was not reset!),
                    // then fail 15 ms once on retry #1 and succeed at 30 ms.
                    int n = Interlocked.Increment(ref good1Calls);
                    return n <= 3 || (n == 4 && ms == 15);
                }
                if (dev.Id == goodDev2.Id)
                {
                    int n = Interlocked.Increment(ref good2Calls);
                    return n <= 3 || (n == 4 && ms == 15);
                }
                return false;
            }
        };
        resolver.Devices[badDev.Id] = badDev;
        resolver.Devices[goodDev1.Id] = goodDev1;
        resolver.Devices[goodDev2.Id] = goodDev2;

        using var monitor = new MonitorOutput(engine, resolver, recoveryDelayMs: 30);
        monitor.TargetDeviceId = badDev.Id;
        monitor.Start();

        // 1) Race mid-recovery when badDev has already spent 5 recovery attempts and Retry #5 is armed!
        Assert.True(await WaitUntilAsync(() => fifthBadFailure.IsSet));
        monitor.TargetDeviceId = goodDev1.Id;
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Playing && monitor.ActiveDeviceId == goodDev1.Id),
            "Target switch during armed final recovery failed to reset exhausted retry budget.");
        Assert.Equal(30, monitor.ActiveLatencyMs);

        // 2) Switch back to badDev until fully Failed, then switch to goodDev2 (which also requires 1 recovery retry).
        monitor.TargetDeviceId = badDev.Id;
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Failed));

        monitor.TargetDeviceId = goodDev2.Id;
        Assert.True(await WaitUntilAsync(() => monitor.State == MonitorPlaybackState.Playing && monitor.ActiveDeviceId == goodDev2.Id),
            "Target switch from Failed state failed to reset exhausted retry budget.");
        Assert.Equal(30, monitor.ActiveLatencyMs);
    }

    [Fact]
    public void P2_Reaudit_SpeexFallbackOffRestoresStereoAndRingBufferAtomicEpochRejectsStaleWrite()
    {
        // 1) RingBuffer atomic WriteAndTrimIfEpoch rejects writes after Clear()
        var rb = new RingBuffer(256);
        int epochBefore = rb.Epoch;
        rb.Clear();
        int res = rb.WriteAndTrimIfEpoch(epochBefore, new float[20], 0, 20, 100, 50, 2);
        Assert.Equal(-1, res);
        Assert.Equal(0, rb.Available);

        // 2) Non-streaming (Speex-style) AEC toggling ON -> OFF restores exact L/R stereo dry
        var legacyAec = new LegacyRecordingAec();
        var reference = new ScriptedReference();
        using var processor = new MicrophoneFrameProcessor(new ExactDelayDenoiser(0), legacyAec)
        {
            EchoCancellationEnabled = true,
            DenoiseEnabled = false,
            ReferenceProvider = reference
        };
        var stereo = new float[FrameSize * 2];
        for (int i = 0; i < FrameSize; i++) { stereo[i * 2] = 0.5f; stereo[i * 2 + 1] = -0.5f; }

        reference.Push(0.1f);
        processor.ProcessPacket(stereo, stereo.Length); // AEC ON

        processor.EchoCancellationEnabled = false;
        reference.Push(0.1f);
        var dryOut = processor.ProcessPacket(stereo, stereo.Length); // AEC OFF -> exact stereo restored!
        Assert.Equal(0.5f, dryOut.Samples[0], 5);
        Assert.Equal(-0.5f, dryOut.Samples[1], 5);
    }

    private sealed class LegacyRecordingAec : IAudioFrameEchoCanceller
    {
        public bool Available => true;
        public int ReferenceChannels { get; private set; }
        public void Configure(int channels) => ReferenceChannels = channels;
        public void ProcessFrame(float[] microphone, float[] reference, int channels, float[] output)
            => Array.Fill(output, 0.88f);
        public void Reset() { }
        public void Dispose() { }
    }

    // ── Block D P1/P2 regression tests: UpdateService invalid proxy resilience & AppSettings normalization/concurrency ──

    [Fact]
    public void P1_BlockD_UpdateServiceApplyProxySettings_HandlesInvalidUrisGracefullyWithoutThrowing()
    {
        var service = new VoicePipe.Services.UpdateService();
        const string validGithubRelease = "https://github.com/Yamada-Ryo4/VoicePipe/releases/download/v1.2.58/VoicePipeSetup.exe";

        // Malformed HTTP / SOCKS5 / URL-prefix proxy addresses must NEVER throw UriFormatException.
        string[][] invalidCases =
        {
            new[] { "http", "127.0.0.1:abc" },
            new[] { "http", "127.0.0.1:99999" },
            new[] { "http", "http://:7890" },
            new[] { "http", "not a valid host:xyz" },
            new[] { "socks5", "127.0.0.1:badport" },
            new[] { "socks5", "socks5://:1080" },
            new[] { "urlprefix", "http://insecure.example" },
            new[] { "urlprefix", "not-a-valid-uri" },
            new[] { "", "" },
        };

        foreach (var pair in invalidCases)
        {
            var ex = Record.Exception(() => service.ApplyProxySettings(pair[0], pair[1]));
            Assert.Null(ex);
            Assert.True(service.TryPrepareDownloadUri(validGithubRelease, out var directUri));
            Assert.Equal(new Uri(validGithubRelease), directUri);
        }

        // Valid HTTPS URL-prefix route still transforms GitHub URLs as expected.
        service.ApplyProxySettings("urlprefix", "https://ghproxy.example");
        Assert.True(service.TryPrepareDownloadUri(validGithubRelease, out var proxiedUri));
        Assert.Equal($"https://ghproxy.example/{validGithubRelease}", proxiedUri.AbsoluteUri);

        // Switching back to valid HTTP/SOCKS5/none succeeds without error.
        service.ApplyProxySettings("http", "127.0.0.1:7890");
        service.ApplyProxySettings("socks5", "127.0.0.1:1080");
        service.ApplyProxySettings("none", "");
    }

    [Fact]
    public async Task P1_BlockD_AppSettings_NormalizesNullOrInvalidLanguageProxyAndNoiseGateAndSavesConcurrently()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vp-appsettings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // 1) JSON with null Language, null strings, invalid ProxyMode, and negative NoiseGateThreshold
            string nullFieldsFile = Path.Combine(dir, "null-fields.json");
            File.WriteAllText(nullFieldsFile, """
                {
                  "Language": null,
                  "LastAppProcessName": null,
                  "LastMicDeviceId": null,
                  "AecReferenceDeviceId": null,
                  "MonitorDeviceId": null,
                  "ProxyMode": null,
                  "ProxyHttpAddr": null,
                  "ProxySocksAddr": null,
                  "ProxyUrlPrefix": null,
                  "NoiseGateThreshold": -0.5,
                  "DenoiseEngineVersion": 2
                }
                """);
            var loadedNull = VoicePipe.Core.AppSettings.Load(nullFieldsFile);
            Assert.Equal("zh-CN", loadedNull.Language);
            Assert.Equal("", loadedNull.LastAppProcessName);
            Assert.Equal("", loadedNull.LastMicDeviceId);
            Assert.Equal("", loadedNull.AecReferenceDeviceId);
            Assert.Equal("", loadedNull.MonitorDeviceId);
            Assert.Equal("none", loadedNull.ProxyMode);
            Assert.Equal("", loadedNull.ProxyHttpAddr);
            Assert.Equal("", loadedNull.ProxySocksAddr);
            Assert.Equal("", loadedNull.ProxyUrlPrefix);
            Assert.Equal(0.02f, loadedNull.NoiseGateThreshold, 4);

            // 2) Unknown language falls back to zh-CN; valid language with wrong casing is canonicalized.
            string badLangFile = Path.Combine(dir, "bad-lang.json");
            File.WriteAllText(badLangFile, "{ \"Language\": \"fr-FR\", \"ProxyMode\": \"ftp\", \"DenoiseEngineVersion\": 2 }");
            var loadedBadLang = VoicePipe.Core.AppSettings.Load(badLangFile);
            Assert.Equal("zh-CN", loadedBadLang.Language);
            Assert.Equal("none", loadedBadLang.ProxyMode);

            string caseLangFile = Path.Combine(dir, "case-lang.json");
            File.WriteAllText(caseLangFile, "{ \"Language\": \"en-us\", \"ProxyMode\": \"SOCKS5\", \"DenoiseEngineVersion\": 2 }");
            var loadedCaseLang = VoicePipe.Core.AppSettings.Load(caseLangFile);
            Assert.Equal("en-US", loadedCaseLang.Language);
            Assert.Equal("socks5", loadedCaseLang.ProxyMode);

            // 3) Concurrent Save() from multiple dedicated threads on the same file must never throw, lose validity, or corrupt .bak.
            string concurrentPath = Path.Combine(dir, "concurrent.json");
            var shared = new VoicePipe.Core.AppSettings { DenoiseEngineVersion = 2, Language = "en-US" };
            using var barrier = new Barrier(8);
            var tasks = Enumerable.Range(0, 8).Select(worker => Task.Factory.StartNew(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                for (int i = 0; i < 15; i++)
                {
                    shared.AppGain = 0.5f + ((worker * 15 + i) % 10) * 0.1f;
                    shared.Save(concurrentPath);
                    var snapshot = VoicePipe.Core.AppSettings.Load(concurrentPath);
                    Assert.Equal("en-US", snapshot.Language);
                    Assert.InRange(snapshot.AppGain, 0.49f, 1.51f);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(File.Exists(concurrentPath));
            Assert.True(File.Exists(concurrentPath + ".bak"));
            var finalLoaded = VoicePipe.Core.AppSettings.Load(concurrentPath);
            var backupLoaded = VoicePipe.Core.AppSettings.Load(concurrentPath + ".bak");
            Assert.Equal("en-US", finalLoaded.Language);
            Assert.Equal("en-US", backupLoaded.Language);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
