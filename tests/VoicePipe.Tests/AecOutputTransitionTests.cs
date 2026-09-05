using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class AecOutputTransitionTests
{
    [Fact]
    public void MissingReferenceCrossfadeIsBoundedAndNeverMutesNearEnd()
    {
        var transition = new AecOutputTransition();
        var microphone = Enumerable.Repeat(.2f, 480).ToArray();
        var cancelled = Enumerable.Repeat(.02f, 480).ToArray();
        var output = new float[480];
        float previous = .02f;
        for (int frame = 0; frame < 6; frame++)
        {
            transition.Process(microphone, cancelled, output, useAec: false, healthyAecOutput: true);
            foreach (float sample in output)
            {
                Assert.InRange(sample, .02f, .200001f);
                Assert.InRange(sample - previous, -.000001f, .0001f);
                previous = sample;
            }
        }
        Assert.Equal(.2f, output[^1], 5);
        Assert.Equal(0, transition.Wet);
    }

    [Fact]
    public void ResumeCrossfadeDoesNotJumpBackToWet()
    {
        var transition = new AecOutputTransition();
        var mic = Enumerable.Repeat(.2f, 480).ToArray();
        var aec = Enumerable.Repeat(.02f, 480).ToArray();
        var output = new float[480];
        for (int frame = 0; frame < 6; frame++) transition.Process(mic, aec, output, false, true);
        float previous = .2f;
        for (int frame = 0; frame < 6; frame++)
        {
            transition.Process(mic, aec, output, true, true);
            foreach (float sample in output)
            {
                Assert.InRange(previous - sample, -.000001f, .0001f);
                previous = sample;
            }
        }
        Assert.Equal(.02f, output[^1], 5);
    }

    [Fact]
    public void FailedNativeOutputIsNeverCrossfadedIntoMicrophone()
    {
        var transition = new AecOutputTransition();
        var mic = Enumerable.Repeat(.2f, 480).ToArray();
        var invalid = Enumerable.Repeat(float.NaN, 480).ToArray();
        var output = new float[480];
        transition.Process(mic, invalid, output, false, false);
        Assert.Equal(mic, output);
    }
}
