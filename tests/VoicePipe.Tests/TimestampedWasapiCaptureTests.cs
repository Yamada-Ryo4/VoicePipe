using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public class TimestampedWasapiCaptureTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RecordingStopped_IsNotRaisedForRequestedCancellation(
        bool cancellationRequested,
        bool expected)
    {
        Assert.Equal(expected, TimestampedWasapiCapture.ShouldRaiseRecordingStopped(cancellationRequested));
    }
}
