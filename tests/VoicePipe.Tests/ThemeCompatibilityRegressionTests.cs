using System;
using System.IO;
using VoicePipe.Bootstrapper;
using Xunit;

namespace VoicePipe.Tests;

public class ThemeCompatibilityRegressionTests
{
    private static string SourceFile(params string[] pathSegments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "VoicePipe", Path.Combine(pathSegments));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate source file: {Path.Combine(pathSegments)}");
    }

    [Theory]
    [InlineData(10, 0, 19040, false)]
    [InlineData(10, 0, 19041, true)]
    [InlineData(10, 0, 19045, true)]
    public void SupportedWindowsVersion_UsesTheTargetPlatformPrerequisite(
        int major,
        int minor,
        int build,
        bool expected)
    {
        Assert.Equal(expected, DependencyChecker.IsSupportedWindowsVersion(new Version(major, minor, build)));
    }

    [Fact]
    public void Startup_DoesNotInferLoopbackOrAecAvailabilityFromBuild19045()
    {
        string appSource = File.ReadAllText(SourceFile("App.xaml.cs"));
        string dependencySource = File.ReadAllText(SourceFile("Bootstrapper", "DependencyChecker.cs"));

        Assert.DoesNotContain("ApplicationLoopbackSupported", appSource);
        Assert.DoesNotContain("microphone-only mode", appSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AEC reference capture will be unavailable", appSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("20348", dependencySource, StringComparison.Ordinal);
        Assert.Contains("MinimumWindowsVersion = new(10, 0, 19041)", dependencySource, StringComparison.Ordinal);
    }

    [Fact]
    public void AecReferenceCombo_UsesTheSameThemeResourcesAsMonitorCombo()
    {
        string xaml = File.ReadAllText(SourceFile("UI", "MainWindow.xaml"));
        const string aecComboMarker = "SelectedItem=\"{Binding SelectedAecReferenceDevice, Mode=TwoWay}\"";
        int markerIndex = xaml.IndexOf(aecComboMarker, StringComparison.Ordinal);

        Assert.True(markerIndex >= 0, "The AEC reference-device ComboBox was not found.");
        string aecCombo = xaml.Substring(markerIndex, Math.Min(900, xaml.Length - markerIndex));

        Assert.Contains("Foreground=\"{DynamicResource TextPrimaryBrush}\"", aecCombo, StringComparison.Ordinal);
        Assert.Contains("Background=\"{DynamicResource BgCardBrush}\"", aecCombo, StringComparison.Ordinal);
        Assert.Contains("<ComboBox.ItemContainerStyle>", aecCombo, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{DynamicResource TextPrimaryBrush}\"/>", aecCombo, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Background\" Value=\"{DynamicResource BgCardBrush}\"/>", aecCombo, StringComparison.Ordinal);
    }
}
