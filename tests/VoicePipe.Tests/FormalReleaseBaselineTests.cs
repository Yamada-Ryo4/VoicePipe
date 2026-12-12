using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace VoicePipe.Tests;

public sealed class FormalReleaseBaselineTests
{
    private static readonly string[] AudioSourcePaths =
    {
        "AecClockSynchronizer.cs", "AecDelayStabilizer.cs", "AecDiagnostics.cs",
        "AecOutputTransition.cs", "AecReferenceSourceSelector.cs", "AggregateCaptureLifecycle.cs",
        "AudioFormat.cs", "AudioLifecycleGate.cs", "AudioMixEngine.cs",
        "CrossCorrelationDelayEstimator.cs", "DelayedReferenceCorrelationAnalyzer.cs", "DoubleTalkDetector.cs",
        "EndpointMetadataReader.cs", "LoopbackCapturer.cs", "MicCapturer.cs", "MicrophoneFrameProcessor.cs",
        "MonitorOutput.cs", "NoiseGate.cs", "PeakMonitor.cs", "ProcessEnumerator.cs",
        "RenderReferenceCapturer.cs", "RenderReferenceChannel.cs", "RenderReferenceModels.cs", "RingBuffer.cs",
        "SpectrumAnalyzer.cs", "SpeexAecProcessor.cs", "StreamingLinearResampler.cs",
        "SystemRenderReferenceManager.cs", "TimestampedWasapiCapture.cs", "VirtualMicWriter.cs",
        "WaveformAnalyzer.cs", "WebRtcAecProcessor.cs"
    };

    private static readonly HashSet<string> ReferenceRecoverySources = new(StringComparer.Ordinal)
    {
        "AecDiagnostics.cs", "AecOutputTransition.cs", "AudioLifecycleGate.cs", "AudioMixEngine.cs",
        "EndpointMetadataReader.cs", "LoopbackCapturer.cs", "MicCapturer.cs", "MicrophoneFrameProcessor.cs",
        "MonitorOutput.cs", "PeakMonitor.cs", "RenderReferenceCapturer.cs", "RenderReferenceChannel.cs",
        "RenderReferenceModels.cs", "RingBuffer.cs", "SpectrumAnalyzer.cs", "SpeexAecProcessor.cs", "SystemRenderReferenceManager.cs",
        "TimestampedWasapiCapture.cs", "VirtualMicWriter.cs", "WebRtcAecProcessor.cs"
    };

    [Fact]
    public void UnchangedAudioSourcesStillMatchFinal154Baseline()
    {
        string root = FindRepositoryRoot();
        string manifestPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio-source-baseline-hashes.json");
        if (!File.Exists(manifestPath))
            manifestPath = Path.Combine(root, "tests", "VoicePipe.Tests", "Fixtures", "audio-source-baseline-hashes.json");

        Assert.True(File.Exists(manifestPath), $"Public Audio baseline manifest not found: {manifestPath}");
        var manifest = JsonSerializer.Deserialize<PublicBaselineManifest>(File.ReadAllText(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(manifest);
        Assert.Equal("1.2.54", manifest!.Baseline);

        foreach (string fileName in AudioSourcePaths.Where(name => !ReferenceRecoverySources.Contains(name)))
        {
            Assert.True(manifest.Files.TryGetValue(fileName, out string? expectedHash), $"Manifest lacks Audio/{fileName}");
            string sourcePath = Path.Combine(root, "src", "VoicePipe", "Audio", fileName);
            Assert.True(File.Exists(sourcePath), $"Audio source missing: {sourcePath}");
            string text = File.ReadAllText(sourcePath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            text = text.Replace("\r\n", "\n").Replace("\r", "\n");
            string actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            Assert.Equal(expectedHash, actualHash);
        }
    }

    [Fact]
    public void WithdrawnAudioExperimentsAreAbsentAndVersionAndPackagingGuardsMatch158()
    {
        string root = FindRepositoryRoot();
        string sourceRoot = Path.Combine(root, "src", "VoicePipe");
        var sourceFiles = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));
        string source = string.Join("\n", sourceFiles.Select(File.ReadAllText));
        Assert.DoesNotContain("MatchedNearEndPath", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AudioDiagnosticDemand", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DiagnosticLogCadence", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BackgroundWorkPolicy", source, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(sourceRoot, "Audio", "DeepFilterNetFrameProcessor.cs")));
        Assert.False(File.Exists(Path.Combine(sourceRoot, "Audio", "RnnoiseFrameProcessor.cs")));

        string projectPath = Path.Combine(sourceRoot, "VoicePipe.csproj");
        var projectXml = XDocument.Load(projectPath);
        string? version = projectXml.Descendants("Version").FirstOrDefault()?.Value;
        string? asmVersion = projectXml.Descendants("AssemblyVersion").FirstOrDefault()?.Value;
        string? fileVersion = projectXml.Descendants("FileVersion").FirstOrDefault()?.Value;
        Assert.Equal("1.2.58", version);
        Assert.Equal("1.2.58.0", asmVersion);
        Assert.Equal("1.2.58.0", fileVersion);

        string[] requiredNativeAssets =
        {
            @"native\speexdsp.dll",
            @"native\deepfilter.dll",
            @"native\vcruntime140.dll",
            @"native\DeepFilterNet3_onnx.tar.gz",
            @"native\DEEPFILTERNET_NOTICE.txt",
        };
        var noneItems = projectXml.Descendants("None").ToList();
        var verifyTarget = projectXml.Descendants("Target")
            .FirstOrDefault(t => string.Equals(t.Attribute("Name")?.Value, "VerifyRequiredNativeAssets", StringComparison.Ordinal));
        Assert.NotNull(verifyTarget);
        var errorConditions = verifyTarget!.Elements("Error")
            .Select(e => e.Attribute("Condition")?.Value ?? "")
            .ToList();
        foreach (string asset in requiredNativeAssets)
        {
            var item = noneItems.FirstOrDefault(n => string.Equals(n.Attribute("Include")?.Value, asset, StringComparison.Ordinal));
            Assert.NotNull(item);
            Assert.Equal("PreserveNewest", item!.Element("CopyToOutputDirectory")?.Value);
            Assert.Equal("PreserveNewest", item.Element("CopyToPublishDirectory")?.Value);
            Assert.Contains(errorConditions, c => c.Contains($"!Exists('{asset}')", StringComparison.Ordinal));
        }

        string[] activeIssLines = File.ReadAllLines(Path.Combine(root, "VoicePipe.iss"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith(';'))
            .ToArray();
        string activeIss = string.Join("\n", activeIssLines);

        Assert.Contains("#define AppVersion   \"1.2.58\"", activeIss, StringComparison.Ordinal);
        Assert.Contains("Excludes: \"logs\\*,rnnoise.dll\"", activeIss, StringComparison.Ordinal);
        Assert.DoesNotContain("Excludes: \"logs\\*;rnnoise.dll\"", activeIss, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivilegesRequiredOverridesAllowed", activeIss, StringComparison.Ordinal);
        Assert.Contains("FileExists(PublishAbs + \"\\rnnoise.dll\")", activeIss, StringComparison.Ordinal);
        Assert.Contains("FileExists(PublishAbs + \"\\DEEPFILTERNET_NOTICE.txt\")", activeIss, StringComparison.Ordinal);
        Assert.Contains("FileExists(PublishAbs + \"\\webrtc-apm.dll\")", activeIss, StringComparison.Ordinal);
        Assert.Contains("GetVersionNumbersString(PublishAbs + \"\\\" + AppExeName)", activeIss, StringComparison.Ordinal);
        Assert.Contains("GetVersionNumbersString(PublishAbs + \"\\VoicePipe.dll\")", activeIss, StringComparison.Ordinal);
        Assert.True(activeIssLines.Count(l => l.StartsWith("#error ", StringComparison.Ordinal)) >= 5,
            "VoicePipe.iss must enforce active (non-commented) #error guards for binaries, native assets, notice/webrtc-apm, rnnoise, and exact versions.");
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "VoicePipe", "VoicePipe.csproj")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate repository root from test output directory.");
    }

    private sealed record PublicBaselineManifest(string Baseline, Dictionary<string, string> Files);
}
