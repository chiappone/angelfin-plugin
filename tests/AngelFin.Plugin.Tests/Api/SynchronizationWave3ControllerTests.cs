using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

public sealed class SynchronizationWave3ControllerTests : IDisposable
{
    private const string MovieDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_sync_w3_movie",
          "revisionId": "rev-w3-movie",
          "work": { "tmdbId": 12345, "title": "W3 Sync Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": []
        }
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _syncDir;
    private readonly FilterLoader? _priorFilters;
    private readonly ISynchronizationStore? _priorStore;
    private readonly IFilterSynchronizationService? _priorService;
    private readonly SynchronizationAnalysisQueue? _priorQueue;
    private readonly SynchronizationAnalysisStatsStore? _priorStats;
    private readonly SynchronizationAnalysisQueue _queue;
    private readonly SynchronizationAnalysisStatsStore _stats;

    public SynchronizationWave3ControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-w3-controller-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _syncDir = Path.Combine(_dir, "synchronization");
        Directory.CreateDirectory(_filterDir);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_w3_movie.json"), MovieDocJson);

        _priorFilters = AngelFinRuntime.Filters;
        _priorStore = AngelFinRuntime.SynchronizationStore;
        _priorService = AngelFinRuntime.SynchronizationService;
        _priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
        _priorStats = AngelFinRuntime.SynchronizationAnalysisStats;

        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
        var store = new JsonSynchronizationStore(_syncDir);
        AngelFinRuntime.SynchronizationStore = store;
        AngelFinRuntime.SynchronizationService = new FilterSynchronizationService(store);
        _queue = new SynchronizationAnalysisQueue(_syncDir);
        _stats = new SynchronizationAnalysisStatsStore(_syncDir);
        AngelFinRuntime.SynchronizationAnalysisQueue = _queue;
        AngelFinRuntime.SynchronizationAnalysisStats = _stats;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationStore = _priorStore;
        AngelFinRuntime.SynchronizationService = _priorService;
        AngelFinRuntime.SynchronizationAnalysisQueue = _priorQueue;
        AngelFinRuntime.SynchronizationAnalysisStats = _priorStats;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static AngelFinSynchronizationController NewController() =>
        new()
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };

    private static JsonElement JsonOf(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static SynchronizationKey Key(string filter) =>
        new(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            string.Empty, string.Empty, filter, "rev-w3-movie");

    [Fact]
    public void Settings_Defaults_ExposeWave3Fields()
    {
        var controller = NewController();
        var result = Assert.IsType<OkObjectResult>(controller.GetSettings());
        var settings = Assert.IsType<SynchronizationSettings>(result.Value);

        Assert.Equal(2, settings.DriftMinAnchorsPerThird);
        Assert.Equal(1500, settings.EditionChangeMinJumpMs);
        Assert.Equal(4, settings.EditionChangeMinAnchorsPerSegment);
        Assert.Equal(2, settings.EditionChangeMinSegments);
        Assert.Equal(0.0008, settings.DriftSnapTolerance);
        Assert.Equal(0.60, settings.TimingOnlyMaxConfidence);
    }

    [Fact]
    public void SaveSettingsCore_PersistsAndClampsWave3Fields()
    {
        var controller = NewController();
        var patch = new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            DriftMinAnchorsPerThird = -5,
            EditionChangeMinJumpMs = 50,
            EditionChangeMinAnchorsPerSegment = 1,
            EditionChangeMinSegments = 1,
            DriftSnapTolerance = 0.5,
            TimingOnlyMaxConfidence = 2.0
        };

        var result = controller.SaveSettingsCore(patch);
        var root = JsonOf(result);

        Assert.True(root.GetProperty("ok").GetBoolean());
        var settings = root.GetProperty("settings");
        Assert.Equal(0, settings.GetProperty("driftMinAnchorsPerThird").GetInt32());
        Assert.Equal(100, settings.GetProperty("editionChangeMinJumpMs").GetInt64());
        Assert.Equal(2, settings.GetProperty("editionChangeMinAnchorsPerSegment").GetInt32());
        Assert.Equal(2, settings.GetProperty("editionChangeMinSegments").GetInt32());
        Assert.Equal(0.01, settings.GetProperty("driftSnapTolerance").GetDouble());
        Assert.Equal(1.0, settings.GetProperty("timingOnlyMaxConfidence").GetDouble());

        // Upper clamps + persistence with camelCase JSON names.
        var patch2 = new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            DriftMinAnchorsPerThird = 999,
            EditionChangeMinJumpMs = 999_999,
            EditionChangeMinAnchorsPerSegment = 999,
            EditionChangeMinSegments = 99,
            DriftSnapTolerance = -1.0,
            TimingOnlyMaxConfidence = -1.0
        };
        var root2 = JsonOf(controller.SaveSettingsCore(patch2));
        var settings2 = root2.GetProperty("settings");
        Assert.Equal(100, settings2.GetProperty("driftMinAnchorsPerThird").GetInt32());
        Assert.Equal(60_000, settings2.GetProperty("editionChangeMinJumpMs").GetInt64());
        Assert.Equal(100, settings2.GetProperty("editionChangeMinAnchorsPerSegment").GetInt32());
        Assert.Equal(10, settings2.GetProperty("editionChangeMinSegments").GetInt32());
        Assert.Equal(0.0, settings2.GetProperty("driftSnapTolerance").GetDouble());
        Assert.Equal(0.0, settings2.GetProperty("timingOnlyMaxConfidence").GetDouble());

        var json = File.ReadAllText(Path.Combine(_syncDir, "settings.json"));
        Assert.Contains("\"driftMinAnchorsPerThird\"", json);
        Assert.Contains("\"editionChangeMinJumpMs\"", json);
        Assert.Contains("\"editionChangeMinAnchorsPerSegment\"", json);
        Assert.Contains("\"editionChangeMinSegments\"", json);
        Assert.Contains("\"driftSnapTolerance\"", json);
        Assert.Contains("\"timingOnlyMaxConfidence\"", json);
    }

    [Fact]
    public async Task SaveSettings_FormPost_ParsesWave3Fields()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.ContentType = "application/x-www-form-urlencoded";
        var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["driftMinAnchorsPerThird"] = "3",
            ["editionChangeMinJumpMs"] = "2000",
            ["editionChangeMinAnchorsPerSegment"] = "5",
            ["editionChangeMinSegments"] = "3",
            ["driftSnapTolerance"] = "0.001",
            ["timingOnlyMaxConfidence"] = "0.7"
        };
        http.Request.Form = new Microsoft.AspNetCore.Http.FormCollection(dict);
        var controller = new AngelFinSynchronizationController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var root = JsonOf(await controller.SaveSettings());

        var settings = root.GetProperty("settings");
        Assert.Equal(3, settings.GetProperty("driftMinAnchorsPerThird").GetInt32());
        Assert.Equal(2000, settings.GetProperty("editionChangeMinJumpMs").GetInt64());
        Assert.Equal(5, settings.GetProperty("editionChangeMinAnchorsPerSegment").GetInt32());
        Assert.Equal(3, settings.GetProperty("editionChangeMinSegments").GetInt32());
        Assert.Equal(0.001, settings.GetProperty("driftSnapTolerance").GetDouble());
        Assert.Equal(0.7, settings.GetProperty("timingOnlyMaxConfidence").GetDouble());
    }

    [Fact]
    public void QueueEndpoints_PauseResumeCancel_AndGetQueue()
    {
        var controller = NewController();
        _queue.Enqueue(Key("flt_sync_w3_movie"), "test");
        _queue.Enqueue(new SynchronizationKey(
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"), "", "", "flt_other", null), "test");

        var pause = JsonOf(controller.PauseQueueCore());
        Assert.True(pause.GetProperty("paused").GetBoolean());
        Assert.True(_queue.Paused);

        var queue = JsonOf(controller.GetQueue());
        Assert.True(queue.GetProperty("ok").GetBoolean());
        Assert.True(queue.GetProperty("paused").GetBoolean());
        Assert.False(queue.GetProperty("autoAnalyzeOnDownload").GetBoolean());
        Assert.Equal(2, queue.GetProperty("counts").GetProperty("queued").GetInt32());
        Assert.Equal(2, queue.GetProperty("counts").GetProperty("total").GetInt32());

        var resume = JsonOf(controller.ResumeQueueCore());
        Assert.False(resume.GetProperty("paused").GetBoolean());
        Assert.False(_queue.Paused);

        var cancel = JsonOf(controller.CancelQueueCore());
        Assert.True(cancel.GetProperty("ok").GetBoolean());
        Assert.Equal(2, cancel.GetProperty("canceled").GetInt32());
        Assert.Equal(0, _queue.Counts().Queued);
        Assert.Equal(2, _queue.Counts().Canceled);
    }

    [Fact]
    public void QueueScanCore_EnqueuesNothingWhenNoLocalCandidates()
    {
        var controller = NewController();

        var result = controller.ScanQueueCore(25);

        var root = JsonOf(result);
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(0, root.GetProperty("enqueued").GetInt32());
        Assert.Equal(0, _queue.Counts().Total);
    }

    [Fact]
    public void GetQueue_UnavailableQueue_ReturnsSafeShape()
    {
        AngelFinRuntime.SynchronizationAnalysisQueue = null;
        var controller = NewController();

        var root = JsonOf(controller.GetQueue());

        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.False(root.GetProperty("paused").GetBoolean());
        Assert.Equal(0, root.GetProperty("counts").GetProperty("total").GetInt32());
    }
}
