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
            Array.Copy(microphone, destination, MicrophoneFrameProcessor.FrameSize);
            return;
        }
        float target = useAec ? 1f : 0f;
        float step = 1f / FadeSamples;
        for (int i = 0; i < MicrophoneFrameProcessor.FrameSize; i++)
        {
            _wet = target > _wet ? Math.Min(target, _wet + step) : Math.Max(target, _wet - step);
            destination[i] = aecOutput[i] * _wet + microphone[i] * (1 - _wet);
        }
    }

    internal void Reset() => _wet = 1f;
}
