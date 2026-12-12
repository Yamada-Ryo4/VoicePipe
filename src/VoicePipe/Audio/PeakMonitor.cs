using NAudio.CoreAudioApi;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace VoicePipe.Audio;

/// <summary>
/// 后台线程轮询系统音频峰值，完全不阻塞 UI。
///
/// 性能优化：
/// - COM 对象（MMDeviceEnumerator / MMDevice）被缓存复用，不再每帧创建销毁
/// - 轮询频率 15fps（67ms），人眼对音量条感知约 10-15fps 足够
/// - ★ 麦克风静默监听只对「需要的」设备开启，不再对所有麦克风都开一条 WasapiCapture 空转线程：
///     * 平时只监听当前选中的麦克风（TargetMicId）
///     * 麦克风下拉菜单打开时（MonitorAllMics=true）临时监听全部，便于用户用音量条辨认设备
///     * 管线运行时（RunningMicId）该麦克风已被 MicCapturer 占用，其 peak meter 本就被唤醒，无需再开监听
///
/// 关于成本：
/// - App/进程峰值是从 AudioSessionManager 一次性枚举读取，读 1 个和读全部成本相同 → 始终全监听
/// - 麦克风峰值需要为每个设备开真实 WASAPI 捕获流唤醒硬件电平表 → 这是真正的开销，按需开启
/// </summary>
public static class PeakMonitor
{
    public static ConcurrentDictionary<int, float> ProcessPeaks { get; } = new();
    public static ConcurrentDictionary<string, float> MicPeaks { get; } = new();
    // ★ 按进程名聚合的峰值（同名 app 所有出声 PID 的最大值）。
    //   列表按名去重后用根进程 PID 显示，但出声的常是子进程，故 UI 按名字查这个表才显示得出音量。
    public static ConcurrentDictionary<string, float> ProcessPeaksByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool _isRunning;
    private static readonly object _lifecycleSync = new();
    private static int _runGeneration;
    private static CancellationTokenSource? _loopCts;
    private static readonly List<Task> _inflightLoopTasks = new();
    internal static Func<int, CancellationToken, Task>? CustomLoopForTesting;

    // ── 麦克风监听策略控制 ──
    // 当前选中的麦克风（平时只监听它）
    private static volatile string? _targetMicId;
    // 下拉菜单打开时为 true：临时监听全部麦克风以便辨认
    private static volatile bool _monitorAllMics;
    // 管线运行中的麦克风：它已被 MicCapturer 占用，meter 已唤醒，无需再开静默监听
    private static volatile string? _runningMicId;

    public static void SetTargetMic(string? deviceId) => _targetMicId = deviceId;
    public static bool MonitorAllMics { get => _monitorAllMics; set => _monitorAllMics = value; }
    public static void SetRunningMic(string? deviceId) => _runningMicId = deviceId;

    // 轮询间隔（毫秒）。窗口失焦时调大以省 CPU。默认 67ms（约 15fps）。
    private static volatile int _pollIntervalMs = 67;
    public static int PollIntervalMs
    {
        get => _pollIntervalMs;
        set => _pollIntervalMs = value < 33 ? 33 : value; // 下限 33ms，防止设成 0 空转
    }

    // ★ RefreshSessions 节流：会话列表（哪些 app 在发声）变化频率极低（仅 app 启停音频时变），
    //   没必要每轮（15fps）都 RefreshSessions + 重新枚举全部 session。
    //   节流到约 1s Refresh 一次，峰值数值（MasterPeakValue）仍每轮实时读，动态音量条不受影响。
    //   新启动的 app 最多晚 1s 出现在音量条上（列表本身在 ViewModel 里就是 2s 刷一次，更慢，无感知）。
    private const int RefreshIntervalMs = 1000;

    // 静默捕获会话：只为唤醒设备硬件 peak meter，数据直接丢弃
    private static readonly ConcurrentDictionary<string, WasapiCapture> _micListeners = new();

    // 每代 MonitorLoop 独占本地 COM 缓存与轮询临时集合并在其 finally 中自行释放，彻底消除全局缓存与跨代并发竞态。

    // ★ 反射访问 NAudio SessionCollection.audioSessionEnumerator（私有 COM 字段）。
    //   .NET 缓存 FieldInfo，避免每次都做类型查找。
    //   背景：NAudio 的 AudioSessionManager.RefreshSessions() 每次都调用
    //   IAudioSessionManager2.GetSessionEnumerator() 创建一个新的 COM 枚举器 RCW，
    //   直接覆盖 this.sessions 字段，从不对旧枚举器调用 Marshal.ReleaseComObject。
    //   SessionCollection 也不实现 IDisposable。结果是旧 RCW 只能等 GC 终结，
    //   实际上 COM 引用计数一直挂着，Windows Audio 服务 (audiodg) 内存随时间无限增长
    //   （用户实测 7GB）。这里在每次 RefreshSessions 前手动释放上一轮的枚举器，
    //   把每小时泄漏的约 54000 个 COM 引用清零。
    private static readonly FieldInfo? _sessionEnumeratorField =
        typeof(NAudio.CoreAudioApi.SessionCollection)
            .GetField("audioSessionEnumerator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? _sessionsField =
        typeof(NAudio.CoreAudioApi.AudioSessionManager)
            .GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic);

    // ★ 反射访问 NAudio AudioSessionControl 的内部 COM 字段。
    //   背景：AudioSessionControl.Dispose() 只取消事件通知回调，**不释放底层 COM 引用**
    //   （IAudioSessionControl / IAudioSessionControl2）。AudioMeterInformation 不实现 IDisposable，
    //   持有 IAudioMeterInformation COM 也不释放。每个 session 每轮泄漏 3 个 COM 引用，
    //   一晚上累积到 271MB（v1.2.30 修了 enumerator + collection 后的残留泄漏源）。
    private static readonly FieldInfo? _sessionControlInterfaceField =
        typeof(NAudio.CoreAudioApi.AudioSessionControl)
            .GetField("audioSessionControlInterface", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? _sessionControlInterface2Field =
        typeof(NAudio.CoreAudioApi.AudioSessionControl)
            .GetField("audioSessionControlInterface2", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? _sessionAudioMeterField =
        typeof(NAudio.CoreAudioApi.AudioSessionControl)
            .GetField("<AudioMeterInformation>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? _audioMeterComField =
        typeof(NAudio.CoreAudioApi.AudioMeterInformation)
            .GetField("audioMeterInformation", BindingFlags.Instance | BindingFlags.NonPublic);

    // ★ 反射访问 NAudio MMDeviceCollection.mmDeviceCollection（私有 COM 字段）。
    //   背景：EnumerateAudioEndPoints 每次创建新 MMDeviceCollection（含 IMMDeviceCollection COM RCW），
    //   不实现 IDisposable，旧 RCW 等 GC 终结 → audiodg 内存持续增长（v1.2.27 修了 session enumerator
    //   后这是残留的次大泄漏源，用户实测仍有 1GB）。每轮用完手动 ReleaseComObject 释放。
    private static readonly FieldInfo? _mmDeviceCollectionField =
        typeof(NAudio.CoreAudioApi.MMDeviceCollection)
            .GetField("mmDeviceCollection", BindingFlags.Instance | BindingFlags.NonPublic);

    // 默认渲染设备变更检测节流：用 Environment.TickCount64 记录上次检查时间，
    // 约每 1s 比对一次默认设备 ID，避免每帧重取设备对象（保留性能优化意图）。
    private const int DeviceCheckIntervalMs = 1000;

    // ★ PID→进程名 映射缓存 + 节流（每代 MonitorLoop 独立持有，避免 Stop→Start 重叠竞态）。
    private const int PidNameRefreshIntervalMs = 1000;

    public static void Start()
    {
        lock (_lifecycleSync)
        {
            if (_isRunning) return;
            _isRunning = true;
            int myGen = Interlocked.Increment(ref _runGeneration);
            var cts = new CancellationTokenSource();
            _loopCts = cts;
            var token = cts.Token;
            var customLoop = CustomLoopForTesting;
            Task? startedTask = null;
            startedTask = Task.Run(async () =>
            {
                try
                {
                    if (customLoop != null) await customLoop(myGen, token).ConfigureAwait(false);
                    else await MonitorLoop(myGen, token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lifecycleSync)
                    {
                        if (startedTask != null) _inflightLoopTasks.Remove(startedTask);
                    }
                    try { cts.Dispose(); } catch { }
                }
            });
            _inflightLoopTasks.Add(startedTask);
        }
    }

    public static void Stop() => _ = StopAsync();

    public static async Task<bool> StopAsync()
    {
        CancellationTokenSource? cts;
        Task[] tasksToAwait;
        int stopGen;
        lock (_lifecycleSync)
        {
            _isRunning = false;
            stopGen = Interlocked.Increment(ref _runGeneration);
            cts = _loopCts;
            _loopCts = null;
            // 保留全部在途循环任务直至真实结束，并发 Stop()/StopAsync() 均等待真实排空。
            tasksToAwait = _inflightLoopTasks.Count > 0
                ? _inflightLoopTasks.ToArray()
                : Array.Empty<Task>();
        }
        try { cts?.Cancel(); } catch { }

        bool loopExited = true;
        if (tasksToAwait.Length > 0)
        {
            try { await Task.WhenAll(tasksToAwait).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { loopExited = false; }
        }

        // 在 _lifecycleSync 内原子校验状态/代次并摘取监听表，绝不误删并发新 Start() 注册的新一代监听。
        KeyValuePair<string, WasapiCapture>[] toStop = Array.Empty<KeyValuePair<string, WasapiCapture>>();
        lock (_lifecycleSync)
        {
            if (!_isRunning || Volatile.Read(ref _runGeneration) == stopGen)
            {
                toStop = _micListeners.ToArray();
                foreach (var kvp in toStop)
                    _micListeners.TryRemove(kvp);
            }
        }
        foreach (var kvp in toStop)
        {
            try { kvp.Value.StopRecording(); } catch { }
            try { kvp.Value.Dispose(); } catch { }
        }
        return loopExited;
    }

    private static async Task MonitorLoop(int myGeneration, CancellationToken token)
    {
        MMDeviceEnumerator? cachedEnumerator = null;
        MMDevice? cachedRenderDevice = null;
        var cachedMicDevices = new Dictionary<string, MMDevice>();
        long lastRefreshTick = 0;
        long lastDeviceCheckTick = 0;
        Dictionary<int, string>? cachedPidName = null;
        long lastPidNameTick = 0;
        var seenThisRound = new HashSet<int>();
        var nameRound = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        void DisposeLocalMics()
        {
            foreach (var kv in cachedMicDevices)
            {
                try { kv.Value.Dispose(); } catch { }
            }
            cachedMicDevices.Clear();
        }

        void DisposeLocalDevices()
        {
            if (cachedRenderDevice is not null)
            {
                try { ReleaseStaleSessionEnumerator(cachedRenderDevice.AudioSessionManager); } catch { }
            }
            try { cachedRenderDevice?.Dispose(); } catch { }
            cachedRenderDevice = null;
            DisposeLocalMics();
            try { cachedEnumerator?.Dispose(); } catch { }
            cachedEnumerator = null;
        }

        try
        {
        while (_isRunning && !token.IsCancellationRequested && Volatile.Read(ref _runGeneration) == myGeneration)
        {
            try
            {
                cachedEnumerator ??= new MMDeviceEnumerator();

                // ── App process peaks（一次性枚举，成本低，始终全监听）──
                try
                {
                    cachedRenderDevice ??= cachedEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastDeviceCheckTick >= DeviceCheckIntervalMs)
                    {
                        lastDeviceCheckTick = nowTick;
                        var fresh = cachedEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                        if (fresh.ID != cachedRenderDevice.ID)
                        {
                            try { ReleaseStaleSessionEnumerator(cachedRenderDevice.AudioSessionManager); } catch { }
                            try { cachedRenderDevice.Dispose(); } catch { }
                            cachedRenderDevice = fresh;
                        }
                        else
                        {
                            try { fresh.Dispose(); } catch { }
                        }
                    }

                    var nowTickRefresh = Environment.TickCount64;
                    if (nowTickRefresh - lastRefreshTick >= RefreshIntervalMs)
                    {
                        lastRefreshTick = nowTickRefresh;
                        ReleaseStaleSessionEnumerator(cachedRenderDevice.AudioSessionManager);
                        cachedRenderDevice.AudioSessionManager.RefreshSessions();
                    }
                    var sessions = cachedRenderDevice.AudioSessionManager.Sessions;
                    seenThisRound.Clear();
                    nameRound.Clear();
                    var nowTickName = Environment.TickCount64;
                    if (cachedPidName == null || nowTickName - lastPidNameTick >= PidNameRefreshIntervalMs)
                    {
                        cachedPidName = ProcessEnumerator.GetPidNameMap();
                        lastPidNameTick = nowTickName;
                    }
                    var pidName = cachedPidName;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        try
                        {
                        var pid = (int)session.GetProcessID;
                        if (pid == 0) continue;

                        float peak = session.AudioMeterInformation.MasterPeakValue;
                        if (peak < 0f) peak = 0f; else if (peak > 1f) peak = 1f;

                        if (seenThisRound.Add(pid))
                        {
                            ProcessPeaks[pid] = peak;
                        }
                        else if (ProcessPeaks.TryGetValue(pid, out var cur) && peak > cur)
                        {
                            ProcessPeaks[pid] = peak;
                        }

                        if (pidName.TryGetValue(pid, out var nm) && !string.IsNullOrEmpty(nm))
                        {
                            if (!nameRound.TryGetValue(nm, out var nc) || peak > nc)
                                nameRound[nm] = peak;
                        }
                        }
                        finally
                        {
                            ReleaseSessionComObjects(session);
                            session.Dispose();
                        }
                    }

                    foreach (var key in ProcessPeaks.Keys.ToList())
                        if (!seenThisRound.Contains(key)) ProcessPeaks.TryRemove(key, out _);
                    foreach (var kv in nameRound) ProcessPeaksByName[kv.Key] = kv.Value;
                    foreach (var key in ProcessPeaksByName.Keys.ToList())
                        if (!nameRound.ContainsKey(key)) ProcessPeaksByName.TryRemove(key, out _);
                }
                catch
                {
                    if (cachedRenderDevice is not null)
                    {
                        try { ReleaseStaleSessionEnumerator(cachedRenderDevice.AudioSessionManager); } catch { }
                    }
                    try { cachedRenderDevice?.Dispose(); } catch { }
                    cachedRenderDevice = null;
                }

                // ── Mic input peaks ──
                try
                {
                    var micCol = cachedEnumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                    var activeIds = new HashSet<string>();
                    try
                    {
                        for (int i = 0; i < micCol.Count; i++)
                        {
                            var dev = micCol[i];
                            bool transferredToCache = false;
                            try
                            {
                                var micId = dev.ID;
                                activeIds.Add(micId);

                                if (!cachedMicDevices.TryGetValue(micId, out var cachedMic))
                                {
                                    cachedMic = dev;
                                    cachedMicDevices[micId] = cachedMic;
                                    transferredToCache = true;
                                }

                                MicPeaks[micId] = cachedMic.AudioMeterInformation.MasterPeakValue;
                            }
                            finally
                            {
                                if (!transferredToCache)
                                {
                                    try { dev.Dispose(); } catch { }
                                }
                            }
                        }
                    }
                    finally
                    {
                        ReleaseMmDeviceCollection(micCol);
                    }

                    ReconcileMicListeners(activeIds, myGeneration);

                    var toRemove = new List<string>();
                    foreach (var kv in cachedMicDevices)
                    {
                        if (!activeIds.Contains(kv.Key))
                            toRemove.Add(kv.Key);
                    }
                    foreach (var id in toRemove)
                    {
                        try { cachedMicDevices[id].Dispose(); } catch { }
                        cachedMicDevices.Remove(id);
                        MicPeaks.TryRemove(id, out _);
                    }
                }
                catch
                {
                    DisposeLocalMics();
                }
            }
            catch
            {
                DisposeLocalDevices();
            }

            try { await Task.Delay(_pollIntervalMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        }
        finally
        {
            DisposeLocalDevices();
        }
    }

    /// <summary>
    /// 根据当前策略计算「需要静默监听」的麦克风集合，启动缺失的、停止多余的。
    /// 需要监听 = （监听全部 ? 所有 active 设备 : 仅选中设备），且排除正在被管线占用的设备。
    /// </summary>
    private static void ReconcileMicListeners(HashSet<string> activeIds, int loopGeneration)
    {
        if (Volatile.Read(ref _runGeneration) != loopGeneration) return;
        var running = _runningMicId;

        var desired = new HashSet<string>();
        if (_monitorAllMics)
        {
            foreach (var id in activeIds) desired.Add(id);
        }
        else
        {
            var target = _targetMicId;
            if (target != null && activeIds.Contains(target)) desired.Add(target);
        }
        if (running != null) desired.Remove(running);

        var toStop = new List<WasapiCapture>();
        lock (_lifecycleSync)
        {
            if (Volatile.Read(ref _runGeneration) != loopGeneration) return;
            foreach (var kv in _micListeners.ToArray())
            {
                if (!desired.Contains(kv.Key) && _micListeners.TryRemove(kv))
                    toStop.Add(kv.Value);
            }
        }
        foreach (var cap in toStop)
        {
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }

        foreach (var id in desired)
        {
            if (Volatile.Read(ref _runGeneration) != loopGeneration) return;
            if (!_micListeners.ContainsKey(id))
                EnsureMicListener(id, loopGeneration);
        }
    }

    private static void EnsureMicListener(string deviceId, int loopGeneration)
    {
        if (_micListeners.ContainsKey(deviceId) || !_isRunning || Volatile.Read(ref _runGeneration) != loopGeneration) return;

        MMDevice? device = null;
        WasapiCapture? capture = null;
        bool registered = false;
        try
        {
            using (var enumerator = new MMDeviceEnumerator())
            {
                device = enumerator.GetDevice(deviceId);
            }
            capture = new WasapiCapture(device)
            {
                ShareMode = AudioClientShareMode.Shared
            };

            var boundCapture = capture;
            var boundDevice = device;
            capture.DataAvailable += (_, _) => { };
            capture.RecordingStopped += (_, _) =>
            {
                _micListeners.TryRemove(new KeyValuePair<string, WasapiCapture>(deviceId, boundCapture));
                try { boundCapture.Dispose(); } catch { }
                try { boundDevice.Dispose(); } catch { }
            };

            lock (_lifecycleSync)
            {
                if (!_isRunning || Volatile.Read(ref _runGeneration) != loopGeneration) return;
                if (!_micListeners.TryAdd(deviceId, capture)) return;
                registered = true;
            }
            capture.StartRecording();
            // 二次代次校验：若 StartRecording() 期间已触发 Stop/新 Start，立刻撤销并停录。
            if (!_isRunning || Volatile.Read(ref _runGeneration) != loopGeneration)
            {
                _micListeners.TryRemove(new KeyValuePair<string, WasapiCapture>(deviceId, capture));
                try { capture.StopRecording(); } catch { }
                try { capture.Dispose(); } catch { }
                try { device.Dispose(); } catch { }
            }
        }
        catch (Exception ex)
        {
            if (registered && capture != null)
                _micListeners.TryRemove(new KeyValuePair<string, WasapiCapture>(deviceId, capture));
            Serilog.Log.Warning(ex, "PeakMonitor: 启动麦克风监听失败 {Id}", deviceId);
            try { capture?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
        finally
        {
            if (!registered)
            {
                try { capture?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 在 RefreshSessions() 之前释放上一轮缓存的 <see cref="NAudio.CoreAudioApi.SessionCollection"/>
    /// 内部持有的 <c>IAudioSessionEnumerator</c> COM 对象，避免 RCW 泄漏到 audiodg 进程。
    ///
    /// 为什么需要：NAudio 的 AudioSessionManager.RefreshSessions() 每次都创建新的枚举器 RCW，
    /// 直接覆盖 sessions 字段，旧 RCW 只能等 GC 终结，COM 引用计数一直挂着，Windows Audio
    /// 服务内存随时间无限增长。本方法通过反射读取并主动 ReleaseComObject，把泄漏清零。
    /// </summary>
    private static void ReleaseStaleSessionEnumerator(NAudio.CoreAudioApi.AudioSessionManager mgr)
    {
        // 反射查找失败时静默跳过 —— 不影响功能，只是无法回收（极少见，NAudio 字段名变了才会发生）
        if (_sessionsField is null || _sessionEnumeratorField is null) return;
        try
        {
            if (_sessionsField.GetValue(mgr) is NAudio.CoreAudioApi.SessionCollection oldSessions)
            {
                if (_sessionEnumeratorField.GetValue(oldSessions) is object enumObj)
                {
                    // 释放底层 IAudioSessionEnumerator COM 引用。
                    // 释放后 RCW 失效，后续即使意外访问也只是返回 0/空，不会崩（且我们在 RefreshSessions 后才用新的 sessions）。
                    Marshal.ReleaseComObject(enumObj);
                }
            }
        }
        catch
        {
            // 反射/COM 释放失败不影响主轮询流程；最坏情况是这一轮不回收，下轮再试。
        }
    }

    /// <summary>
    /// 释放 NAudio <see cref="NAudio.CoreAudioApi.MMDeviceCollection"/> 内部的
    /// <c>IMMDeviceCollection</c> COM 引用。EnumerateAudioEndPoints 每次创建新 collection
    /// 但不实现 IDisposable，旧 RCW 等 GC 终结 → audiodg 内存增长。
    /// </summary>
    private static void ReleaseMmDeviceCollection(NAudio.CoreAudioApi.MMDeviceCollection col)
    {
        if (_mmDeviceCollectionField is null) return;
        try
        {
            if (_mmDeviceCollectionField.GetValue(col) is object comObj)
                Marshal.ReleaseComObject(comObj);
        }
        catch
        {
            // 释放失败不影响主轮询。
        }
    }

    /// <summary>
    /// 释放单个 <see cref="NAudio.CoreAudioApi.AudioSessionControl"/> 持有的全部底层 COM 引用。
    /// NAudio 的 Dispose 只取消事件通知回调，不释放 IAudioSessionControl / IAudioSessionControl2 COM；
    /// AudioMeterInformation 不实现 IDisposable，持有 IAudioMeterInformation COM 也不释放。
    /// 每个 session 每轮泄漏这 3 个 COM 引用，是 v1.2.30 后的残留慢速泄漏源（一晚 271MB）。
    /// 在 using Dispose 之前调用本方法手动释放。
    /// </summary>
    private static void ReleaseSessionComObjects(NAudio.CoreAudioApi.AudioSessionControl session)
    {
        try
        {
            // 释放 AudioMeterInformation 内部的 IAudioMeterInformation COM
            if (_sessionAudioMeterField is not null && _audioMeterComField is not null)
            {
                if (_sessionAudioMeterField.GetValue(session) is NAudio.CoreAudioApi.AudioMeterInformation ami)
                {
                    if (_audioMeterComField.GetValue(ami) is object meterCom)
                        Marshal.ReleaseComObject(meterCom);
                }
            }
            // 释放 IAudioSessionControl2（GetProcessID 走的就是这个接口）
            if (_sessionControlInterface2Field?.GetValue(session) is object iface2)
                Marshal.ReleaseComObject(iface2);
            // 释放 IAudioSessionControl
            if (_sessionControlInterfaceField?.GetValue(session) is object iface1)
                Marshal.ReleaseComObject(iface1);
        }
        catch
        {
            // 释放失败不影响主轮询。
        }
    }
}
