namespace VoicePipe.Audio;

internal readonly record struct AudioPacketTiming(
    ulong DevicePosition,
    ulong QpcPosition100Ns,
    int FrameCount);

[Flags]
internal enum RenderReferenceIssue
{
    None = 0,
    NativeDiscontinuity = 1,
    DevicePositionGap = 2,
    BufferOverflow = 4,
    TimestampAnomaly = 8,
    UnreliableTimestamp = 16
}

internal readonly record struct RenderReferenceEvents(
    long NativeDiscontinuities = 0,
    long PositionGaps = 0,
    long TimestampAnomalies = 0,
    long Overflows = 0,
    long UnreliableTimestamps = 0,
    long DroppedFrames = 0,
    RenderReferenceIssue LastIssue = RenderReferenceIssue.None,
    long DevicePositionDelta = 0,
    long QpcDelta100Ns = 0);

internal readonly record struct AecReferenceReadDiagnostics(
    string? SourceId = null,
    string? SourceName = null,
    RenderReferenceEvents Events = default,
    int BufferedFrames = 0,
    long SourceChanges = 0,
    long RouteChanges = 0);

internal enum RenderReferenceReadStatus
{
    Ready,
    StartupBuffering,
    HardUnderrun,
    Rebuffering,
    Discontinuity
}

internal readonly record struct RenderReferenceReadResult(
    RenderReferenceReadStatus Status,
    int SourceSamples,
    int BufferedSamples,
    RenderReferenceEvents Events = default)
{
    internal bool IsReady => SourceSamples > 0 && Status is RenderReferenceReadStatus.Ready or RenderReferenceReadStatus.Discontinuity;
}

internal readonly record struct RenderReferenceStats(
    string DeviceId,
    string DeviceName,
    int BufferedSamples,
    long OverrunSamples,
    long UnderrunFrames,
    long DriftDroppedSamples,
    long DriftRepeatedSamples,
    long HardUnderrunFrames,
    long UnderrunEpisodes,
    long MaxConsecutiveUnavailableFrames,
    long MaxPacketGapMs,
    long Discontinuities,
    long TrimmedSamples);

internal readonly record struct RenderReferenceIntervalStats(
    string DeviceId,
    string DeviceName,
    int BufferedSamples,
    long OverrunSamples,
    long UnderrunFrames,
    long DriftDroppedSamples,
    long DriftRepeatedSamples,
    long HardUnderrunFrames,
    long UnderrunEpisodes,
    long MaxConsecutiveUnavailableFrames,
    long MaxPacketGapMs,
    long Discontinuities,
    long TrimmedSamples);
