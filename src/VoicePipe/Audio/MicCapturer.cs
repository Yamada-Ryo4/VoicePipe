using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Collections.Generic;
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace VoicePipe.Audio;

public record MicInfo(string Id, string Name);

public readonly record struct MicrophoneCapturePacket(
    float[] Samples,
    int Count,
    WaveFormat Format,
    ulong DevicePosition,
    ulong QpcPosition100Ns,
    bool HasDiscontinuity,
    bool HasTimestampError)
{
    public bool TimestampReliable => !HasTimestampError && QpcPosition100Ns != 0;
}

internal interface IMicCaptureSession : IDisposable
{
    WaveFormat WaveFormat { get; }
    event EventHandler<WasapiCapturePacket>? DataAvailable;
    event EventHandler<StoppedEventArgs>? RecordingStopped;
    void StartRecording();
    void StopRecording();
}

internal sealed class WasapiMicCaptureSession : IMicCaptureSession
{
    private readonly MMDevice _device;
    private readonly TimestampedWasapiCapture _capture;

    public WasapiMicCaptureSession(string deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var dev = enumerator.GetDevice(deviceId);
        if (dev == null || dev.State != DeviceState.Active)
        {
            try { dev?.Dispose(); } catch { }
            throw new InvalidOperationException($"Microphone device unavailable: {deviceId}");
        }
        try
        {
            _device = dev;
            _capture = new TimestampedWasapiCapture(dev);
        }
        catch
        {
            try { dev.Dispose(); } catch { }
            throw;
        }
    }

    public WaveFormat WaveFormat => _capture.WaveFormat;

    public event EventHandler<WasapiCapturePacket>? DataAvailable
    {
        add => _capture.DataAvailable += value;
        remove => _capture.DataAvailable -= value;
    }

    public event EventHandler<StoppedEventArgs>? RecordingStopped
    {
        add => _capture.RecordingStopped += value;
        remove => _capture.RecordingStopped -= value;
    }

    public void StartRecording() => _capture.StartRecording();
    public void StopRecording() => _capture.StopRecording();

    public void Dispose()
    {
        try { _capture.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}

public class MicCapturer : IDisposable
{
    /// <summary>每代会话独占的回调租约、转换缓冲、首包标记与单次释放所有权，杜绝跨代污染与重复释放。</summary>
    private sealed class SessionSlot
    {
        public readonly IMicCaptureSession Session;
        public readonly string DeviceId;
        public readonly int Generation;
        public float[] ConvertBuffer = new float[8192];
        private int _firstPacketPending = 1;
        private int _disposed;

        public SessionSlot(IMicCaptureSession session, string deviceId, int generation)
        {
            Session = session;
            DeviceId = deviceId;
            Generation = generation;
        }

        public bool ConsumeFirstPacketFlag() => Interlocked.Exchange(ref _firstPacketPending, 0) != 0;

        public void StopAndDisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Session.StopRecording(); } catch (Exception ex) { Serilog.Log.Warning(ex, "MicCapturer: 停止时异常"); }
            try { Session.Dispose(); } catch (Exception ex) { Serilog.Log.Warning(ex, "MicCapturer: 释放时异常"); }
        }
    }

    private readonly Func<string, IMicCaptureSession> _sessionFactory;
    private readonly int _reconnectDelayMs;
    private readonly int _maxReconnectAttempts;
    private readonly CallbackOwnership<SessionSlot> _dataCallbackLease = new();
    private readonly List<Task> _pendingTasks = new();
    private SessionSlot? _activeSlot;
    private volatile bool _disposed;
    private readonly object _sync = new();

    private static readonly FieldInfo? MmDeviceCollectionField =
        typeof(MMDeviceCollection).GetField("mmDeviceCollection", BindingFlags.Instance | BindingFlags.NonPublic);

    private int _generation;
    private int _reconnectAttempts;
    private volatile string? _currentDeviceId;

    public string? CurrentDeviceId => _currentDeviceId;
    public bool IsAlive => Volatile.Read(ref _activeSlot) != null && !_disposed;

    public event EventHandler<MicrophoneCapturePacket>? SamplesAvailable;
    public event EventHandler<string>? CaptureFailed;
    public WaveFormat? OutputFormat => Volatile.Read(ref _activeSlot)?.Session.WaveFormat;

    public MicCapturer()
        : this(deviceId => new WasapiMicCaptureSession(deviceId), reconnectDelayMs: 2000, maxReconnectAttempts: 10)
    {
    }

    internal MicCapturer(
        Func<string, IMicCaptureSession> sessionFactory,
        int reconnectDelayMs = 50,
        int maxReconnectAttempts = 10)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _reconnectDelayMs = Math.Max(10, reconnectDelayMs);
        _maxReconnectAttempts = Math.Max(1, maxReconnectAttempts);
    }

    /// <summary>在后台线程上初始化并启动 WASAPI 捕获，避免阻塞 UI 线程。</summary>
    public void Start(string deviceId) => StartCore(deviceId, userRequested: true, expectedGeneration: null);

    private void TrackTaskLocked(Task task)
    {
        _pendingTasks.RemoveAll(t => t.IsCompleted);
        _pendingTasks.Add(task);
    }

    private void StartCore(string deviceId, bool userRequested, int? expectedGeneration)
    {
        SessionSlot? previousSlot;
        int myGeneration;
        lock (_sync)
        {
            if (_disposed) return;
            // 自动重试必须在同一把 _sync 锁内校验预期世代，防止越过 Stop() 或覆盖用户新选麦克风。
            if (expectedGeneration.HasValue && Volatile.Read(ref _generation) != expectedGeneration.Value)
                return;
            previousSlot = DetachSlotLocked();
            myGeneration = Volatile.Read(ref _generation);
            if (userRequested) Interlocked.Exchange(ref _reconnectAttempts, 0);

            // 在锁外异步释放旧会话并启动新会话，同时在 _sync 内登记在途任务供服务重启/停机排空。
            if (previousSlot != null)
            {
                var slotToStop = previousSlot;
                TrackTaskLocked(Task.Run(slotToStop.StopAndDisposeOnce));
            }
            TrackTaskLocked(Task.Run(() => InitializeAndStartSession(deviceId, myGeneration)));
        }
    }

    private void InitializeAndStartSession(string deviceId, int myGeneration)
    {
        SessionSlot? slot = null;
        IMicCaptureSession? rawSession = null;
        try
        {
            if (_disposed || Volatile.Read(ref _generation) != myGeneration) return;
            rawSession = _sessionFactory(deviceId);
            slot = new SessionSlot(rawSession, deviceId, myGeneration);
            var boundSlot = slot;

            rawSession.DataAvailable += (_, packet) => OnDataAvailable(boundSlot, packet);
            rawSession.RecordingStopped += (_, e) => OnSessionStopped(boundSlot, e.Exception);

            bool adopted = false;
            lock (_sync)
            {
                if (_disposed || Volatile.Read(ref _generation) != myGeneration)
                {
                    Serilog.Log.Information("MicCapturer: 初始化被取消（世代变更），丢弃 {Id}", deviceId);
                }
                else
                {
                    _activeSlot = slot;
                    _currentDeviceId = deviceId;
                    _dataCallbackLease.Handover(slot, () => { });
                    adopted = true;
                }
            }

            if (!adopted)
            {
                slot.StopAndDisposeOnce();
                return;
            }

            // 在锁外启动录制，防止同步回调重入 _sync；若启动期间已被 Stop() 撤销则直接清理。
            rawSession.StartRecording();
            if (_disposed || Volatile.Read(ref _generation) != myGeneration)
            {
                slot.StopAndDisposeOnce();
                return;
            }
            Serilog.Log.Information("MicCapturer: 开始捕获 {Id} 格式={Rate}Hz/{Ch}ch/{Bits}bit {Enc}",
                deviceId,
                rawSession.WaveFormat.SampleRate,
                rawSession.WaveFormat.Channels,
                rawSession.WaveFormat.BitsPerSample,
                rawSession.WaveFormat.Encoding);
        }
        catch (Exception ex)
        {
            bool cancelled = _disposed || Volatile.Read(ref _generation) != myGeneration;
            if (cancelled)
                Serilog.Log.Information("MicCapturer: 启动过程已被停止/切麦取消 {Id}", deviceId);
            else
                Serilog.Log.Error(ex, "MicCapturer: 初始化/启动失败 {Id}", deviceId);
            SessionSlot? toDispose = slot;
            lock (_sync)
            {
                if (slot != null && ReferenceEquals(_activeSlot, slot))
                {
                    _dataCallbackLease.Revoke();
                    _activeSlot = null;
                    _currentDeviceId = null;
                }
            }
            if (toDispose != null) toDispose.StopAndDisposeOnce();
            else if (rawSession != null) { try { rawSession.Dispose(); } catch { } }
            if (!cancelled)
                HandleInterruption(deviceId, myGeneration, ex.Message);
        }
    }

    private void OnSessionStopped(SessionSlot stoppedSlot, Exception? error)
    {
        if (error != null)
            Serilog.Log.Error(error, "MicCapturer: 录音停止异常");
        else
            Serilog.Log.Information("MicCapturer: 停止");

        if (_disposed || Volatile.Read(ref _generation) != stoppedSlot.Generation)
            return;

        bool wasActive;
        lock (_sync)
        {
            wasActive = !_disposed &&
                        Volatile.Read(ref _generation) == stoppedSlot.Generation &&
                        ReferenceEquals(_activeSlot, stoppedSlot);
            if (wasActive)
            {
                _dataCallbackLease.Revoke();
                _activeSlot = null;
                _currentDeviceId = null;
                TrackTaskLocked(Task.Run(stoppedSlot.StopAndDisposeOnce));
            }
        }

        if (!wasActive) return;

        HandleInterruption(stoppedSlot.DeviceId, stoppedSlot.Generation, error?.Message ?? "设备断开");
    }

    private void HandleInterruption(string deviceId, int failedGeneration, string reason)
    {
        bool shouldScheduleRetry = false;
        bool retriesExhausted = false;
        int attempt = 0;

        lock (_sync)
        {
            if (_disposed || Volatile.Read(ref _generation) != failedGeneration) return;
            attempt = Interlocked.Increment(ref _reconnectAttempts);
            if (attempt <= _maxReconnectAttempts)
                shouldScheduleRetry = true;
            else
                retriesExhausted = true;
        }

        if (retriesExhausted)
        {
            string msg = $"麦克风设备不可用（{reason}），已重试 {_maxReconnectAttempts} 次";
            Serilog.Log.Error("MicCapturer: {Msg} Id={Id}", msg, deviceId);
            CaptureFailed?.Invoke(this, msg);
            return;
        }

        if (shouldScheduleRetry)
        {
            Serilog.Log.Warning("MicCapturer: 设备中断，{Delay}ms 后自动重连 {Id}（第 {N}/{Max} 次）",
                _reconnectDelayMs, deviceId, attempt, _maxReconnectAttempts);
            int delayMs = _reconnectDelayMs;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                // 传入 expectedGeneration：在 StartCore 的 _sync 锁内原子校验，绝不越过 Stop/切麦。
                StartCore(deviceId, userRequested: false, expectedGeneration: failedGeneration);
            });
        }
    }

    private void OnDataAvailable(SessionSlot slot, WasapiCapturePacket e)
    {
        if (e.BytesRecorded == 0 || Volatile.Read(ref _generation) != slot.Generation) return;
        _dataCallbackLease.TryRun(slot, () =>
        {
            int count = ConvertToFloat32(slot, e.Buffer, e.BytesRecorded, e.Format);
            if (count <= 0) return;

            // 首包无锁清零重试计数：绝不在持有 _dataCallbackLease 时反取 _sync，杜绝与 Stop/切麦的 AB-BA 死锁。
            bool firstPacket = slot.ConsumeFirstPacketFlag();
            if (firstPacket && Volatile.Read(ref _generation) == slot.Generation)
                Interlocked.Exchange(ref _reconnectAttempts, 0);

            SamplesAvailable?.Invoke(this, new MicrophoneCapturePacket(
                slot.ConvertBuffer,
                count,
                e.Format,
                e.DevicePosition,
                e.QpcPosition100Ns,
                e.HasDiscontinuity || firstPacket,
                e.HasTimestampError));
        });
    }

    private static int ConvertToFloat32(SessionSlot slot, byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            int sampleCount = bytesRecorded / 4;
            if (slot.ConvertBuffer.Length < sampleCount) slot.ConvertBuffer = new float[sampleCount];
            Buffer.BlockCopy(buffer, 0, slot.ConvertBuffer, 0, bytesRecorded);
            return sampleCount;
        }
        else
        {
            int bytesPerSample = fmt.BitsPerSample / 8;
            int sampleCount = bytesRecorded / bytesPerSample;
            if (slot.ConvertBuffer.Length < sampleCount) slot.ConvertBuffer = new float[sampleCount];
            var floats = slot.ConvertBuffer;

            switch (fmt.BitsPerSample)
            {
                case 16:
                    for (int i = 0; i < sampleCount; i++)
                        floats[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
                    break;
                case 24:
                    for (int i = 0; i < sampleCount; i++)
                    {
                        int offset = i * 3;
                        int sample = (buffer[offset] << 8) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 24);
                        floats[i] = (sample >> 8) / 8388608f;
                    }
                    break;
                case 32:
                    for (int i = 0; i < sampleCount; i++)
                        floats[i] = BitConverter.ToInt32(buffer, i * 4) / 2147483648f;
                    break;
                default:
                    Serilog.Log.Warning("MicCapturer: 不支持的位深度 {Bits}", fmt.BitsPerSample);
                    return 0;
            }
            return sampleCount;
        }
    }

    private SessionSlot? DetachSlotLocked()
    {
        Interlocked.Increment(ref _generation);
        _dataCallbackLease.Revoke();
        var slot = _activeSlot;
        _activeSlot = null;
        _currentDeviceId = null;
        return slot;
    }

    public void Stop()
    {
        SessionSlot? slotToStop;
        lock (_sync)
        {
            slotToStop = DetachSlotLocked();
        }
        slotToStop?.StopAndDisposeOnce();
    }

    private static readonly string[] LoopbackMarkers =
    {
        "CABLE Output",
        "CABLE-A Output",
        "CABLE-B Output",
        "VB-Audio",
        "VoiceMeeter Out",
        "VoiceMeeter Aux Out",
    };

    private static bool IsLoopbackCaptureDevice(string friendlyName)
    {
        foreach (var m in LoopbackMarkers)
            if (friendlyName.Contains(m, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static bool IsLoopbackDeviceId(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            return dev != null && IsLoopbackCaptureDevice(dev.FriendlyName);
        }
        catch
        {
            return false;
        }
    }

    private static void ReleaseMmDeviceCollection(MMDeviceCollection collection)
    {
        if (MmDeviceCollectionField == null) return;
        try
        {
            if (MmDeviceCollectionField.GetValue(collection) is object comObj)
                Marshal.ReleaseComObject(comObj);
        }
        catch { }
    }

    public static List<MicInfo> GetAvailableMics()
    {
        var result = new List<MicInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            try
            {
                foreach (var d in devices)
                {
                    try
                    {
                        if (IsLoopbackCaptureDevice(d.FriendlyName))
                            continue;
                        result.Add(new MicInfo(d.ID, d.FriendlyName));
                    }
                    finally
                    {
                        d.Dispose();
                    }
                }
            }
            finally
            {
                ReleaseMmDeviceCollection(devices);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "MicCapturer: 枚举麦克风失败");
        }
        return result;
    }

    internal async Task<bool> DisposeAndWaitAsync(TimeSpan? timeout = null)
    {
        SessionSlot? slotToStop;
        Task[] pending;
        lock (_sync)
        {
            _disposed = true;
            slotToStop = DetachSlotLocked();
            if (slotToStop != null)
                TrackTaskLocked(Task.Run(slotToStop.StopAndDisposeOnce));
            _pendingTasks.RemoveAll(t => t.IsCompleted);
            pending = _pendingTasks.ToArray();
        }
        if (pending.Length == 0) return true;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout ?? TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        SessionSlot? slotToStop;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            slotToStop = DetachSlotLocked();
        }
        slotToStop?.StopAndDisposeOnce();
    }
}
