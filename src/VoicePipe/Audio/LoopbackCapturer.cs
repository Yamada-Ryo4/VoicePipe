using System.ComponentModel;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace VoicePipe.Audio;

/// <summary>Windows Process Loopback 包含或排除目标进程树的捕获模式。</summary>
public enum ProcessLoopbackCaptureMode
{
    IncludeTargetProcessTree = 0,
    ExcludeTargetProcessTree = 1
}

/// <summary>一包 WASAPI Process Loopback 数据及其原生时序状态。</summary>
public readonly record struct LoopbackCapturePacket(
    float[] Samples,
    int Count,
    ulong DevicePosition,
    ulong QpcPosition100Ns,
    bool IsSilent,
    bool HasDiscontinuity,
    bool HasTimestampError)
{
    public bool TimestampReliable => !HasTimestampError && QpcPosition100Ns != 0;
}

/// <summary>为异步捕获启动提供无锁单占位，防止同一目标被并发启动两次。</summary>
internal sealed class CaptureStartGate
{
    private int _claimed;
    internal bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    internal void Release() => Volatile.Write(ref _claimed, 0);
}

/// <summary>跟踪真正连续的捕获失败；成功 Start 不清零，只有交付 packet 才表示恢复。</summary>
internal sealed class CaptureRetryTracker
{
    private readonly int _maxRetries;
    private int _consecutiveFailures;

    internal CaptureRetryTracker(int maxRetries) => _maxRetries = maxRetries;
    internal int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);
    internal bool CanRetry => ConsecutiveFailures < _maxRetries;
    internal int RecordFailure() => Interlocked.Increment(ref _consecutiveFailures);
    internal void RecordPacketDelivered() => Volatile.Write(ref _consecutiveFailures, 0);
}

/// <summary>
/// 使用 WASAPI Per-Process Loopback 实现真正的进程级音频隔离捕获。
///
/// 实现原理：
/// 1. 通过 Windows 10 Build 19041+ 的 AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
///    激活 IAudioClient，获取特定 PID 的音频流。
/// 2. Include 模式只捕获目标进程树；Exclude 模式捕获目标进程树之外的系统 render 流。
/// 3. 原始扬声器输出不受影响。
///
/// 容错机制：
/// CaptureLoop 被包裹在重试循环中（CaptureLoopWithRetry），
/// 当 WASAPI 抛出瞬态 COMException（如 E_UNEXPECTED）时自动重试，
/// 指数退避（1s→2s→4s→5s 上限），最多重试 10 次。
/// 成功捕获数据后重置重试计数器。
/// </summary>
public class LoopbackCapturer : IAggregateCapturer, IDisposable
{
    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _startupCompletion;
    private int _disposed;
    private volatile bool _isStreaming;
    private volatile bool _selfStopRequested;
    private const int StartupTimeoutMilliseconds = 10_000;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ProcessLoopbackCaptureMode CaptureMode { get; }

    public LoopbackCapturer(ProcessLoopbackCaptureMode captureMode = ProcessLoopbackCaptureMode.IncludeTargetProcessTree)
    {
        CaptureMode = captureMode;
    }

    // 重试配置
    private const int MaxRetries = 10;
    private const int MaxBackoffSeconds = 5;

    // 连续失败计数只在成功交付音频 packet 后清零；仅仅 AudioClient.Start 成功不算恢复。
    private readonly CaptureRetryTracker _retryTracker = new(MaxRetries);

    // ★ 暂停标志：非活跃 PID 的 capturer 设为 true，
    // 捕获循环仍排空 WASAPI 缓冲（防止缓冲满报错），但跳过内存拷贝和事件触发，
    // 避免停止后 / 多源切换后旧 capturer 在后台空转浪费 CPU + GC。
    private volatile bool _paused;
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    public event EventHandler<LoopbackCapturePacket>? SamplesAvailable;

    // ★ 复用的样本缓冲区，避免每个 WASAPI packet 都 new float[]（持续 GC 压力）。
    // 安全性：SamplesAvailable 的消费链是同步的（FeedApp → RingBuffer.Write 立即 Array.Copy 拷走），
    // 回调返回前数据已被复制走，复用同一缓冲不会有数据竞争。
    private float[] _sampleBuffer = new float[8192];

    /// <summary>
    /// 捕获彻底失败事件（超过最大重试次数后触发）。
    /// string 参数为错误描述信息。
    /// </summary>
    public event EventHandler<string>? CaptureFailed;

    public bool IsAlive => !IsDisposed && _isStreaming && Volatile.Read(ref _captureThread) is { IsAlive: true } && _retryTracker.CanRetry;

    public WaveFormat OutputFormat { get; } =
        WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);

    public async Task StartAsync(int targetPid)
    {
        await StopAsync().ConfigureAwait(false);
        if (IsDisposed) throw new ObjectDisposedException(nameof(LoopbackCapturer));
        _selfStopRequested = false;
        _isStreaming = false;
        _cts = new CancellationTokenSource();
        _retryTracker.RecordPacketDelivered();
        var token = _cts.Token;
        var startupCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _startupCompletion = startupCompletion;

        var thread = new Thread(() => CaptureLoopWithRetry(targetPid, CaptureMode, token, startupCompletion))
        {
            IsBackground = true,
            Name = $"LoopbackCapture-{CaptureMode}-PID{targetPid}"
        };
        Volatile.Write(ref _captureThread, thread);
        thread.Start();
        try
        {
            await startupCompletion.Task.WaitAsync(TimeSpan.FromMilliseconds(StartupTimeoutMilliseconds)).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
        Serilog.Log.Information("LoopbackCapturer: Process Loopback 启动 Mode={Mode} PID={Pid}", CaptureMode, targetPid);
    }

    /// <summary>Retries transient startup failures, but reports actual Initialize/Start completion to the owner.</summary>
    private void CaptureLoopWithRetry(int pid, ProcessLoopbackCaptureMode captureMode, CancellationToken token, TaskCompletionSource startupCompletion)
    {
        try
        {
            while (!token.IsCancellationRequested && _retryTracker.CanRetry)
            {
                try
                {
                    CaptureLoop(pid, captureMode, token, startupCompletion);
                    return;
                }
                catch (OperationCanceledException)
                {
                    startupCompletion.TrySetCanceled(token);
                    return;
                }
                catch (Exception ex)
                {
                    int failures = _retryTracker.RecordFailure();
                    if (!_retryTracker.CanRetry)
                    {
                        Serilog.Log.Warning(ex, "LoopbackCapturer: 捕获失败（第 {N}/{Max} 次，重试耗尽）PID={Pid}", failures, MaxRetries, pid);
                        break;
                    }
                    int delaySeconds = Math.Min((int)Math.Pow(2, failures - 1), MaxBackoffSeconds);
                    Serilog.Log.Warning(ex, "LoopbackCapturer: 捕获失败（第 {N}/{Max} 次），{D}s 后重试 PID={Pid}", failures, MaxRetries, delaySeconds, pid);
                    if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(delaySeconds)))
                    {
                        startupCompletion.TrySetCanceled(token);
                        return;
                    }
                }
            }

            if (!token.IsCancellationRequested)
            {
                var failure = new InvalidOperationException($"应用音频捕获失败（PID={pid}），已重试 {MaxRetries} 次");
                startupCompletion.TrySetException(failure);
                Serilog.Log.Error("LoopbackCapturer: {Msg}", failure.Message);
                CaptureFailed?.Invoke(this, failure.Message);
            }
        }
        finally
        {
            _isStreaming = false;
            if (_selfStopRequested)
            {
                var self = Thread.CurrentThread;
                if (ReferenceEquals(Volatile.Read(ref _captureThread), self))
                    Volatile.Write(ref _captureThread, null);
                var cts = Interlocked.Exchange(ref _cts, null);
                try { cts?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 核心捕获循环：通过 COM 接口激活 WASAPI Per-Process Loopback。
    /// 异常直接向上抛出，由 CaptureLoopWithRetry 处理重试逻辑。
    /// </summary>
    private unsafe void CaptureLoop(int pid, ProcessLoopbackCaptureMode captureMode, CancellationToken token, TaskCompletionSource startupCompletion)
    {
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr eventHandle = IntPtr.Zero;
        bool started = false;
        try
        {
            // 激活 Per-Process Loopback IAudioClient
            audioClient = ActivateProcessLoopbackClient(pid, captureMode);

            // 初始化为共享模式事件驱动
            var wfx = new WAVEFORMATEX
            {
                wFormatTag     = 3,      // WAVE_FORMAT_IEEE_FLOAT
                nChannels      = 2,
                nSamplesPerSec = AudioFormat.SampleRate,
                wBitsPerSample = 32,
                nBlockAlign    = 8,      // 2ch * 4bytes
                nAvgBytesPerSec= AudioFormat.SampleRate * 8,
                cbSize         = 0
            };

            const int AUDCLNT_STREAMFLAGS_LOOPBACK         = 0x00020000;
            const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK    = 0x00040000;

            int hresult = audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                200_0000L,  // 200ms buffer (in 100ns units)
                0,
                ref wfx,
                Guid.Empty);

            if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);

            // 获取 IAudioCaptureClient — 必须检查 HRESULT 且在 finally 中释放！
            var captureGuid = typeof(IAudioCaptureClient).GUID;
            int serviceHr = audioClient.GetService(ref captureGuid, out object captureObj);
            if (serviceHr < 0) Marshal.ThrowExceptionForHR(serviceHr);
            captureClient = captureObj as IAudioCaptureClient
                ?? throw new InvalidOperationException("IAudioCaptureClient service unavailable.");

            // 创建事件句柄并校验非空
            eventHandle = CreateEventW(IntPtr.Zero, false, false, null);
            if (eventHandle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateEventW failed for loopback capture.");
            audioClient.SetEventHandle(eventHandle);
            audioClient.Start();
            started = true;
            _isStreaming = true;
            startupCompletion.TrySetResult();

            Serilog.Log.Information("LoopbackCapturer: WASAPI 流已启动");

            while (!token.IsCancellationRequested)
            {
                // 等待音频数据就绪（最多 100ms）
                WaitForSingleObject(eventHandle, 100);
                if (token.IsCancellationRequested) break;

                // 读取所有可用帧
                uint packetSize;
                int hr = captureClient.GetNextPacketSize(out packetSize);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                while (packetSize > 0 && !token.IsCancellationRequested)
                {
                    hr = captureClient.GetBuffer(
                        out IntPtr dataPtr,
                        out uint numFrames,
                        out uint flags,
                        out ulong devicePos,
                        out ulong qpcPos);
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                    const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
                    const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
                    const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;
                    bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                    bool hasDiscontinuity = (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) != 0;
                    bool hasTimestampError = (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0;

                    bool paused = _paused;
                    float[]? samples = null;
                    int sampleCount = 0;
                    bool copyThrew = true;
                    try
                    {
                        if (!paused)
                        {
                            sampleCount = checked((int)(numFrames * 2)); // 2ch

                            // ★ 复用缓冲区，按需扩容，避免每包 new float[]
                            if (_sampleBuffer.Length < sampleCount)
                                _sampleBuffer = new float[sampleCount];
                            samples = _sampleBuffer;

                            if (!isSilent && dataPtr != IntPtr.Zero)
                            {
                                // 直接从非托管内存复制 float32 PCM
                                fixed (float* dest = samples)
                                {
                                    Buffer.MemoryCopy(
                                        (void*)dataPtr,
                                        dest,
                                        (long)sampleCount * 4,
                                        (long)sampleCount * 4);
                                }
                            }
                            else
                            {
                                // 静音包：清零有效区间（复用缓冲可能残留上一包数据）
                                Array.Clear(samples, 0, sampleCount);
                            }
                        }
                        copyThrew = false;
                    }
                    finally
                    {
                        int releaseHr = captureClient.ReleaseBuffer(numFrames);
                        if (!copyThrew && releaseHr < 0) Marshal.ThrowExceptionForHR(releaseHr);
                    }

                    // ★ 暂停状态：排空 WASAPI 缓冲并同步清零连续失败计数，防止缓存非活跃源偶发抖动累积耗尽重试预算。
                    if (paused)
                    {
                        _retryTracker.RecordPacketDelivered();
                        hr = captureClient.GetNextPacketSize(out packetSize);
                        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                        continue;
                    }

                    // 携带有效样本数、packet 首帧位置和 100ns QPC，消费方可检测断流并建立时序对齐。
                    SamplesAvailable?.Invoke(this, new LoopbackCapturePacket(
                        samples!,
                        sampleCount,
                        devicePos,
                        qpcPos,
                        isSilent,
                        hasDiscontinuity,
                        hasTimestampError));
                    _retryTracker.RecordPacketDelivered();
                    hr = captureClient.GetNextPacketSize(out packetSize);
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                }
            }
        }
        finally
        {
            _isStreaming = false;
            // ★ 必须按正确顺序释放所有 COM 对象，否则 Windows 认为旧会话仍活着
            // 顺序：Stop → 释放 CaptureClient → 释放 AudioClient → 关闭事件
            if (started)
            {
                try { audioClient?.Stop(); } catch { }
            }

            if (captureClient != null)
            {
                try { Marshal.ReleaseComObject(captureClient); } catch { }
                captureClient = null;
            }

            if (audioClient != null)
            {
                try { Marshal.ReleaseComObject(audioClient); } catch { }
                audioClient = null;
            }

            if (eventHandle != IntPtr.Zero)
                CloseHandle(eventHandle);
        }
    }

    /// <summary>
    /// 通过 ActivateAudioInterfaceAsync 激活 Per-Process Loopback IAudioClient。
    /// Windows 10 Build 19041 (20H1) 引入，
    /// 使用 AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK。
    /// </summary>
    private static IAudioClient ActivateProcessLoopbackClient(int pid, ProcessLoopbackCaptureMode captureMode)
    {
        // 构建激活参数结构体。Exclude 模式由 Windows 聚合所有非 VoicePipe 进程的 render stream，
        // 不绑定任何物理播放端点，可作为设备级 loopback 不可用时的系统 AEC 主参考。
        var activateParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType       = AUDIOCLIENT_ACTIVATION_TYPE.PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId  = (uint)pid,
                ProcessLoopbackMode = (PROCESS_LOOPBACK_MODE)captureMode,
            }
        };

        // 通过 PROPVARIANT 传递激活参数
        var propVariant = new PROPVARIANT_BLOB
        {
            vt       = 65,  // VT_BLOB
            blobSize = (uint)Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>(),
            blobData = Marshal.AllocHGlobal(Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>())
        };

        Marshal.StructureToPtr(activateParams, propVariant.blobData, false);

        try
        {
            var audioClientGuid = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

            var completionHandler = new ActivateAudioInterfaceCompletionHandler();
            IActivateAudioInterfaceAsyncOperation? activationOperation = null;
            var resultConsumed = false;
            try
            {
                // PreserveSig=false turns an immediate failure HRESULT into an exception here.
                ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref audioClientGuid,
                    ref propVariant, completionHandler, out activationOperation);
                var result = completionHandler.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                resultConsumed = true;
                if (result.HResult < 0)
                {
                    ReleaseActivatedInterface(result.ActivatedInterface);
                    Marshal.ThrowExceptionForHR(result.HResult);
                }
                return (IAudioClient)result.ActivatedInterface!;
            }
            finally
            {
                // Completion synchronously reads the callback operation before it signals. If
                // startup timed out, release a late activated interface rather than orphan it.
                if (!resultConsumed)
                    _ = completionHandler.Completion.Task.ContinueWith(ReleaseAbandonedActivationResult, TaskScheduler.Default);
                if (activationOperation != null)
                {
                    var operation = activationOperation;
                    if (completionHandler.Completion.Task.IsCompleted) ReleaseActivationOperation(operation);
                    else _ = completionHandler.Completion.Task.ContinueWith(_ => ReleaseActivationOperation(operation), TaskScheduler.Default);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propVariant.blobData);
        }
    }

    public Task StopAsync()
    {
        var cts = Volatile.Read(ref _cts);
        var thread = Volatile.Read(ref _captureThread);
        if (thread == Thread.CurrentThread)
        {
            _selfStopRequested = true;
            try { cts?.Cancel(); } catch { }
            return Task.CompletedTask;
        }
        try { cts?.Cancel(); } catch { }
        if (thread == null) return Task.CompletedTask;
        // The loop owns all COM clients and releases them in its finally. Do not
        // clear/reuse this session or dispose its CTS until that finally has run.
        return Task.Run(() =>
        {
            thread.Join();
            if (ReferenceEquals(Volatile.Read(ref _captureThread), thread))
                Volatile.Write(ref _captureThread, null);
            if (cts != null && ReferenceEquals(Interlocked.CompareExchange(ref _cts, null, cts), cts))
            {
                try { cts.Dispose(); } catch { }
            }
        });
    }

    public void Stop() => StopAsync().GetAwaiter().GetResult();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
    }

    // ────────────────────────────────────────────────────────
    // P/Invoke 声明
    // ────────────────────────────────────────────────────────

    private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK =
        "VAD\\Process_Loopback";

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PROPVARIANT_BLOB activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEventW(
        IntPtr lpEventAttributes, bool bManualReset,
        bool bInitialState, [MarshalAs(UnmanagedType.LPWStr)] string? lpName);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    // 注：早期实现曾考虑显式 CoInitializeEx/CoUninitialize，但 .NET 对后台线程的 MTA COM 调用
    // 已自动处理，这里不再需要显式调用。原 P/Invoke 声明已移除。

    // ────────────────────────────────────────────────────────
    // 原生结构体和接口
    // ────────────────────────────────────────────────────────

    private enum AUDIOCLIENT_ACTIVATION_TYPE : uint
    {
        DEFAULT          = 0,
        PROCESS_LOOPBACK = 1,
    }

    private enum PROCESS_LOOPBACK_MODE : uint
    {
        INCLUDE_TARGET_PROCESS_TREE = 0,
        EXCLUDE_TARGET_PROCESS_TREE = 1,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
    {
        public uint              TargetProcessId;
        public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
        public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT_BLOB
    {
        public ushort  vt;
        public ushort  wReserved1;
        public ushort  wReserved2;
        public ushort  wReserved3;
        public uint    blobSize;
        public IntPtr  blobData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint   nSamplesPerSec;
        public uint   nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    private enum AUDCLNT_SHAREMODE
    {
        AUDCLNT_SHAREMODE_SHARED    = 0,
        AUDCLNT_SHAREMODE_EXCLUSIVE = 1,
    }

    /// <summary>
    /// IAudioClient COM 接口 — 只声明 IAudioClient 的 12 个方法。
    /// 不要用 IAudioClient3 的 GUID，很多音频驱动不支持 IAudioClient3。
    /// </summary>
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(AUDCLNT_SHAREMODE shareMode, uint streamFlags,
            long hnsBufferDuration, long hnsPeriodicity,
            ref WAVEFORMATEX pFormat, Guid audioSessionGuid);
        void GetBufferSize(out uint pNumBufferFrames);
        void GetStreamLatency(out long phnsLatency);
        void GetCurrentPadding(out uint pNumPaddingFrames);
        void IsFormatSupported(AUDCLNT_SHAREMODE shareMode, ref WAVEFORMATEX pFormat,
            IntPtr ppClosestMatch);
        void GetMixFormat(out IntPtr ppDeviceFormat);
        void GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead,
            out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);
        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult([MarshalAs(UnmanagedType.Error)] out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    private static void ReleaseActivationOperation(IActivateAudioInterfaceAsyncOperation operation)
    {
        try { Marshal.ReleaseComObject(operation); } catch { }
    }

    private static void ReleaseActivatedInterface(object? activatedInterface)
    {
        if (activatedInterface != null)
        {
            try { Marshal.ReleaseComObject(activatedInterface); } catch { }
        }
    }

    private static void ReleaseAbandonedActivationResult(Task<ActivationResult> completion)
    {
        if (completion.Status == TaskStatus.RanToCompletion)
            ReleaseActivatedInterface(completion.Result.ActivatedInterface);
    }

    /// <summary>Reads the result on the native callback and never disposes an object the callback may still signal.</summary>
    private sealed class ActivateAudioInterfaceCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        internal readonly TaskCompletionSource<ActivationResult> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out int hr, out object activatedInterface);
                Completion.TrySetResult(new ActivationResult(hr, activatedInterface));
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
        }
    }

    private readonly record struct ActivationResult(int HResult, object? ActivatedInterface);
}
