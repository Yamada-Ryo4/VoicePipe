namespace VoicePipe.Audio;

internal sealed class AecClockSynchronizer
{
    private readonly object _sync = new();
    private AudioPacketTiming _microphoneTiming;
    private bool _hasMicrophoneTiming;

    internal void UpdateMicrophoneTiming(AudioPacketTiming timing, bool reliable)
    {
        lock (_sync)
        {
            _microphoneTiming = timing;
            _hasMicrophoneTiming = reliable;
        }
    }

    internal bool TryEstimateDelayMs(AudioPacketTiming referenceTiming, out int delayMs)
    {
        lock (_sync)
        {
            delayMs = 0;
            if (!_hasMicrophoneTiming || referenceTiming.QpcPosition100Ns == 0) return false;

            long delta100Ns = unchecked((long)_microphoneTiming.QpcPosition100Ns - (long)referenceTiming.QpcPosition100Ns);
            // 负值意味着参考比麦克风 packet 更新；超过 500ms 则意味着来源跨时钟/积压异常。
            if (delta100Ns < 0 || delta100Ns > 5_000_000) return false;
            delayMs = (int)(delta100Ns / 10_000);
            return true;
        }
    }

    internal void Reset()
    {
        lock (_sync)
        {
            _microphoneTiming = default;
            _hasMicrophoneTiming = false;
        }
    }
}
