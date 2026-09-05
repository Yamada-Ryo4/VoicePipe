using System.Reflection;
using VoicePipe.Services;
using Xunit;

namespace VoicePipe.Tests;

public class UpdateVersionTests
{
    [Theory]
    [InlineData("1.2.52.1", "1.2.52.1")]
    [InlineData("1.2.53.0", "1.2.53")]
    public void FormatAssemblyVersion_PreservesNonZeroRevisionAndOmitsZeroRevision(
        string assemblyVersion,
        string expected)
    {
        Assert.Equal(expected,
            UpdateService.FormatAssemblyVersion(Version.Parse(assemblyVersion)));
    }

    [Theory]
    [InlineData("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("SHA256:abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd", "ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD")]
    public void NormalizeSha256_AcceptsOnlyGithubDigestFormat(string digest, string expected)
    {
        Assert.Equal(expected, UpdateService.NormalizeSha256(digest));
        Assert.Null(UpdateService.NormalizeSha256("not-a-digest"));
        Assert.Null(UpdateService.NormalizeSha256("sha256:1234"));
    }

    [Fact]
    public void CheckToDownloadContract_AcceptsCanonicalDigestAndRejectsUnverifiedAsset()
    {
        const string canonical = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        var verified = new UpdateCheckResult(true, "1.0.0", "1.0.1",
            "https://github.com/Yamada-Ryo4/VoicePipe/releases/download/v1/VoicePipeSetup.exe", null, null, canonical);
        var unverified = verified with { ExpectedSha256 = null };

        Assert.True(UpdateService.CanDownloadVerified(verified));
        Assert.False(UpdateService.CanDownloadVerified(unverified));
        Assert.True(UpdateService.TryCanonicalSha256(verified.ExpectedSha256, out string normalized));
        Assert.Equal(canonical, normalized);
    }

    [Theory]
    [InlineData("https://github.com/Yamada-Ryo4/VoicePipe/releases/download/v1/VoicePipeSetup.exe", true)]
    [InlineData("https://objects.githubusercontent.com/asset", true)]
    [InlineData("http://github.com/Yamada-Ryo4/VoicePipe/releases/download/v1/VoicePipeSetup.exe", false)]
    [InlineData("https://example.com/VoicePipeSetup.exe", false)]
    [InlineData("file:///C:/Temp/VoicePipeSetup.exe", false)]
    public void GithubInstallerRoutes_RequireHttpsAndAllowedHosts(string url, bool expected)
    {
        Assert.Equal(expected, Uri.TryCreate(url, UriKind.Absolute, out var uri) && UpdateService.IsGithubHost(uri));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1L, true)]
    [InlineData(536870912L, true)]
    [InlineData(0L, false)]
    [InlineData(536870913L, false)]
    public void InstallerSizeBounds_AreEnforced(long? contentLength, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedInstallerSize(contentLength));
    }

    [Theory]
    [InlineData("1.2.52.1", "1.2.52.1", 0)]
    [InlineData("1.2.53", "1.2.53.0", 0)]
    [InlineData("1.2.53.1", "1.2.53", 1)]
    [InlineData("1.2.52.1", "1.2.53", -1)]
    public void CompareVersions_RecognizesRevisionAndMissingSegments(
        string left,
        string right,
        int expectedSign)
    {
        int actual = UpdateService.CompareVersions(left, right);

        Assert.Equal(expectedSign, Math.Sign(actual));
    }
}
