using VoicePipe.Services;
using Xunit;

namespace VoicePipe.Tests;

public class AutoStartServiceTests
{
    [Theory]
    [InlineData("\"C:\\Program Files\\VoicePipe\\VoicePipe.exe\" --boot", "C:\\Program Files\\VoicePipe\\VoicePipe.exe")]
    [InlineData("\"C:\\VoicePipe\\VoicePipe.exe\" --boot", "C:\\VoicePipe\\VoicePipe.exe")]
    [InlineData("C:\\VoicePipe\\VoicePipe.exe --boot", "C:\\VoicePipe\\VoicePipe.exe")]
    [InlineData(" \"C:\\Program Files\\VoicePipe\\VoicePipe.exe\" --boot --extra", "C:\\Program Files\\VoicePipe\\VoicePipe.exe")]
    public void ExtractExecutablePath_RoundTripsQuotedRunCommands(string command, string expected)
    {
        Assert.Equal(expected, AutoStartService.ExtractExecutablePath(command));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"unterminated")]
    public void ExtractExecutablePath_RejectsEmptyOrMalformedQuotedCommands(string command)
    {
        Assert.Null(AutoStartService.ExtractExecutablePath(command));
    }
}
