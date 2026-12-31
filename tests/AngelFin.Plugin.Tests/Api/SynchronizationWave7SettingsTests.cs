using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

public sealed class SynchronizationWave7SettingsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _syncDir;
    private readonly ISynchronizationStore? _priorStore;
    private readonly IFilterSynchronizationService? _priorService;
    private readonly SynchronizationAnalysisQueue? _priorQueue;
    private readonly SynchronizationAnalysisStatsStore? _priorStats;

    public SynchronizationWave7SettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-w7-settings-tests", Guid.NewGuid().ToString("N"));
        _syncDir = Path.Combine(_dir, "synchronization");
        Directory.CreateDirectory(_syncDir);

        _priorStore = AngelFinRuntime.SynchronizationStore;
        _priorService = AngelFinRuntime.SynchronizationService;
        _priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
        _priorStats = AngelFinRuntime.SynchronizationAnalysisStats;

        var store = new JsonSynchronizationStore(_syncDir);
        AngelFinRuntime.SynchronizationStore = store;
        AngelFinRuntime.SynchronizationService = new FilterSynchronizationService(store);
        AngelFinRuntime.SynchronizationAnalysisQueue = new SynchronizationAnalysisQueue(_syncDir);
        AngelFinRuntime.SynchronizationAnalysisStats = new SynchronizationAnalysisStatsStore(_syncDir);
    }

    public void Dispose()
    {
        AngelFinRuntime.SynchronizationStore = _priorStore;
        AngelFinRuntime.SynchronizationService = _priorService;
        AngelFinRuntime.SynchronizationAnalysisQueue = _priorQueue;
        AngelFinRuntime.SynchronizationAnalysisStats = _priorStats;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static AngelFinSynchronizationController NewController() =>
        new()
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static JsonElement JsonOf(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement.Clone();
    }

    [Fact]
    public void Settings_Defaults_AreAutomaticMode()
    {
        var settings = new SynchronizationSettings().Clamp();

        Assert.Equal("automatic", settings.Mode);
        Assert.Equal(0.75, settings.MinConfidence);
        Assert.Equal(30_000, settings.MaxAutomaticOffsetMs);
        Assert.Equal(0.06, settings.MaxAutomaticScaleDelta);
        Assert.True(settings.Enabled);
        Assert.False(settings.ReportOnly);
        Assert.True(settings.AutoAnalyzeOnDownload);
        Assert.True(settings.AutoAnalyzeOnMatch);
        Assert.True(settings.AutoAcceptBinding);
        Assert.True(settings.AutoApplyHighConfidence);
        Assert.True(settings.EnableDriftCorrection);
    }

    [Theory]
    [InlineData("off", false, true, false, false, false, false, false)]
    [InlineData("analyze", true, true, false, true, true, false, true)]
    [InlineData("automatic", true, false, true, true, true, true, true)]
    public void ApplyModePreset_MapsAllThreeModes(
        string mode,
        bool enabled,
        bool reportOnly,
        bool autoApply,
        bool autoAnalyzeDownload,
        bool autoAnalyzeMatch,
        bool autoAcceptBinding,
        bool driftCorrection)
    {
        var settings = new SynchronizationSettings
        {
            Mode = mode,
            Enabled = !enabled,
            ReportOnly = !reportOnly,
            AutoApplyHighConfidence = !autoApply,
            AutoAnalyzeOnDownload = !autoAnalyzeDownload,
            AutoAnalyzeOnMatch = !autoAnalyzeMatch,
            AutoAcceptBinding = !autoAcceptBinding,
            EnableDriftCorrection = !driftCorrection
        };

        settings.ApplyModePreset();

        Assert.Equal(mode, settings.Mode);
        Assert.Equal(enabled, settings.Enabled);
        Assert.Equal(reportOnly, settings.ReportOnly);
        Assert.Equal(autoApply, settings.AutoApplyHighConfidence);
        Assert.Equal(autoAnalyzeDownload, settings.AutoAnalyzeOnDownload);
        Assert.Equal(autoAnalyzeMatch, settings.AutoAnalyzeOnMatch);
        Assert.Equal(autoAcceptBinding, settings.AutoAcceptBinding);
        Assert.Equal(driftCorrection, settings.EnableDriftCorrection);
    }

    [Fact]
    public void ClampAndCopy_RoundTrip_ModeAndNewSwitches()
    {
        var settings = new SynchronizationSettings
        {
            Mode = "analyze",
            AutoAnalyzeOnMatch = false,
            AutoAcceptBinding = false,
            MinConfidence = 0.65
        }.Clamp();

        Assert.Equal("analyze", settings.Mode);
        Assert.False(settings.AutoAnalyzeOnMatch);
        Assert.False(settings.AutoAcceptBinding);
        Assert.Equal(0.65, settings.MinConfidence);

        var copy = settings.Copy();
        copy.Mode = "off";
        copy.AutoAnalyzeOnMatch = true;
        copy.AutoAcceptBinding = true;
        Assert.Equal("analyze", settings.Mode);
        Assert.False(settings.AutoAnalyzeOnMatch);
        Assert.False(settings.AutoAcceptBinding);
        Assert.Equal("off", copy.Mode);

        var normalized = new SynchronizationSettings { Mode = "bogus", ReportOnly = true }.Clamp();
        Assert.Equal("automatic", normalized.Mode);
        Assert.False(normalized.ReportOnly);
    }

    [Fact]
    public void LegacySettingsWithoutMode_MigrateToAutomatic()
    {
        File.WriteAllText(
            Path.Combine(_syncDir, "settings.json"),
            """
            {
              "enabled": true,
              "reportOnly": true,
              "autoAnalyzeOnDownload": false,
              "autoApplyHighConfidence": false,
              "enableDriftCorrection": false,
              "minConfidence": 0.8,
              "algorithmVersion": 1,
              "settingsVersion": 1
            }
            """);

        var settings = new JsonSynchronizationSettingsStoreLoader(_syncDir).Load();

        Assert.Equal("automatic", settings.Mode);
        Assert.True(settings.Enabled);
        Assert.False(settings.ReportOnly);
        Assert.True(settings.AutoAnalyzeOnDownload);
        Assert.True(settings.AutoAnalyzeOnMatch);
        Assert.True(settings.AutoAcceptBinding);
        Assert.True(settings.AutoApplyHighConfidence);
        Assert.True(settings.EnableDriftCorrection);
        Assert.Equal(1, settings.AlgorithmVersion);
        Assert.Equal(1, settings.SettingsVersion);
    }

    [Fact]
    public void ExplicitMode_IsNotOverriddenOnLoad()
    {
        File.WriteAllText(
            Path.Combine(_syncDir, "settings.json"),
            """
            {
              "mode": "analyze",
              "enabled": false,
              "reportOnly": false,
              "autoAnalyzeOnMatch": false,
              "autoAcceptBinding": false,
              "minConfidence": 0.8,
              "algorithmVersion": 1,
              "settingsVersion": 1
            }
            """);

        var settings = new JsonSynchronizationSettingsStoreLoader(_syncDir).Load();

        Assert.Equal("analyze", settings.Mode);
        Assert.False(settings.Enabled);
        Assert.False(settings.ReportOnly);
        Assert.False(settings.AutoAnalyzeOnMatch);
        Assert.False(settings.AutoAcceptBinding);
        Assert.Equal(0.8, settings.MinConfidence);
    }

    [Fact]
    public void SaveSettingsCore_AppliesModePreset_ThenExplicitOverrides()
    {
        var controller = NewController();

        var offRoot = JsonOf(controller.SaveSettingsCore(
            new AngelFinSynchronizationController.SynchronizationSettingsPatch { Mode = "off" }));
        Assert.True(offRoot.GetProperty("ok").GetBoolean());
        var off = AngelFinRuntime.SynchronizationStore!.LoadSettings();
        Assert.Equal("off", off.Mode);
        Assert.False(off.Enabled);
        Assert.True(off.ReportOnly);
        Assert.False(off.AutoApplyHighConfidence);
        Assert.False(off.AutoAnalyzeOnDownload);
        Assert.False(off.AutoAnalyzeOnMatch);
        Assert.False(off.AutoAcceptBinding);
        Assert.False(off.EnableDriftCorrection);

        var patched = JsonOf(controller.SaveSettingsCore(
            new AngelFinSynchronizationController.SynchronizationSettingsPatch
            {
                Mode = "automatic",
                ReportOnly = true,
                AutoAcceptBinding = false
            }));
        Assert.True(patched.GetProperty("ok").GetBoolean());
        var stored = AngelFinRuntime.SynchronizationStore!.LoadSettings();
        Assert.Equal("automatic", stored.Mode);
        Assert.True(stored.Enabled);
        Assert.True(stored.ReportOnly); // explicit override wins over preset
        Assert.True(stored.AutoApplyHighConfidence);
        Assert.False(stored.AutoAcceptBinding); // explicit override
        Assert.True(stored.AutoAnalyzeOnMatch);
    }

    [Fact]
    public async Task SaveSettings_FormPost_ModePreset()
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/x-www-form-urlencoded";
        var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["mode"] = "analyze"
        };
        http.Request.Form = new FormCollection(dict);
        var controller = new AngelFinSynchronizationController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var root = JsonOf(await controller.SaveSettings());
        Assert.True(root.GetProperty("ok").GetBoolean());
        var settings = AngelFinRuntime.SynchronizationStore!.LoadSettings();
        Assert.Equal("analyze", settings.Mode);
        Assert.True(settings.Enabled);
        Assert.True(settings.ReportOnly);
        Assert.True(settings.AutoAnalyzeOnMatch);
        Assert.False(settings.AutoAcceptBinding);
    }
}

/// <summary>Test wrapper around the concrete settings store loader.</summary>
internal sealed class JsonSynchronizationSettingsStoreLoader
{
    private readonly SynchronizationSettingsStore _store;

    public JsonSynchronizationSettingsStoreLoader(string directory) =>
        _store = new SynchronizationSettingsStore(directory);

    public SynchronizationSettings Load() => _store.Load();
}
