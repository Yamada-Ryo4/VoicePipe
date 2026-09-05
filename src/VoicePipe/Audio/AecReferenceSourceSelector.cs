namespace VoicePipe.Audio;

/// <summary>Selects one route only; it never combines unrelated output endpoints.</summary>
internal static class AecReferenceSourceSelector
{
    private const long StaleMs = 3_000;
    internal static bool IsHealthy(RenderReferenceChannel? channel, long now)
        => channel != null && channel.LastWriteTick != 0 && now - channel.LastWriteTick <= StaleMs;

    internal static bool IsReady(RenderReferenceChannel? channel, int frameSize, long now)
        => IsHealthy(channel, now) && channel!.BufferedSamples >= frameSize;

    internal static bool ShouldBufferAppFallback(RenderReferenceChannel? aggregate)
        => !IsHealthy(aggregate, Environment.TickCount64);

    // Compatibility helper for focused selector tests. Production routing is deliberately specified by manager.
    internal static RenderReferenceChannel? Select(RenderReferenceChannel? aggregate, RenderReferenceChannel? appFallback, IReadOnlyList<RenderReferenceChannel> endpoints)
    {
        long now = Environment.TickCount64;
        if (IsReady(aggregate, MicrophoneFrameProcessor.FrameSize, now)) return aggregate;
        if (IsReady(appFallback, MicrophoneFrameProcessor.FrameSize, now)) return appFallback;
        return endpoints.FirstOrDefault(endpoint => IsReady(endpoint, MicrophoneFrameProcessor.FrameSize, now));
    }
}
