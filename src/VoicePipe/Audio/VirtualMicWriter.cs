using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;

namespace VoicePipe.Audio;

/// <summary>
/// 将混音引擎（IWaveProvider）直接连接到 VB-Cable CABLE Input 虚拟设备。
/// Pull 模型：WasapiOut 按需从 AudioMixEngine.Read() 拉取数据。
/// 使用 WASAPI 替代 WaveOut，避免 Windows 音频路由混淆导致声音输出到扬声器。
/// </summary>
public class VirtualMicWriter : IDisposable
{
    private WasapiOut? _wasapiOut;
    private MMDevice? _device;
    private volatile bool _disposed;
    private volatile bool _stopRequested;
    private volatile bool _playbackFailed;
    private volatile TaskCompletionSource _stopped = CreateCompletedTcs();
    public event EventHandler<Exception?>? PlaybackStopped;

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    public static readonly WaveFormat OutputFormat =
        WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, AudioFormat.Channels);

    private static string? _cachedCableInputId;
    private static readonly object _cacheLock = new();

    internal static bool IsCableInputEndpointName(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;

        bool isVirtualCable =
            friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
        bool isCableInput =
            friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("CABLE In", StringComparison.OrdinalIgnoreCase);
        bool isCableOutput =
            friendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);

        return isVirtualCable && isCableInput && !isCableOutput;
    }

    // 监听侧严格拦截所有 VB-Audio / VB-Cable / VoiceMeeter 虚拟线（含无连字符 PnP ID 如 VBAudioVACAWDM / VBAudioVMVAIO，宁可宽拦防泄音）。
    private static readonly string[] VirtualCableDriverMarkers =
    {
        "VBAudioVACWDM",
        "VBAudioVACMME",
        "VBAudioVAC",
        "VBAudio",
        "vbaudio_cable",
        "VBCable",
        "VB-Audio",
        "CABLE Input",
        "CABLE-A Input",
        "CABLE-B Input"
    };

    // Writer 目标选路仅接受精确的 VB-Cable 驱动标识（不含宽泛 "VB-Audio"/"VBAudio"，避免误选同厂 VoiceMeeter）。
    private static readonly string[] ExactVbCableWriterDriverMarkers =
    {
        "VBAudioVACWDM",
        "VBAudioVACMME",
        "vbaudio_cable",
        "VBCable"
    };

    /// <summary>检查渲染端点的 PnP 硬件 ID / 驱动服务 / 注册表元数据是否属于 VB-Cable 虚拟送话设备（正向驱动身份不受友好名否决）。</summary>
    internal static bool IsVirtualCableRenderMetadata(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return false;
        foreach (string marker in VirtualCableDriverMarkers)
        {
            if (metadata.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsExactVbCableWriterMetadata(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return false;
        foreach (string marker in ExactVbCableWriterDriverMarkers)
        {
            if (metadata.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 识别任何指向 VB-Cable 虚拟送话输入的渲染端点（按缓存 ID、驱动硬件元数据、友好名三重校验）。
    /// 对真实 Windows Render 端点，若 <paramref name="failClosedOnUnreadableMetadata"/> 为 true 且无法读取驱动元数据，
    /// 宁可拒绝激活也不冒险向未知/改名虚拟线送音。
    /// </summary>
    internal static bool IsVirtualCableRenderDevice(
        string? friendlyName,
        string? deviceId = null,
        bool failClosedOnUnreadableMetadata = false)
    {
        if (!string.IsNullOrEmpty(deviceId))
        {
            string? cachedId;
            lock (_cacheLock) cachedId = _cachedCableInputId;
            if (!string.IsNullOrEmpty(cachedId) && string.Equals(cachedId, deviceId, StringComparison.OrdinalIgnoreCase))
                return true;

            if (EndpointMetadataReader.IsWindowsEndpointId(deviceId))
            {
                if (EndpointMetadataReader.TryGetRenderEndpointDriverMetadata(deviceId, out string driverMeta))
                {
                    if (IsVirtualCableRenderMetadata(driverMeta))
                        return true;
                }
                else if (failClosedOnUnreadableMetadata)
                {
                    // 未读到任何精确 PnP/驱动身份键时 fail-closed，绝不把仅含友好名的未知端点当成安全物理设备。
                    return true;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        if (IsCableInputEndpointName(friendlyName)) return true;

        bool isCableOutput = friendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);
        if (isCableOutput) return false;
        return friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("CABLE-A Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("CABLE-B Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 初始化并启动输出。直接将 AudioMixEngine 作为数据源。
    /// </summary>
    public void Initialize(AudioMixEngine mixEngine)
    {
        Stop();
        try
        {
            _device = FindCableInputDevice(logFound: true);
            if (_device == null)
            {
                const string message = "VirtualMicWriter: 未找到 CABLE Input，无法输出虚拟麦克风信号。";
                Serilog.Log.Warning(message);
                throw new InvalidOperationException(message);
            }

            // 使用 WasapiOut 并指定具体的 MMDevice，防止输出被路由到默认扬声器
            _wasapiOut = new WasapiOut(
                _device,
                AudioClientShareMode.Shared,
                true,
                10); // 10ms 超低延迟
                
            _wasapiOut.Init(mixEngine);
            var localStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var boundOut = _wasapiOut;
            _stopped = localStopped;
            boundOut.PlaybackStopped += (_, e) => OnPlaybackStopped(boundOut, localStopped, e);
            _stopRequested = false;
            _playbackFailed = false;
            _wasapiOut.Play();
            Serilog.Log.Information("VirtualMicWriter: WASAPI 初始化完成 设备={Name} 格式={Rate}Hz/{Ch}ch/Float32",
                _device.FriendlyName, OutputFormat.SampleRate, OutputFormat.Channels);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "VirtualMicWriter: 初始化失败");
            Stop();
            throw;
        }
    }

    internal static bool IsVerifiedCableInputRenderEndpoint(string friendlyName, string deviceId)
    {
        if (EndpointMetadataReader.IsWindowsEndpointId(deviceId))
        {
            // 对真实 Windows Render 端点要求精确的 VB-Cable 驱动硬件元数据（不含宽泛 VB-Audio），防误选 VoiceMeeter 或物理扬声器。
            return EndpointMetadataReader.TryGetRenderEndpointDriverMetadata(deviceId, out string driverMeta) &&
                   IsExactVbCableWriterMetadata(driverMeta);
        }
        return IsCableInputEndpointName(friendlyName);
    }

    private static MMDevice? FindCableInputDevice(bool logFound = false)
    {
        string? cachedId;
        lock (_cacheLock) cachedId = _cachedCableInputId;
        if (!string.IsNullOrEmpty(cachedId))
        {
            try
            {
                var enumerator = new MMDeviceEnumerator();
                try
                {
                    var dev = enumerator.GetDevice(cachedId);
                    if (dev != null && dev.State == DeviceState.Active &&
                        IsVerifiedCableInputRenderEndpoint(dev.FriendlyName, dev.ID))
                    {
                        if (logFound)
                            Serilog.Log.Information("VirtualMicWriter: 找到 VB-Cable 输出（缓存命中） → {Name} ({Id})", dev.FriendlyName, dev.ID);
                        return dev;
                    }
                    try { dev?.Dispose(); } catch { }
                }
                finally { try { enumerator.Dispose(); } catch { } }
            }
            catch
            {
            }
            lock (_cacheLock) _cachedCableInputId = null;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

            MMDevice? match = null;
            foreach (var device in devices)
            {
                if (match == null && IsVerifiedCableInputRenderEndpoint(device.FriendlyName, device.ID))
                {
                    match = device;
                }
                else
                {
                    device.Dispose();
                }
            }

            if (match != null)
            {
                lock (_cacheLock) _cachedCableInputId = match.ID; // ★ 写缓存
                if (logFound)
                    Serilog.Log.Information("VirtualMicWriter: 找到 VB-Cable 输出 → {Name} ({Id})", match.FriendlyName, match.ID);
            }

            return match;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "VirtualMicWriter: 查找 CABLE Input 设备异常");
        }

        return null;
    }

    public static bool IsCableInputAvailable()
    {
        using var device = FindCableInputDevice();
        return device != null;
    }

    /// <summary>
    /// 当前 Writer 是否仍在运行（有活动的 WasapiOut 实例）。
    /// PipelineManager 据此判断启动新管线时是否能复用现有 Writer，避免无谓拆建。
    /// </summary>
    public bool IsAlive
    {
        get
        {
            var output = Volatile.Read(ref _wasapiOut);
            if (output == null || _disposed || _playbackFailed) return false;
            try { return output.PlaybackState == PlaybackState.Playing; }
            catch { return false; }
        }
    }

    private void OnPlaybackStopped(WasapiOut source, TaskCompletionSource localStopped, StoppedEventArgs e)
    {
        localStopped.TrySetResult();
        if (!ReferenceEquals(Volatile.Read(ref _wasapiOut), source))
            return;
        if (e.Exception != null)
        {
            _playbackFailed = true;
            Serilog.Log.Error(e.Exception, "VirtualMicWriter: playback stopped unexpectedly");
        }
        else if (!_stopRequested)
        {
            _playbackFailed = true;
            Serilog.Log.Warning("VirtualMicWriter: playback stopped unexpectedly without exception");
        }
        PlaybackStopped?.Invoke(this, e.Exception);
    }

    public async Task StopAsync()
    {
        var stoppedTcs = _stopped;
        await Task.Run(Stop).ConfigureAwait(false);
        try { await stoppedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch { }
    }

    public void Stop()
    {
        _stopRequested = true;
        var output = Interlocked.Exchange(ref _wasapiOut, null); // revoke health/ownership before potentially slow native shutdown
        var stoppedTcs = _stopped;
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
        stoppedTcs.TrySetResult();
        var device = Interlocked.Exchange(ref _device, null);
        try { device?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Stop();
        }
    }
}
