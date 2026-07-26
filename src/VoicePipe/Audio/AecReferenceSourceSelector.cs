namespace VoicePipe.Audio;

/// <summary>
/// 在 AEC 的多个候选参考源之间挑选"当前唯一主参考"。
///
/// 设计目的：避免把聚合参考、选中进程参考和多个设备级 loopback 同时下混后喂给单声道 AEC3。
/// 同一段声音会被以不同延迟重复叠加，参考信号和麦克风中的真实回声不再一致，AEC3 收敛变差，
/// 这正是历史多进程方案产生"乱七八糟的声音"的根因。本选择器在每帧只允许一个主参考进入 AEC。
///
/// 优先级（任一时刻至多返回一个）：
///   1. Aggregate：全系统聚合 Process Loopback，健康判断基于"最近是否仍有 packet 写入"。
///      系统静音时聚合捕获仍会写静音 packet，因此静音期间聚合也视为健康，不切换到回退源。
///   2. AppFallback：选中进程的 Process Loopback，仅在聚合参考未启动或长期无数据时使用。
///   3. 最近写入的一个 Endpoint：设备级 WASAPI loopback，仅在上述两者都不健康时兜底。
///   4. 全部不健康 -> 返回 null，AEC fail-open 直通麦克风。
/// </summary>
internal static class AecReferenceSourceSelector
{
    // 通道最近写入超过 3 秒即视为陈旧。聚合捕获静音也会写 packet，所以 3 秒无写入意味着
    // 捕获线程已退出或 WASAPI 长时间不发包；此时才回退，避免短暂抖动引起的频繁切换。
    private const long StaleMs = 3_000;

    internal static bool ShouldBufferAppFallback(RenderReferenceChannel? aggregate)
        => aggregate == null || !IsHealthy(aggregate, Environment.TickCount64);

    internal static RenderReferenceChannel? Select(
        RenderReferenceChannel? aggregate,
        RenderReferenceChannel? appFallback,
        IReadOnlyList<RenderReferenceChannel> endpoints)
    {
        long now = Environment.TickCount64;

        if (aggregate != null && IsHealthy(aggregate, now))
            return aggregate;

        if (appFallback != null && IsHealthy(appFallback, now))
            return appFallback;

        RenderReferenceChannel? mostRecentEndpoint = null;
        long mostRecentTick = 0;
        for (int i = 0; i < endpoints.Count; i++)
        {
            var endpoint = endpoints[i];
            if (!IsHealthy(endpoint, now)) continue;
            long tick = endpoint.LastWriteTick;
            if (tick >= mostRecentTick)
            {
                mostRecentTick = tick;
                mostRecentEndpoint = endpoint;
            }
        }
        return mostRecentEndpoint;
    }

    private static bool IsHealthy(RenderReferenceChannel channel, long now)
        => channel.LastWriteTick != 0 && now - channel.LastWriteTick <= StaleMs;
}
