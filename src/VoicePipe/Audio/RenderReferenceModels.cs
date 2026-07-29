namespace VoicePipe.Audio;

internal readonly record struct AudioPacketTiming(
    ulong DevicePosition,
    ulong QpcPosition100Ns,
    int FrameCount);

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
    int BufferedSamples)
{
    internal bool IsReady => Status == RenderReferenceReadStatus.Ready;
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
