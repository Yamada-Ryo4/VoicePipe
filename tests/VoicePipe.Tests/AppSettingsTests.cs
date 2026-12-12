using System;
using System.IO;
using CsCheck;
using VoicePipe.Core;
using Xunit;

namespace VoicePipe.Tests;

/// <summary>
/// Property 6: Settings persistence round-trip preserves all fields.
/// Validates: Requirements 1.4, 1.8, 2.3, 4.7, 4.8, 5.9
///
/// The path-based persistence entry points are the <c>internal</c> overloads
/// <c>AppSettings.Save(string)</c> / <c>AppSettings.Load(string)</c>, made visible to this
/// assembly via <c>InternalsVisibleTo("VoicePipe.Tests")</c> on the VoicePipe project, so the
/// round-trip targets a real temp file with no reflection.
/// </summary>
public class AppSettingsTests
{
    // ── Field enumeration (full coverage of persisted AppSettings fields) ──
    private const int FieldCount = 37;

    private static object GetField(AppSettings s, int idx) => idx switch
    {
        0 => s.LastAppProcessName,
        1 => s.LastAppPid,
        2 => s.LastMicDeviceId,
        3 => s.AppGain,
        4 => s.MicGain,
        5 => s.MinimizeToTray,
        6 => s.AutoStartPipeline,
        7 => s.Language,
        8 => s.IsDarkTheme,
        9 => s.AutoStartBoot,
        10 => s.NoiseGateEnabled,
        11 => s.NoiseGateThreshold,
        12 => s.MuteHotkey,
        13 => s.PipelineHotkey,
        14 => s.EchoCancellationEnabled,
        15 => s.AecReferenceDeviceId,
        16 => s.AllowAggregateAecReference,
        17 => s.DenoiseStrength,
        18 => s.DenoiseEngineVersion,
        19 => s.MonitorEnabled,
        20 => s.MonitorApp,
        21 => s.MonitorMic,
        22 => s.MonitorDeviceId,
        23 => s.MonitorGain,
        24 => s.StartMinimized,
        25 => s.ShowSpectrum,
        26 => s.FirstRunDone,
        27 => s.AutoCheckUpdate,
        28 => s.MonitorExpanded,
        29 => s.NoiseGateExpanded,
        30 => s.MicPassthrough,
        31 => s.LastWasRunning,
        32 => s.LastWasMicPassthrough,
        33 => s.ProxyMode,
        34 => s.ProxyHttpAddr,
        35 => s.ProxySocksAddr,
        36 => s.ProxyUrlPrefix,
        _ => throw new ArgumentOutOfRangeException(nameof(idx)),
    };

    /// <summary>Copies the field at <paramref name="idx"/> from <paramref name="src"/> into <paramref name="dst"/>.</summary>
    private static void CopyField(AppSettings dst, AppSettings src, int idx)
    {
        switch (idx)
        {
            case 0: dst.LastAppProcessName = src.LastAppProcessName; break;
            case 1: dst.LastAppPid = src.LastAppPid; break;
            case 2: dst.LastMicDeviceId = src.LastMicDeviceId; break;
            case 3: dst.AppGain = src.AppGain; break;
            case 4: dst.MicGain = src.MicGain; break;
            case 5: dst.MinimizeToTray = src.MinimizeToTray; break;
            case 6: dst.AutoStartPipeline = src.AutoStartPipeline; break;
            case 7: dst.Language = src.Language; break;
            case 8: dst.IsDarkTheme = src.IsDarkTheme; break;
            case 9: dst.AutoStartBoot = src.AutoStartBoot; break;
            case 10: dst.NoiseGateEnabled = src.NoiseGateEnabled; break;
            case 11: dst.NoiseGateThreshold = src.NoiseGateThreshold; break;
            case 12: dst.MuteHotkey = src.MuteHotkey; break;
            case 13: dst.PipelineHotkey = src.PipelineHotkey; break;
            case 14: dst.EchoCancellationEnabled = src.EchoCancellationEnabled; break;
            case 15: dst.AecReferenceDeviceId = src.AecReferenceDeviceId; break;
            case 16: dst.AllowAggregateAecReference = src.AllowAggregateAecReference; break;
            case 17: dst.DenoiseStrength = src.DenoiseStrength; break;
            case 18: dst.DenoiseEngineVersion = src.DenoiseEngineVersion; break;
            case 19: dst.MonitorEnabled = src.MonitorEnabled; break;
            case 20: dst.MonitorApp = src.MonitorApp; break;
            case 21: dst.MonitorMic = src.MonitorMic; break;
            case 22: dst.MonitorDeviceId = src.MonitorDeviceId; break;
            case 23: dst.MonitorGain = src.MonitorGain; break;
            case 24: dst.StartMinimized = src.StartMinimized; break;
            case 25: dst.ShowSpectrum = src.ShowSpectrum; break;
            case 26: dst.FirstRunDone = src.FirstRunDone; break;
            case 27: dst.AutoCheckUpdate = src.AutoCheckUpdate; break;
            case 28: dst.MonitorExpanded = src.MonitorExpanded; break;
            case 29: dst.NoiseGateExpanded = src.NoiseGateExpanded; break;
            case 30: dst.MicPassthrough = src.MicPassthrough; break;
            case 31: dst.LastWasRunning = src.LastWasRunning; break;
            case 32: dst.LastWasMicPassthrough = src.LastWasMicPassthrough; break;
            case 33: dst.ProxyMode = src.ProxyMode; break;
            case 34: dst.ProxyHttpAddr = src.ProxyHttpAddr; break;
            case 35: dst.ProxySocksAddr = src.ProxySocksAddr; break;
            case 36: dst.ProxyUrlPrefix = src.ProxyUrlPrefix; break;
            default: throw new ArgumentOutOfRangeException(nameof(idx));
        }
    }

    private static bool FieldEqual(AppSettings a, AppSettings b, int idx) => Equals(GetField(a, idx), GetField(b, idx));

    private static bool AllFieldsEqual(AppSettings a, AppSettings b)
    {
        for (int i = 0; i < FieldCount; i++)
            if (!FieldEqual(a, b, i)) return false;
        return true;
    }

    private static AppSettings Clone(AppSettings s) => new()
    {
        LastAppProcessName = s.LastAppProcessName,
        LastAppPid = s.LastAppPid,
        LastMicDeviceId = s.LastMicDeviceId,
        AppGain = s.AppGain,
        MicGain = s.MicGain,
        MinimizeToTray = s.MinimizeToTray,
        AutoStartPipeline = s.AutoStartPipeline,
        Language = s.Language,
        IsDarkTheme = s.IsDarkTheme,
        AutoStartBoot = s.AutoStartBoot,
        NoiseGateEnabled = s.NoiseGateEnabled,
        NoiseGateThreshold = s.NoiseGateThreshold,
        MuteHotkey = s.MuteHotkey,
        PipelineHotkey = s.PipelineHotkey,
        EchoCancellationEnabled = s.EchoCancellationEnabled,
        AecReferenceDeviceId = s.AecReferenceDeviceId,
        AllowAggregateAecReference = s.AllowAggregateAecReference,
        DenoiseStrength = s.DenoiseStrength,
        DenoiseEngineVersion = s.DenoiseEngineVersion,
        MonitorEnabled = s.MonitorEnabled,
        MonitorApp = s.MonitorApp,
        MonitorMic = s.MonitorMic,
        MonitorDeviceId = s.MonitorDeviceId,
        MonitorGain = s.MonitorGain,
        StartMinimized = s.StartMinimized,
        ShowSpectrum = s.ShowSpectrum,
        FirstRunDone = s.FirstRunDone,
        AutoCheckUpdate = s.AutoCheckUpdate,
        MonitorExpanded = s.MonitorExpanded,
        NoiseGateExpanded = s.NoiseGateExpanded,
        MicPassthrough = s.MicPassthrough,
        LastWasRunning = s.LastWasRunning,
        LastWasMicPassthrough = s.LastWasMicPassthrough,
        ProxyMode = s.ProxyMode,
        ProxyHttpAddr = s.ProxyHttpAddr,
        ProxySocksAddr = s.ProxySocksAddr,
        ProxyUrlPrefix = s.ProxyUrlPrefix,
    };

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best-effort temp cleanup */ }
    }

    // ── Generators ──

    // Realistic-but-varied strings (process names, device ids, proxy addresses), including empty.
    // Alphanumeric chars keep the JSON round-trip lossless (no unpaired-surrogate edge cases).
    private static readonly Gen<string> GenStr = Gen.String[Gen.Char.AlphaNumeric, 0, 16];

    // Whitelisted language tags & proxy modes matching AppSettings.NormalizeAndMigrate invariants.
    private static readonly string[] ValidLanguages = { "zh-CN", "zh-TW", "en-US", "ja-JP", "ko-KR" };
    private static readonly string[] ValidProxyModes = { "none", "http", "socks5", "urlprefix" };

    private static readonly Gen<string> GenLanguage =
        from i in Gen.Int[0, ValidLanguages.Length - 1]
        select ValidLanguages[i];

    private static readonly Gen<string> GenProxyMode =
        from i in Gen.Int[0, ValidProxyModes.Length - 1]
        select ValidProxyModes[i];

    // Finite, non-negative gains/thresholds in a reasonable range; JSON round-trips these exactly.
    private static readonly Gen<float> GenGain = Gen.Float[0f, 4f];
    private static readonly Gen<float> GenUnitFloat = Gen.Float[0f, 1f];

    // Random hotkeys: modifiers across the MOD_* power set (0..15), key across the VK ushort range.
    private static readonly Gen<HotkeyBinding> GenHotkey =
        Gen.Select(Gen.Int[0, 15], Gen.Int[0, 65535], (m, k) => new HotkeyBinding((uint)m, (uint)k));

    private sealed record CorePart(
        string LastApp, int Pid, string MicId, float AppGain, float MicGain,
        bool MinimizeToTray, bool AutoStartPipeline, string Language, bool IsDarkTheme, bool AutoStartBoot);

    private sealed record AudioPart(
        bool GateEnabled, float GateThreshold, float DenoiseStrength, int DenoiseEngineVersion,
        HotkeyBinding MuteHotkey, HotkeyBinding PipelineHotkey,
        bool EchoCancellationEnabled, string AecRefId, bool AllowAggregateAec);

    private sealed record MonitorUiPart(
        bool MonitorEnabled, bool MonitorApp, bool MonitorMic, string MonitorDeviceId, float MonitorGain,
        bool StartMinimized, bool ShowSpectrum, bool FirstRunDone, bool AutoCheckUpdate,
        bool MonitorExpanded, bool NoiseGateExpanded, bool MicPassthrough,
        bool LastWasRunning, bool LastWasMicPassthrough);

    private sealed record ProxyPart(string ProxyMode, string HttpAddr, string SocksAddr, string UrlPrefix);

    private static readonly Gen<CorePart> GenCorePart =
        from lastApp in GenStr
        from pid in Gen.Int
        from micId in GenStr
        from appGain in GenGain
        from micGain in GenGain
        from minimizeToTray in Gen.Bool
        from autoStartPipeline in Gen.Bool
        from language in GenLanguage
        from isDarkTheme in Gen.Bool
        from autoStartBoot in Gen.Bool
        select new CorePart(lastApp, pid, micId, appGain, micGain, minimizeToTray, autoStartPipeline, language, isDarkTheme, autoStartBoot);

    private static readonly Gen<AudioPart> GenAudioPart =
        from gateEnabled in Gen.Bool
        from gateThreshold in GenGain
        from denoiseStrength in GenUnitFloat
        from engineVersion in Gen.Int[AppSettings.CurrentDenoiseEngineVersion, AppSettings.CurrentDenoiseEngineVersion + 2]
        from muteHotkey in GenHotkey
        from pipelineHotkey in GenHotkey
        from echoCancellationEnabled in Gen.Bool
        from aecReferenceDeviceId in GenStr
        from allowAggregateAecReference in Gen.Bool
        select new AudioPart(gateEnabled, gateThreshold, denoiseStrength, engineVersion, muteHotkey, pipelineHotkey, echoCancellationEnabled, aecReferenceDeviceId, allowAggregateAecReference);

    private static readonly Gen<MonitorUiPart> GenMonitorUiPart =
        from monitorEnabled in Gen.Bool
        from monitorApp in Gen.Bool
        from monitorMic in Gen.Bool
        from monitorDeviceId in GenStr
        from monitorGain in GenGain
        from startMinimized in Gen.Bool
        from showSpectrum in Gen.Bool
        from firstRunDone in Gen.Bool
        from autoCheckUpdate in Gen.Bool
        from monitorExpanded in Gen.Bool
        from noiseGateExpanded in Gen.Bool
        from micPassthrough in Gen.Bool
        from lastWasRunning in Gen.Bool
        from lastWasMicPassthrough in Gen.Bool
        select new MonitorUiPart(
            monitorEnabled, monitorApp, monitorMic, monitorDeviceId, monitorGain,
            startMinimized, showSpectrum, firstRunDone, autoCheckUpdate,
            monitorExpanded, noiseGateExpanded, micPassthrough, lastWasRunning, lastWasMicPassthrough);

    private static readonly Gen<ProxyPart> GenProxyPart =
        from mode in GenProxyMode
        from httpAddr in GenStr
        from socksAddr in GenStr
        from urlPrefix in GenStr
        select new ProxyPart(mode, httpAddr, socksAddr, urlPrefix);

    private static readonly Gen<AppSettings> GenSettings =
        from core in GenCorePart
        from audio in GenAudioPart
        from ui in GenMonitorUiPart
        from proxy in GenProxyPart
        select new AppSettings
        {
            LastAppProcessName = core.LastApp,
            LastAppPid = core.Pid,
            LastMicDeviceId = core.MicId,
            AppGain = core.AppGain,
            MicGain = core.MicGain,
            MinimizeToTray = core.MinimizeToTray,
            AutoStartPipeline = core.AutoStartPipeline,
            Language = core.Language,
            IsDarkTheme = core.IsDarkTheme,
            AutoStartBoot = core.AutoStartBoot,
            NoiseGateEnabled = audio.GateEnabled,
            NoiseGateThreshold = audio.GateThreshold,
            DenoiseStrength = audio.DenoiseStrength,
            DenoiseEngineVersion = audio.DenoiseEngineVersion,
            MuteHotkey = audio.MuteHotkey,
            PipelineHotkey = audio.PipelineHotkey,
            EchoCancellationEnabled = audio.EchoCancellationEnabled,
            AecReferenceDeviceId = audio.AecRefId,
            AllowAggregateAecReference = audio.AllowAggregateAec,
            MonitorEnabled = ui.MonitorEnabled,
            MonitorApp = ui.MonitorApp,
            MonitorMic = ui.MonitorMic,
            MonitorDeviceId = ui.MonitorDeviceId,
            MonitorGain = ui.MonitorGain,
            StartMinimized = ui.StartMinimized,
            ShowSpectrum = ui.ShowSpectrum,
            FirstRunDone = ui.FirstRunDone,
            AutoCheckUpdate = ui.AutoCheckUpdate,
            MonitorExpanded = ui.MonitorExpanded,
            NoiseGateExpanded = ui.NoiseGateExpanded,
            MicPassthrough = ui.MicPassthrough,
            LastWasRunning = ui.LastWasRunning,
            LastWasMicPassthrough = ui.LastWasMicPassthrough,
            ProxyMode = proxy.ProxyMode,
            ProxyHttpAddr = proxy.HttpAddr,
            ProxySocksAddr = proxy.SocksAddr,
            ProxyUrlPrefix = proxy.UrlPrefix,
        };

    [Fact]
    public void SettingsPersistenceRoundTrip()
    {
        // Feature: settings-and-audio-features, Property 6: For any AppSettings, Load(Save(s)) == s field-for-field; updating one field leaves others unchanged

        // Part 1 — full round-trip: Load(Save(s)) equals s field-for-field.
        GenSettings.Sample(original =>
        {
            string path = Path.GetTempFileName();
            try
            {
                original.Save(path);
                AppSettings loaded = AppSettings.Load(path);
                return AllFieldsEqual(original, loaded);
            }
            finally
            {
                TryDelete(path);
            }
        }, iter: 100);

        // Part 2 — single-field-update corollary: changing exactly one field then persisting
        // leaves every other field equal to the baseline (and preserves the changed field).
        Gen.Select(GenSettings, GenSettings, Gen.Int[0, FieldCount - 1])
            .Sample((baseline, source, idx) =>
            {
                AppSettings modified = Clone(baseline);
                CopyField(modified, source, idx);

                string path = Path.GetTempFileName();
                try
                {
                    modified.Save(path);
                    AppSettings loaded = AppSettings.Load(path);

                    // Round-trip preserves the modified instance exactly.
                    if (!AllFieldsEqual(modified, loaded)) return false;

                    // Only the updated field may differ from the baseline.
                    for (int j = 0; j < FieldCount; j++)
                        if (j != idx && !FieldEqual(baseline, loaded, j)) return false;

                    // The updated field reflects the new value.
                    return FieldEqual(loaded, source, idx);
                }
                finally
                {
                    TryDelete(path);
                }
            }, iter: 100);
    }

    /// <summary>
    /// Deterministic example complementing the property: the default <see cref="AppSettings"/>
    /// round-trips through the path-based Save/Load with every field preserved.
    /// </summary>
    [Fact]
    public void Load_RecoversLastKnownGoodBackup_WhenPrimaryIsCorrupt()
    {
        string path = Path.GetTempFileName();
        string backup = path + ".bak";
        try
        {
            var first = new AppSettings { AppGain = 0.42f, AecReferenceDeviceId = "reference-a" };
            first.Save(path);
            var second = new AppSettings { AppGain = 0.84f, AecReferenceDeviceId = "reference-b" };
            second.Save(path); // retains first as backup through atomic replacement
            File.WriteAllText(path, "{ invalid json");

            AppSettings recovered = AppSettings.Load(path);
            Assert.Equal(first.AppGain, recovered.AppGain);
            Assert.Equal(first.AecReferenceDeviceId, recovered.AecReferenceDeviceId);
        }
        finally
        {
            TryDelete(path);
            TryDelete(backup);
        }
    }

    [Fact]
    public void DefaultSettings_RoundTrips()
    {
        var original = new AppSettings();
        string path = Path.GetTempFileName();
        try
        {
            original.Save(path);
            AppSettings loaded = AppSettings.Load(path);
            Assert.True(AllFieldsEqual(original, loaded));
        }
        finally
        {
            TryDelete(path);
        }
    }
}
