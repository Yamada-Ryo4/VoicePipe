namespace VoicePipe.Audio;

/// <summary>Crossfades a healthy AEC output to/from dry capture without muting the microphone.</summary>
internal sealed class AecOutputTransition
{
    internal const int FadeSamples = AudioFormat.SampleRate / 20; // 50 ms
    private float _wet = 1f;

    internal float Wet => _wet;

    internal void Process(float[] microphone, float[] aecOutput, float[] destination,
        bool useAec, bool healthyAecOutput)
    {
        if (!healthyAecOutput)
        {
            _wet = 0;
            CopySanitized(microphone, destination);
            return;
        }
        float target = useAec ? 1f : 0f;
        if (_wet == target)
        {
            if (useAec)
            {
                for (int i = 0; i < MicrophoneFrameProcessor.FrameSize; i++)
                {
                    float mic = float.IsFinite(microphone[i]) ? microphone[i] : 0f;
                    float aec = aecOutput[i];
                    destination[i] = float.IsFinite(aec) ? aec : mic;
                }
            }
            else
            {
                CopySanitized(microphone, destination);
            }
            return;
        }
        float step = 1f / FadeSamples;
        for (int i = 0; i < MicrophoneFrameProcessor.FrameSize; i++)
        {
            _wet = target > _wet ? Math.Min(target, _wet + step) : Math.Max(target, _wet - step);
            float mic = float.IsFinite(microphone[i]) ? microphone[i] : 0f;
            float aec = aecOutput[i];
            destination[i] = float.IsFinite(aec) ? aec * _wet + mic * (1 - _wet) : mic;
        }
    }

    private static void CopySanitized(float[] source, float[] destination)
    {
        for (int i = 0; i < MicrophoneFrameProcessor.FrameSize; i++)
        {
            float s = source[i];
            destination[i] = float.IsFinite(s) ? s : 0f;
        }
    }

    internal void Reset(bool startWet = false) => _wet = startWet ? 1f : 0f;
}
