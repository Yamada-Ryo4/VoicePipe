using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Collections.Generic;
using System;
using System.Linq;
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

public class MicCapturer : IDisposable
{
    private TimestampedWasapiCapture? _capture;
    private MMDevice? _device;
    private bool _disposed;
    private readonly object _sync = new(); // ★ 保护 _capture/_device，防止后台初始化与 Stop 并发竞态 (B3)

    // ★ 世代计数器：每次 Start() 时递增，Stop() 也递增。
    // Task.Run 拿到锁后检查世代号是否与启动时一致，
    // 不一致说明期间有人调了 Stop() 或新的 Start()，丢弃本次初始化结果。
    private int _generation;

    // ★ 重连计数器：防止设备持续不稳定时无限重试刷日志。每次用户主动 Start 重置为 0。
    private int _reconnectAttempts;
    private const int MaxReconnectAttempts = 10;

    // ★ 当前正在捕获的设备 ID（启动后由后台线程赋值，主线程读）。
    // PipelineManager 据此判断启动新管线时是否还在采同一个麦克风，能否跳过整次拆建。
    private volatile string? _currentDeviceId;
    public string? CurrentDeviceId => _currentDeviceId;
    public bool IsAlive => _capture != null && !_disposed;

    public event EventHandler<MicrophoneCapturePacket>? SamplesAvailable;
    public WaveFormat? OutputFormat => _capture?.WaveFormat;

    // ★ 复用的转换缓冲区，避免每次 DataAvailable 回调都 new float[]。
    // 安全性：消费链同步（FeedMic → Resample → RingBuffer.Write 立即拷走），回调返回前数据已被复制。
    private float[] _convertBuffer = new float[8192];

    /// <summary>在后台线程上初始化并启动 WASAPI 捕获，避免阻塞 UI 线程。</summary>
    public void Start(string deviceId) => StartCore(deviceId, userRequested: true);

    private void StartCore(string deviceId, bool userRequested)
    {
        int myGeneration;
        lock (_sync)
        {
            Stop(); // 先停掉当前的
            myGeneration = ++_generation; // 记录本次世代号
            if (userRequested) _reconnectAttempts = 0;
        }

        // 在 MTA 线程中做 WASAPI 初始化
        Task.Run(() =>
        {
            TimestampedWasapiCapture? cap = null;
            MMDevice? dev = null;
            try
            {
                // 先在锁外做耗时的 COM 初始化（避免长时间持锁）
                using var enumerator = new MMDeviceEnumerator();
                dev = enumerator.GetDevice(deviceId);
                cap = new TimestampedWasapiCapture(dev);

                lock (_sync)
                {
                    // ★ 世代检查：若期间调了 Stop() 或新的 Start()，世代号已变，丢弃本次结果
                    if (_disposed || _generation != myGeneration)
                    {
                        Serilog.Log.Information("MicCapturer: 初始化被取消（世代变更），丢弃 {Id}", deviceId);
                        try { cap.Dispose(); } catch { }
                        try { dev.Dispose(); } catch { }
                        return;
                    }

                    _device = dev;
                    _capture = cap;
                    var capturedDeviceId = deviceId;
                    var capturedGeneration = myGeneration;

                    _capture.DataAvailable += OnDataAvailable;
                    _capture.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception != null)
                            Serilog.Log.Error(e.Exception, "MicCapturer: 录音停止异常");
                        else
                            Serilog.Log.Information("MicCapturer: 停止");

                        // ★ 自动重连：设备短暂断连（USB/蓝牙抖动）后 WasapiCapture 触发 RecordingStopped。
                        //   如果不是用户主动 Stop（generation 未变 + 未 Dispose），延迟 2 秒后用原 deviceId 重试。
                        //   重试期间持续检查 generation，若用户手动切了麦克风就放弃重连。
                        bool shouldReconnect;
                        TimestampedWasapiCapture? stoppedCapture = null;
                        lock (_sync)
                        {
                            shouldReconnect = !_disposed && _generation == capturedGeneration;
                            // 清掉当前 capture 引用，让重连能重建；旧对象在回调返回后后台释放。
                            if (shouldReconnect)
                            {
                                stoppedCapture = _capture;
                                _capture = null;
                                _device = null;
                                _currentDeviceId = null;
                            }
                        }
                        if (stoppedCapture != null)
                        {
                            _ = Task.Run(() =>
                            {
                                try { stoppedCapture.Dispose(); } catch { }
                                try { dev.Dispose(); } catch { }
                            });
                        }
                        if (shouldReconnect)
                        {
                            // ★ 重试次数限制：防止设备持续不稳定时无限重连刷日志。
                            //   每次用户主动 Start 重置计数（见 Start 方法）。达到上限后放弃，
                            //   用户可手动切换麦克风重新触发 Start（重置计数）。
                            _reconnectAttempts++;
                            if (_reconnectAttempts > MaxReconnectAttempts)
                            {
                                Serilog.Log.Error("MicCapturer: 设备 {Id} 重连已达上限 {Max} 次，放弃重连", capturedDeviceId, MaxReconnectAttempts);
                            }
                            else
                            {
                                Serilog.Log.Warning("MicCapturer: 设备断连，2 秒后自动重连 {Id}（第 {N} 次）", capturedDeviceId, _reconnectAttempts);
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(2000);
                                    lock (_sync)
                                    {
                                        if (_disposed || _generation != capturedGeneration) return;
                                    }
                                    Serilog.Log.Information("MicCapturer: 正在重连 {Id}", capturedDeviceId);
                                    // Auto reconnect must retain the bounded failure budget.  It creates a
                                    // new generation only after the stopped generation has been validated.
                                    StartCore(capturedDeviceId, userRequested: false);
                                });
                            }
                        }
                    };
                    _capture.StartRecording();
                    _currentDeviceId = deviceId; // ★ 记录设备 ID 供复用判断
                    Serilog.Log.Information("MicCapturer: 开始捕获 {Id} 格式={Rate}Hz/{Ch}ch/{Bits}bit {Enc}",
                        deviceId,
                        _capture.WaveFormat.SampleRate,
                        _capture.WaveFormat.Channels,
                        _capture.WaveFormat.BitsPerSample,
                        _capture.WaveFormat.Encoding);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "MicCapturer: 初始化失败");
                try { cap?.Dispose(); } catch { }
                try { dev?.Dispose(); } catch { }
                lock (_sync) { if (_generation == myGeneration) { _capture = null; _device = null; } }
            }
        });
    }

    private void OnDataAvailable(object? sender, WasapiCapturePacket e)
    {
        if (e.BytesRecorded == 0) return;
        int count = ConvertToFloat32(e.Buffer, e.BytesRecorded, e.Format);
        if (count > 0)
        {
            SamplesAvailable?.Invoke(this, new MicrophoneCapturePacket(
                _convertBuffer,
                count,
                e.Format,
                e.DevicePosition,
                e.QpcPosition100Ns,
                e.HasDiscontinuity,
                e.HasTimestampError));
        }
    }

    /// <summary>
    /// 将 PCM 字节转换为 float32，写入复用缓冲 _convertBuffer，返回有效样本数。
    /// </summary>
    private int ConvertToFloat32(byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            int sampleCount = bytesRecorded / 4;
            if (_convertBuffer.Length < sampleCount) _convertBuffer = new float[sampleCount];
            Buffer.BlockCopy(buffer, 0, _convertBuffer, 0, bytesRecorded);
            return sampleCount;
        }
        else
        {
            int bytesPerSample = fmt.BitsPerSample / 8;
            int sampleCount = bytesRecorded / bytesPerSample;
            if (_convertBuffer.Length < sampleCount) _convertBuffer = new float[sampleCount];
            var floats = _convertBuffer;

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
                        // 24-bit signed: shift into high 3 bytes of int32, then shift back for sign extension
                        int sample = (buffer[offset] << 8) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 24);
                        floats[i] = (sample >> 8) / 8388608f; // 2^23
                    }
                    break;
                case 32:
                    for (int i = 0; i < sampleCount; i++)
                        floats[i] = BitConverter.ToInt32(buffer, i * 4) / 2147483648f; // 2^31
                    break;
                default:
                    Serilog.Log.Warning("MicCapturer: 不支持的位深度 {Bits}", fmt.BitsPerSample);
                    return 0;
            }
            return sampleCount;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _generation++; // ★ 使任何正在进行的 Task.Run 世代失效
            if (_capture != null)
            {
                try
                {
                    _capture.StopRecording();
                    _capture.DataAvailable -= OnDataAvailable;
                    _capture.Dispose();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "MicCapturer: 停止时异常");
                }
                _capture = null;
            }
            _device?.Dispose();
            _device = null;
            _currentDeviceId = null;
        }
    }

    // VB-Audio 虚拟线的录音端（CABLE Output 等）必须从麦克风列表排除：
    // 它是 VoicePipe 输出目标 CABLE Input 的另一端，选它当麦克风会形成
    // 混音→CABLE Input→CABLE Output→采集→再混音 的反馈环路，声音指数级冲到满刻度（嗡嗡/嘟嘟）。
    private static readonly string[] LoopbackMarkers =
    {
        "CABLE Output",   // VB-Cable 主线录音端
        "CABLE-A Output", // VB-Cable A+B
        "CABLE-B Output",
        "VB-Audio",       // VB-Audio 系列虚拟设备统称
        "VoiceMeeter Out",// VoiceMeeter 虚拟输出端
        "VoiceMeeter Aux Out",
    };

    private static bool IsLoopbackCaptureDevice(string friendlyName)
    {
        foreach (var m in LoopbackMarkers)
            if (friendlyName.Contains(m, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// 按设备 ID 判断是否为虚拟回环录音端（CABLE Output 等）。
    /// 供管线启动前兜底校验：即使设置里残留了回环设备 ID，也拒绝启动以防反馈环路。
    /// 解析失败（设备不存在）时返回 false（让正常流程处理"找不到设备"）。
    /// </summary>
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

    public static List<MicInfo> GetAvailableMics()
    {
        var result = new List<MicInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var col = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            for (int i = 0; i < col.Count; i++)
            {
                using var dev = col[i];
                // ★ 过滤虚拟回环录音端，防止反馈环路（嗡嗡/嘟嘟声）
                if (IsLoopbackCaptureDevice(dev.FriendlyName))
                {
                    // ★ 每个设备只记一次日志（GetAvailableMics 每 2 秒调一次，否则刷屏）
                    if (_loggedExcludedDevices.Add(dev.ID))
                        Serilog.Log.Information("MicCapturer: 已排除虚拟回环设备 {Name}（防反馈环路）", dev.FriendlyName);
                    continue;
                }
                result.Add(new MicInfo(dev.ID, dev.FriendlyName));
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "MicCapturer: 枚举麦克风失败");
        }
        return result;
    }

    // 已记录过"已排除"日志的回环设备 ID 集合，避免每 2 秒枚举重复刷屏
    private static readonly HashSet<string> _loggedExcludedDevices = new();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}