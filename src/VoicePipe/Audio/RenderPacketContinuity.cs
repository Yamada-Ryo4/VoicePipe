namespace VoicePipe.Audio;

/// <summary>Packet continuity in the packet's native frame rate, independent of resampler output.</summary>
internal struct RenderPacketContinuity
{
    private const long QpcGapTolerance100Ns = 10_000;
    private const long MaxPositionJitterFrames = 2;
    private bool _hasPosition;
    private bool _hasQpc;
    private ulong _lastPosition;
    private ulong _expectedPosition;
    private ulong _expectedQpc;

    internal RenderReferenceEvents Observe(int frames, int sampleRate, ulong position, ulong qpc,
        bool timestampReliable, bool nativeDiscontinuity)
    {
        bool qpcPresent = qpc != 0;
        // Drivers or virtual loopback paths that never populate pu64DevicePosition keep
        // reporting 0 on consecutive packets. Do not confuse an unpopulated 0 counter
        // (or +/-1..2 sample SRC rounding jitter) with a real audio discontinuity.
        bool stuckZeroPosition = _hasPosition && position == 0 && _lastPosition == 0;
        bool positionReliable = timestampReliable && (position != 0 || qpcPresent) && !stuckZeroPosition;
        timestampReliable &= qpcPresent;
        long positionDelta = positionReliable && _hasPosition ? SignedDelta(position, _expectedPosition) : 0;
        long qpcDelta = timestampReliable && _hasQpc ? SignedDelta(qpc, _expectedQpc) : 0;
        bool positionGap = positionReliable && _hasPosition &&
            (positionDelta > MaxPositionJitterFrames || positionDelta < -MaxPositionJitterFrames);
        // A real gap already establishes a new audio epoch. Only a QPC-only mismatch
        // is a timing anomaly; it must never cause an audio flush or resampler reset.
        bool timestampAnomaly = !positionGap && !nativeDiscontinuity &&
            (qpcDelta > QpcGapTolerance100Ns || qpcDelta < -QpcGapTolerance100Ns);
        RenderReferenceIssue issue = RenderReferenceIssue.None;
        if (nativeDiscontinuity) issue |= RenderReferenceIssue.NativeDiscontinuity;
        if (positionGap) issue |= RenderReferenceIssue.DevicePositionGap;
        if (timestampAnomaly) issue |= RenderReferenceIssue.TimestampAnomaly;
        if (!timestampReliable) issue |= RenderReferenceIssue.UnreliableTimestamp;

        if (stuckZeroPosition)
        {
            _hasPosition = true;
            _lastPosition = 0;
            _expectedPosition = AddSaturating(0, (ulong)frames);
        }
        else
        {
            _hasPosition = positionReliable;
            _lastPosition = position;
            _expectedPosition = AddSaturating(position, (ulong)frames);
        }
        _hasQpc = timestampReliable;
        _expectedQpc = AddSaturating(qpc, (ulong)frames * 10_000_000 / (ulong)sampleRate);
        return new(
            NativeDiscontinuities: nativeDiscontinuity ? 1 : 0,
            PositionGaps: positionGap ? 1 : 0,
            TimestampAnomalies: timestampAnomaly ? 1 : 0,
            UnreliableTimestamps: timestampReliable ? 0 : 1,
            LastIssue: issue,
            DevicePositionDelta: issue == RenderReferenceIssue.None ? 0 : positionDelta,
            QpcDelta100Ns: issue == RenderReferenceIssue.None ? 0 : qpcDelta);
    }

    internal static RenderReferenceEvents Accumulate(RenderReferenceEvents pending, RenderReferenceEvents current) => new(
        AddCount(pending.NativeDiscontinuities, current.NativeDiscontinuities),
        AddCount(pending.PositionGaps, current.PositionGaps),
        AddCount(pending.TimestampAnomalies, current.TimestampAnomalies),
        AddCount(pending.Overflows, current.Overflows),
        AddCount(pending.UnreliableTimestamps, current.UnreliableTimestamps),
        AddCount(pending.DroppedFrames, current.DroppedFrames),
        current.LastIssue != RenderReferenceIssue.None ? current.LastIssue : pending.LastIssue,
        current.LastIssue != RenderReferenceIssue.None ? current.DevicePositionDelta : pending.DevicePositionDelta,
        current.LastIssue != RenderReferenceIssue.None ? current.QpcDelta100Ns : pending.QpcDelta100Ns);

    internal static long AddCount(long left, long right) => left > long.MaxValue - right ? long.MaxValue : left + right;

    internal static ulong AddSaturating(ulong value, ulong increment) =>
        increment > ulong.MaxValue - value ? ulong.MaxValue : value + increment;

    internal static long SignedDelta(ulong actual, ulong expected)
    {
        if (actual >= expected)
        {
            ulong delta = actual - expected;
            return delta > long.MaxValue ? long.MaxValue : (long)delta;
        }
        ulong magnitude = expected - actual;
        return magnitude > long.MaxValue ? long.MinValue : -(long)magnitude;
    }
}
