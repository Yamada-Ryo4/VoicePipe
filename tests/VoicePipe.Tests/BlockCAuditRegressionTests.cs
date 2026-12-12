using System.IO;
using VoicePipe.Audio;
using VoicePipe.Core;
using VoicePipe.ViewModels;
using Xunit;

namespace VoicePipe.Tests;

/// <summary>
/// Regression tests for all Block C P1/P2 audit fixes:
/// - PipelineManager _loopbackCache concurrent StopAppOnly / AEC toggle / Dispose safety (P1-4)
/// - MainViewModel active mixed target process exit never auto-switching to random unrelated app (P1-1)
/// - MainViewModel SessionCaptureFailed _modeRequestEpoch race vs concurrent StartPipeline (P1-5)
/// - MainViewModel disconnected active mic offline placeholder & non-stacking language switch (P2-13/P2-14)
/// - TimestampedWasapiCapture _dataReady disposal strictly after IAudioClient (P2-10)
/// - SystemRenderReferenceManager UnsupportedFormat preservation, >=30s stale recovery reset,
///   off-capture-thread aggregate stop dispatch, and SwitchAppFallbackPid generation/source clear (P1-11/P2-8)
/// - LoopbackCapturer IsAlive & retry semantics (P2-9)
/// </summary>
public sealed class BlockCAuditRegressionTests
{
    private const int FrameSize = MicrophoneFrameProcessor.FrameSize;

    private static void RunOnStaThread(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA test thread timed out.");
        if (failure != null)
            throw new Xunit.Sdk.XunitException($"STA test failed: {failure}");
    }

    private static void RunOnStaThreadAsync(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body().GetAwaiter().GetResult(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA async test thread timed out.");
        if (failure != null)
            throw new Xunit.Sdk.XunitException($"STA async test failed: {failure}");
    }

    [Fact]
    public void P1_04_LoopbackCache_ConcurrentStopAppOnlyAecToggleAndDisposeNeverThrows()
    {
        using var pipeline = new PipelineManager();
        var capturers = Enumerable.Range(1, 16)
            .Select(i => (Pid: 1000 + i, Cap: new LoopbackCapturer()))
            .ToArray();
        try
        {
            foreach (var (pid, cap) in capturers)
                pipeline.SeedLoopbackCacheForTest(pid, cap);

            using var ready = new CountdownEvent(4);
            using var startGate = new ManualResetEventSlim(false);
            using var mutatorDone = new ManualResetEventSlim(false);
            int stop = 0;
            Exception? mutatorError = null;
            Exception? stopAppError = null;
            Exception? aecError = null;
            Exception? disposeError = null;

            var mutator = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    startGate.Wait();
                    for (int round = 0; round < 300; round++)
                    {
                        int pid = 1001 + (round % 16);
                        pipeline.TryRemoveLoopbackCacheForTest(pid);
                        pipeline.SeedLoopbackCacheForTest(pid, capturers[round % 16].Cap);
                        if ((round & 7) == 0) Thread.Yield();
                    }
                }
                catch (Exception ex) { mutatorError = ex; }
                finally
                {
                    Volatile.Write(ref stop, 1);
                    mutatorDone.Set();
                }
            }) { IsBackground = true, Name = "P1_04_Mutator" };

            var stopAppWorker = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    startGate.Wait();
                    int iter = 0;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        pipeline.StopAppOnly();
                        if ((++iter & 7) == 0) Thread.Yield();
                    }
                }
                catch (Exception ex) { stopAppError = ex; }
            }) { IsBackground = true, Name = "P1_04_StopApp" };

            var aecWorker = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    startGate.Wait();
                    bool toggle = false;
                    int iter = 0;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        toggle = !toggle;
                        pipeline.EchoCancellationEnabled = toggle;
                        if ((++iter & 7) == 0) Thread.Yield();
                    }
                }
                catch (Exception ex) { aecError = ex; }
            }) { IsBackground = true, Name = "P1_04_Aec" };

            var disposeWorker = new Thread(() =>
            {
                try
                {
                    ready.Signal();
                    startGate.Wait();
                    mutatorDone.Wait(TimeSpan.FromSeconds(5));
                    pipeline.Dispose();
                }
                catch (Exception ex) { disposeError = ex; }
            }) { IsBackground = true, Name = "P1_04_Dispose" };

            mutator.Start();
            stopAppWorker.Start();
            aecWorker.Start();
            disposeWorker.Start();

            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)), "Worker threads failed to become ready.");
            startGate.Set();

            Assert.True(mutator.Join(TimeSpan.FromSeconds(10)), "Mutator thread timed out.");
            Assert.True(stopAppWorker.Join(TimeSpan.FromSeconds(10)), "StopAppOnly thread timed out.");
            Assert.True(aecWorker.Join(TimeSpan.FromSeconds(10)), "AEC toggle thread timed out.");
            Assert.True(disposeWorker.Join(TimeSpan.FromSeconds(10)), "Dispose thread timed out.");

            Assert.Null(mutatorError);
            Assert.Null(stopAppError);
            Assert.Null(aecError);
            Assert.Null(disposeError);
        }
        finally
        {
            foreach (var (_, cap) in capturers)
                try { cap.Dispose(); } catch { }
        }
    }

    [Fact]
    public void P1_01_MainViewModel_ActiveMixedProcessExit_NeverAutoSwitchesToRandomProcess()
    {
        string tempSettings = Path.Combine(Path.GetTempPath(), $"vp-p1-01-{Guid.NewGuid():N}.json");
        try
        {
            RunOnStaThreadAsync(async () =>
            {
                var settings = new AppSettings
                {
                    DenoiseEngineVersion = 2,
                    MicPassthrough = false,
                    StoragePath = tempSettings
                };
                var vm = new MainViewModel(settings, startBackgroundServices: false);
                try
                {
                    var procs = new List<ProcessInfo>
                    {
                        new(101, "GameApp", null),
                        new(202, "PrivateBrowser", null),
                        new(303, "VoiceChat", null)
                    };
                    var mics = new List<MicInfo> { new("mic-1", "USB Mic") };
                    var renders = new List<RenderDeviceInfo> { new("spk-1", "Realtek Speakers") };

                    vm.ApplyRefreshResults(procs, mics, cableAvail: true, renders);
                    vm.SelectedProcess = vm.Processes.First(p => p.Pid == 101);
                    vm.SetPipelineModeForTest(MainViewModel.PipelineUiMode.Mixing);
                    Assert.True(vm.IsRunning);

                    // Target process 101 exits; only unrelated apps remain.
                    var afterExit = new List<ProcessInfo>
                    {
                        new(202, "PrivateBrowser", null),
                        new(303, "VoiceChat", null)
                    };
                    vm.ApplyRefreshResults(afterExit, mics, cableAvail: true, renders);

                    // Immediately after refresh, SelectedProcess must NEVER auto-switch to PrivateBrowser or VoiceChat!
                    Assert.Null(vm.SelectedProcess);

                    // Wait for async StopPipelineCommand to finish stopping cleanly.
                    var deadline = Environment.TickCount64 + 3000;
                    while (vm.IsRunning && Environment.TickCount64 < deadline)
                        await Task.Delay(15);

                    Assert.False(vm.IsRunning);
                    Assert.Null(vm.SelectedProcess);
                }
                finally
                {
                    vm.Cleanup();
                }
            });
        }
        finally
        {
            foreach (string p in new[] { tempSettings, tempSettings + ".bak" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    [Fact]
    public void P1_05_MainViewModel_SessionCaptureFailed_DoesNotOverwriteOrAdvanceNewerStartEpoch()
    {
        string tempSettings = Path.Combine(Path.GetTempPath(), $"vp-p1-05-{Guid.NewGuid():N}.json");
        try
        {
            RunOnStaThreadAsync(async () =>
            {
                var settings = new AppSettings { DenoiseEngineVersion = 2, StoragePath = tempSettings };
                var vm = new MainViewModel(settings, startBackgroundServices: false);
                try
                {
                    // 1) Concurrent user StartPipeline bumps _modeRequestEpoch while SessionCaptureFailed awaits _gate.
                    vm.SetPipelineModeForTest(MainViewModel.PipelineUiMode.Mixing);
                    vm.StatusText = "Running: NewApp + Mic";

                    var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var holdTask = vm.Pipeline.HoldGateForTestAsync(gateEntered, releaseGate.Task);
                    await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

                    int epochBeforeFailure = vm.ModeRequestEpochForTest;
                    using var fakeWriter = new VirtualMicWriter();
                    var failTask = vm.HandleSessionCaptureFailedAsync(fakeWriter, failedWriterGen: 0, "Old writer failed");

                    // Simulate newer user StartPipeline incrementing _modeRequestEpoch while failure handler is waiting.
                    vm.BumpModeRequestEpochForTest();
                    int expectedUserEpoch = vm.ModeRequestEpochForTest;
                    Assert.Equal(epochBeforeFailure + 1, expectedUserEpoch);

                    releaseGate.SetResult();
                    await Task.WhenAll(holdTask, failTask).WaitAsync(TimeSpan.FromSeconds(5));

                    // Failure handler must NOT clobber newer user Start's mode/status OR advance epoch past it!
                    Assert.Equal(MainViewModel.PipelineUiMode.Mixing, vm.CurrentPipelineModeForTest);
                    Assert.True(vm.IsRunning);
                    Assert.Equal("Running: NewApp + Mic", vm.StatusText);
                    Assert.Equal(expectedUserEpoch, vm.ModeRequestEpochForTest);

                    // 2) Uncontested failure (no newer user request): updates UI cleanly without advancing epoch.
                    using var fakeWriter2 = new VirtualMicWriter();
                    int currentWriterGen = 1; // StopIfSourceMatchesAsync incremented _writerGeneration once above
                    await vm.HandleSessionCaptureFailedAsync(fakeWriter2, failedWriterGen: currentWriterGen, "Writer stopped");
                    Assert.Equal(MainViewModel.PipelineUiMode.Idle, vm.CurrentPipelineModeForTest);
                    Assert.False(vm.IsRunning);
                    Assert.Contains("Writer stopped", vm.StatusText);
                    Assert.Equal(expectedUserEpoch, vm.ModeRequestEpochForTest);
                }
                finally
                {
                    vm.Cleanup();
                }
            });
        }
        finally
        {
            foreach (string p in new[] { tempSettings, tempSettings + ".bak" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    [Fact]
    public void P2_13_14_MainViewModel_OfflineMicPlaceholderAndAecFilterAndNoSuffixStacking()
    {
        string tempSettings = Path.Combine(Path.GetTempPath(), $"vp-p2-13-{Guid.NewGuid():N}.json");
        try
        {
            RunOnStaThread(() =>
            {
                var settings = new AppSettings
                {
                    DenoiseEngineVersion = 2,
                    MonitorDeviceId = "saved-hp",
                    AecReferenceDeviceId = "saved-spk",
                    StoragePath = tempSettings
                };
                var vm = new MainViewModel(settings, startBackgroundServices: false);
                try
                {
                    var procs = new List<ProcessInfo>();
                    var micsOnline = new List<MicInfo>
                    {
                        new("usb-mic", "HyperX Mic"),
                        new("cam-mic", "Webcam Mic")
                    };
                    var renders = new List<RenderDeviceInfo>
                    {
                        new("real-spk", "Realtek Speakers"),
                        new("vm-virt", "VoiceMeeter Input"),
                        new("ngenuity", "NGENUITY Virtual")
                    };

                    vm.ApplyRefreshResults(procs, micsOnline, cableAvail: true, renders);
                    vm.SelectedMic = vm.MicDevices.First(m => m.Id == "usb-mic");
                    vm.SetPipelineModeForTest(MainViewModel.PipelineUiMode.Mixing);

                    // AEC reference list must exclude virtual endpoints that SystemRenderReferenceManager rejects.
                    Assert.Contains(vm.AecReferenceDevices, d => d.Id == "real-spk");
                    Assert.DoesNotContain(vm.AecReferenceDevices, d => d.Id == "vm-virt");
                    Assert.DoesNotContain(vm.AecReferenceDevices, d => d.Id == "ngenuity");

                    // Simulate USB mic disconnecting for multiple 2s refresh ticks while Mixing is active.
                    var micsDropped = new List<MicInfo> { new("cam-mic", "Webcam Mic") };
                    vm.ApplyRefreshResults(procs, micsDropped, cableAvail: true, renders);
                    vm.ApplyRefreshResults(procs, micsDropped, cableAvail: true, renders);
                    vm.OnLanguageChanged();
                    vm.ApplyRefreshResults(procs, micsDropped, cableAvail: true, renders);

                    // SelectedMic must remain the USB mic (never hijacked to Webcam Mic) with non-stacking suffix!
                    string offlineSuffix = System.Windows.Application.Current?.TryFindResource("StrDeviceOfflineSuffix") as string ?? " (Offline)";
                    string savedFallback = System.Windows.Application.Current?.TryFindResource("StrSavedDeviceFallback") as string ?? "Saved device";
                    Assert.NotNull(vm.SelectedMic);
                    Assert.Equal("usb-mic", vm.SelectedMic!.Id);
                    Assert.Equal("HyperX Mic" + offlineSuffix, vm.SelectedMic.Name);

                    // Offline saved monitor/AEC placeholders must also never stack "(Offline)" across refreshes.
                    var savedMon = vm.MonitorDevices.First(d => d.Id == "saved-hp");
                    Assert.Equal(savedFallback + offlineSuffix, savedMon.Name);

                    // USB mic comes back online -> original name restored cleanly.
                    vm.ApplyRefreshResults(procs, micsOnline, cableAvail: true, renders);
                    Assert.Equal("usb-mic", vm.SelectedMic.Id);
                    Assert.Equal("HyperX Mic", vm.SelectedMic.Name);
                }
                finally
                {
                    vm.Cleanup();
                }
            });
        }
        finally
        {
            foreach (string p in new[] { tempSettings, tempSettings + ".bak" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    [Fact]
    public void P2_10_TimestampedWasapiCapture_DisposesEventHandleStrictlyAfterAudioClient()
    {
        var order = new List<string>();
        TimestampedWasapiCapture.ReleaseNativeResourcesInOrder(
            stopKeepalive: () => order.Add("keepalive"),
            disposeCts: () => order.Add("cts"),
            disposeCaptureClient: () => order.Add("captureClient"),
            disposeAudioClient: () =>
            {
                order.Add("audioClient");
                throw new InvalidOperationException("Simulated COM failure during IAudioClient.Dispose");
            },
            disposeEventHandle: () => order.Add("eventHandle"));

        Assert.Equal(new[] { "keepalive", "cts", "captureClient", "audioClient", "eventHandle" }, order);
        Assert.True(order.IndexOf("audioClient") < order.IndexOf("eventHandle"));
    }

    [Fact]
    public void P2_08_SystemRenderReferenceManager_PreservesUnsupportedFormatAndResetsStaleFailuresAfter30s()
    {
        using var manager = new SystemRenderReferenceManager(automaticCapture: false);
        manager.ReferenceDeviceId = "surround-51";
        manager.SetEnabled(true);

        // 1) Repeated NotSupportedException (e.g. 5.1/7.1 endpoint) must stay "UnsupportedFormat",
        //    never clobber to "Failed" or permanently exhaust the >=5 retry budget.
        for (int i = 0; i < 8; i++)
            manager.RecordEndpointStartFailureForTest(new NotSupportedException("5.1 surround unsupported"));

        Assert.Equal("UnsupportedFormat", manager.CurrentSourceStatus);
        Assert.True(manager.EndpointFailureCountForTest < 5, "UnsupportedFormat must keep a slow re-probe budget.");

        // Switching device resets UnsupportedFormat cleanly.
        manager.ReferenceDeviceId = "stereo-hp";
        Assert.NotEqual("UnsupportedFormat", manager.CurrentSourceStatus);
        Assert.Equal(0, manager.EndpointFailureCountForTest);

        // 2) Stale unhealthy capture teardown resets failure count only after >=30s of healthy packet delivery.
        var freshChannel = new RenderReferenceChannel("stereo-hp", "Stereo", channelCount: 2);
        Assert.False(manager.SimulateStaleCaptureTeardownForTest(freshChannel, startedTick: 1000, nowTick: 50_000, initialFailures: 4));

        freshChannel.WriteInterleaved(new float[FrameSize * 2], FrameSize * 2, 2);
        Assert.False(manager.SimulateStaleCaptureTeardownForTest(freshChannel, startedTick: 1000, nowTick: 20_000, initialFailures: 4));
        Assert.True(manager.SimulateStaleCaptureTeardownForTest(freshChannel, startedTick: 1000, nowTick: 35_000, initialFailures: 4));
    }

    [Fact]
    public async Task P2_08_SystemRenderReferenceManager_AggregateFailureDispatchesStopOffCaptureThread()
    {
        var capturer = new ThreadRecordingAggregateCapturer();
        using var manager = new SystemRenderReferenceManager(automaticCapture: false, () => capturer);
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        await capturer.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        int failureThreadId = 0;
        var captureThread = new Thread(() =>
        {
            failureThreadId = Environment.CurrentManagedThreadId;
            capturer.RaiseFailure();
        })
        { IsBackground = true };
        captureThread.Start();
        Assert.True(captureThread.Join(TimeSpan.FromSeconds(3)));

        int stopThreadId = await capturer.StopThreadId.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotEqual(0, failureThreadId);
        Assert.NotEqual(failureThreadId, stopThreadId);
    }

    [Fact]
    public void P2_08_SystemRenderReferenceManager_SwitchAppFallbackPid_ClearsCurrentSourceAndBumpsGeneration()
    {
        using var manager = new SystemRenderReferenceManager(automaticCapture: false);
        manager.AllowAggregateFallback = true;
        manager.SetEnabled(true);
        manager.SwitchAppFallbackPid(100);

        var samples = Enumerable.Repeat(0.25f, FrameSize * 2).ToArray();
        var scratch = new float[FrameSize * 2];
        var pkt = new LoopbackCapturePacket(samples, samples.Length, 0, 10_000_000UL, false, false, false);
        manager.FeedAppReference(100, scratch, pkt);

        var readBuf = new float[FrameSize * 2];
        Assert.True(manager.TryReadFrame(readBuf, FrameSize));
        Assert.True(manager.TryGetLastPacketTiming(out _));
        int genBefore = manager.Generation;

        manager.SwitchAppFallbackPid(200);
        Assert.True(manager.Generation > genBefore);
        Assert.False(manager.TryGetLastPacketTiming(out _));
    }

    [Fact]
    public void P2_09_LoopbackCapturer_IsAliveReflectsActiveStreamingNotUnstartedOrDisposed()
    {
        var cap = new LoopbackCapturer();
        Assert.False(cap.IsAlive);
        cap.Dispose();
        Assert.False(cap.IsAlive);
    }

    [Fact]
    public void ClosedComboBox_BlocksMouseWheelSelectionAndForwardsToParent()
    {
        RunOnStaThread(() =>
        {
            var container = new System.Windows.Controls.Grid();
            int forwardedDelta = 0;
            container.AddHandler(System.Windows.UIElement.MouseWheelEvent,
                new System.Windows.Input.MouseWheelEventHandler((_, e) => forwardedDelta = e.Delta));

            var combo = new System.Windows.Controls.ComboBox();
            var textBlock = new System.Windows.Controls.TextBlock();
            var run = new System.Windows.Documents.Run("Item A");
            textBlock.Inlines.Add(run);
            combo.Items.Add(textBlock);
            combo.Items.Add("Item B");
            combo.SelectedIndex = 0;
            container.Children.Add(combo);
            container.AddHandler(System.Windows.UIElement.PreviewMouseWheelEvent,
                new System.Windows.Input.MouseWheelEventHandler(VoicePipe.UI.MainWindow.OnWindowPreviewMouseWheel));

            // 1) Closed ComboBox: wheel over ComboBox (or nested ContentElement Run) is blocked and forwarded to parent.
            var closedArgs = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, -120)
            {
                RoutedEvent = System.Windows.UIElement.PreviewMouseWheelEvent
            };
            run.RaiseEvent(closedArgs);
            Assert.True(closedArgs.Handled);
            Assert.Equal(-120, forwardedDelta);
            Assert.Equal(0, combo.SelectedIndex);

            // 2) Non-ComboBox child: wheel is left untouched by the closed-ComboBox guard.
            forwardedDelta = 0;
            var outside = new System.Windows.Controls.TextBlock { Text = "Outside" };
            container.Children.Add(outside);
            var outsideArgs = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, -120)
            {
                RoutedEvent = System.Windows.UIElement.PreviewMouseWheelEvent
            };
            outside.RaiseEvent(outsideArgs);
            Assert.False(outsideArgs.Handled);
            Assert.Equal(0, forwardedDelta);
        });
    }

    [Fact]
    public void StoppedPipeline_DoesNotRunStandaloneMonitorWhenMonitorEnabledIsOn()
    {
        string tempSettings = Path.Combine(Path.GetTempPath(), $"vp-stop-mon-{Guid.NewGuid():N}.json");
        try
        {
            RunOnStaThreadAsync(async () =>
            {
                var settings = new AppSettings
                {
                    DenoiseEngineVersion = 2,
                    MonitorEnabled = true,
                    MicPassthrough = false,
                    StoragePath = tempSettings
                };
                var vm = new MainViewModel(settings, startBackgroundServices: false);
                try
                {
                    var procs = new List<ProcessInfo> { new(100, "QQ", null) };
                    var mics = new List<MicInfo> { new("mic-1", "Test Mic") };
                    var renders = new List<RenderDeviceInfo> { new("hp-1", "Headset") };

                    // Cold start with MonitorEnabled=true and no active mixing stays Idle (no hidden background audio).
                    vm.ApplyRefreshResults(procs, mics, cableAvail: true, renders);
                    Assert.Equal(MainViewModel.PipelineUiMode.Idle, vm.CurrentPipelineModeForTest);
                    Assert.False(vm.IsRunning);

                    // Toggling MonitorEnabled while Idle persists preference without entering StandaloneMonitor.
                    vm.MonitorEnabled = false;
                    vm.MonitorEnabled = true;
                    Assert.Equal(MainViewModel.PipelineUiMode.Idle, vm.CurrentPipelineModeForTest);

                    // Explicit StopAsync clears VbCableActive & output peak even when MonitorEnabled is true.
                    await vm.Pipeline.StopAsync();
                    Assert.False(vm.Pipeline.IsVbCableActiveForTest);
                    Assert.Equal(0f, vm.Pipeline.LastMicOutputPeak);
                }
                finally
                {
                    vm.Cleanup();
                }
            });
        }
        finally
        {
            foreach (string p in new[] { tempSettings, tempSettings + ".bak" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private sealed class ThreadRecordingAggregateCapturer : IAggregateCapturer
    {
        public event EventHandler<LoopbackCapturePacket>? SamplesAvailable;
        public event EventHandler<string>? CaptureFailed;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> StopThreadId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(int targetPid)
        {
            Started.TrySetResult();
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopThreadId.TrySetResult(Environment.CurrentManagedThreadId);
            return Task.CompletedTask;
        }

        public void RaiseFailure() => CaptureFailed?.Invoke(this, "simulated failure");
        public void Dispose() { _ = SamplesAvailable; }
    }
}
