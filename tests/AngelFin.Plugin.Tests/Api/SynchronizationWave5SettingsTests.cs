using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

public sealed class SynchronizationWave5SettingsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _syncDir;
    private readonly ISynchronizationStore? _priorStore;
    private readonly IFilterSynchronizationService? _priorService;
    private readonly SynchronizationAnalysisQueue? _priorQueue;
    private readonly SynchronizationAnalysisStatsStore? _priorStats;

    public SynchronizationWave5SettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-w5-settings-tests", Guid.NewGuid().ToString("N"));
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
    public void Settings_Defaults_ExposeWave5AudioFields_DisabledByDefault()
    {
        var controller = NewController();
        var result = Assert.IsType<OkObjectResult>(controller.GetSettings());
        var settings = Assert.IsType<SynchronizationSettings>(result.Value);

        Assert.False(settings.EnableAudioAnalysis);
        Assert.Equal(string.Empty, settings.FfmpegPath);
        Assert.Equal(0.5, settings.AudioMinConfidence);
        Assert.Equal(8, settings.AudioWindowCount);
        Assert.Equal(30, settings.AudioWindowSeconds);
        Assert.Equal(250, settings.AudioValidationToleranceMs);
    }

    [Fact]
    public void Settings_ClampAndCopy_SanitizeAudioFields()
    {
        var settings = new SynchronizationSettings
        {
            FfmpegPath = "  /usr/bin/ffmpeg  ",
            AudioMinConfidence = -1,
            AudioWindowCount = 0,
            AudioWindowSeconds = 1,
            AudioValidationToleranceMs = 10
        }.Clamp();
        Assert.Equal("/usr/bin/ffmpeg", settings.FfmpegPath);
        Assert.Equal(0.0, settings.AudioMinConfidence);
        Assert.Equal(1, settings.AudioWindowCount);
        Assert.Equal(5, settings.AudioWindowSeconds);
        Assert.Equal(50, settings.AudioValidationToleranceMs);

        var copy = settings.Copy();
        copy.FfmpegPath = "/other";
        copy.AudioMinConfidence = 0.9;
        copy.AudioWindowCount = 12;
        copy.AudioWindowSeconds = 60;
        copy.AudioValidationToleranceMs = 900;
        Assert.Equal("/usr/bin/ffmpeg", settings.FfmpegPath);
        Assert.Equal(0.0, settings.AudioMinConfidence);
        Assert.Equal(1, settings.AudioWindowCount);
        Assert.Equal(5, settings.AudioWindowSeconds);
        Assert.Equal(50, settings.AudioValidationToleranceMs);

        var longPath = new string('x', 2000);
        var clampedLong = new SynchronizationSettings { FfmpegPath = longPath }.Clamp();
        Assert.Equal(1024, clampedLong.FfmpegPath.Length);
    }

    [Fact]
    public void SaveSettingsCore_PersistsAndClampsWave5Fields()
    {
        var controller = NewController();
        var patch = new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            EnableAudioAnalysis = true,
            FfmpegPath = "  /usr/bin/ffmpeg  ",
            AudioMinConfidence = -1,
            AudioWindowCount = 0,
            AudioWindowSeconds = 1,
            AudioValidationToleranceMs = 10
        };

        var root = JsonOf(controller.SaveSettingsCore(patch));
        Assert.True(root.GetProperty("ok").GetBoolean());
        var settings = root.GetProperty("settings");
        Assert.True(settings.GetProperty("enableAudioAnalysis").GetBoolean());
        Assert.Equal("/usr/bin/ffmpeg", settings.GetProperty("ffmpegPath").GetString());
        Assert.Equal(0.0, settings.GetProperty("audioMinConfidence").GetDouble());
        Assert.Equal(1, settings.GetProperty("audioWindowCount").GetInt32());
        Assert.Equal(5, settings.GetProperty("audioWindowSeconds").GetInt32());
        Assert.Equal(50, settings.GetProperty("audioValidationToleranceMs").GetInt64());

        var patch2 = new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            AudioMinConfidence = 5,
            AudioWindowCount = 99,
            AudioWindowSeconds = 999,
            AudioValidationToleranceMs = 9999
        };
        var root2 = JsonOf(controller.SaveSettingsCore(patch2));
        var settings2 = root2.GetProperty("settings");
        Assert.Equal(1.0, settings2.GetProperty("audioMinConfidence").GetDouble());
        Assert.Equal(16, settings2.GetProperty("audioWindowCount").GetInt32());
        Assert.Equal(120, settings2.GetProperty("audioWindowSeconds").GetInt32());
        Assert.Equal(2000, settings2.GetProperty("audioValidationToleranceMs").GetInt64());

        var json = File.ReadAllText(Path.Combine(_syncDir, "settings.json"));
        Assert.Contains("\"ffmpegPath\"", json);
        Assert.Contains("\"audioMinConfidence\"", json);
        Assert.Contains("\"audioWindowCount\"", json);
        Assert.Contains("\"audioWindowSeconds\"", json);
        Assert.Contains("\"audioValidationToleranceMs\"", json);
    }

    [Fact]
    public async Task SaveSettings_FormPost_ParsesWave5Fields()
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/x-www-form-urlencoded";
        var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["enableAudioAnalysis"] = "true",
            ["ffmpegPath"] = "/opt/ffmpeg/bin/ffmpeg",
            ["audioMinConfidence"] = "0.65",
            ["audioWindowCount"] = "6",
            ["audioWindowSeconds"] = "45",
            ["audioValidationToleranceMs"] = "400"
        };
        http.Request.Form = new FormCollection(dict);
        var controller = new AngelFinSynchronizationController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var root = JsonOf(await controller.SaveSettings());
        var settings = root.GetProperty("settings");
        Assert.True(settings.GetProperty("enableAudioAnalysis").GetBoolean());
        Assert.Equal("/opt/ffmpeg/bin/ffmpeg", settings.GetProperty("ffmpegPath").GetString());
        Assert.Equal(0.65, settings.GetProperty("audioMinConfidence").GetDouble());
        Assert.Equal(6, settings.GetProperty("audioWindowCount").GetInt32());
        Assert.Equal(45, settings.GetProperty("audioWindowSeconds").GetInt32());
        Assert.Equal(400, settings.GetProperty("audioValidationToleranceMs").GetInt64());
    }

    [Fact]
    public void Runtime_HasBenchmarkCoordinatorSlot()
    {
        Assert.NotNull(typeof(AngelFinRuntime).GetProperty("SynchronizationBenchmark"));
        Assert.NotNull(typeof(AngelFinRuntime).GetProperty("SynchronizationAnalysisQueue"));
    }
}
