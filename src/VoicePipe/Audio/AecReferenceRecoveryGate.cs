namespace VoicePipe.Audio;

internal sealed class AecReferenceRecoveryGate
{
    internal const int ResetBurstWindowFrames = 50;
    internal const int StableReferenceFrames = 20;
    private long _lastResetFrame = long.MinValue;
    private long _lastStableFrame = long.MinValue;
    private int _stableFrames;

    internal bool IsRecovering { get; private set; }

    internal bool OnDiscontinuity(long captureFrame)
    {
        OnMissingReference();
        if (IsRecovering) return false;
        if (_lastResetFrame != long.MinValue && captureFrame - _lastResetFrame < ResetBurstWindowFrames)
        {
            IsRecovering = true;
            return false;
        }
        _lastResetFrame = captureFrame;
        return true;
    }

    internal bool OnReferenceFrame(long captureFrame)
    {
        if (!IsRecovering) return false;
        if (_lastStableFrame != captureFrame)
        {
            _lastStableFrame = captureFrame;
            _stableFrames++;
        }
        if (_stableFrames < StableReferenceFrames) return false;
        IsRecovering = false;
        OnMissingReference();
        _lastResetFrame = captureFrame;
        return true;
    }

    internal void OnMissingReference()
    {
        _stableFrames = 0;
        _lastStableFrame = long.MinValue;
    }

    internal void Reset()
    {
        IsRecovering = false;
        _lastResetFrame = long.MinValue;
        OnMissingReference();
    }
}
