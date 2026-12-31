using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Tests.Synchronization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

public sealed class AngelFinSynchronizationControllerTests : IDisposable
{
    private const string MovieDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_sync_movie",
          "revisionId": "rev-movie-1",
          "work": { "tmdbId": 12345, "title": "Sync Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 61000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private const string SeriesDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_sync_series",
          "revisionId": "rev-series-1",
          "work": { "tmdbId": 1396, "title": "Sync Series", "year": 2008, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot",
              "edition": { "name": "theatrical", "runtimeMs": 3480000 },
              "coverage": { "language": "complete" },
              "entries": [
                { "startMs": 60000, "endMs": 61000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
              ] }
          ]
        }
        """;

    private static readonly Guid ItemId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _syncDir;
    private readonly List<string> _warnings = new();
    private readonly JsonSynchronizationStore _store;
    private readonly FilterSynchronizationService _service;
    private readonly FilterLoader? _priorFilters;
    private readonly ISynchronizationStore? _priorSyncStore;
    private readonly IFilterSynchronizationService? _priorSyncService;

    public AngelFinSynchronizationControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-controller-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _syncDir = Path.Combine(_dir, "synchronization");
        Directory.CreateDirectory(_filterDir);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_movie.json"), MovieDocJson);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_series.json"), SeriesDocJson);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_many.json"), ManyEntriesJson());
        File.WriteAllText(
            Path.Combine(_filterDir, "flt_sync_analyzable.json"),
            JsonSerializer.Serialize(SyntheticFilterAndSubs.Timeline(
                anchorCount: 23,
                firstMs: 120_000,
                lastMs: 6_840_000,
                filterId: "flt_sync_synth")));

        _priorFilters = AngelFinRuntime.Filters;
        _priorSyncStore = AngelFinRuntime.SynchronizationStore;
        _priorSyncService = AngelFinRuntime.SynchronizationService;

        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
        _store = new JsonSynchronizationStore(_syncDir, _warnings.Add);
        _service = new FilterSynchronizationService(_store, warn: _warnings.Add);
        AngelFinRuntime.SynchronizationStore = _store;
        AngelFinRuntime.SynchronizationService = _service;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationStore = _priorSyncStore;
        AngelFinRuntime.SynchronizationService = _priorSyncService;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string ManyEntriesJson()
    {
        var entries = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var start = 60_000 + (i * 30_000);
            entries.Add($"{{\"startMs\":{start},\"endMs\":{start + 1_000},\"recommendedAction\":\"skip\",\"category\":\"violence\",\"severity\":3}}");
        }

        return $$"""
            {
              "schemaVersion": 1,
              "filterId": "flt_sync_many",
              "revisionId": "rev-many-1",
              "work": { "tmdbId": 999, "title": "Many Entries", "year": 2026, "mediaType": "movie" },
              "edition": { "name": "theatrical", "runtimeMs": 7200000 },
              "entries": [ {{string.Join(",", entries)}} ]
            }
            """;
    }

    private static AngelFinSynchronizationController NewController(DefaultHttpContext? http = null) =>
        new()
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = http ?? new DefaultHttpContext()
            }
        };

    private static DefaultHttpContext FormContext(params (string Key, string Value)[] fields)
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/x-www-form-urlencoded";
        var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>();
        foreach (var (key, value) in fields)
        {
            dict[key] = value;
        }

        http.Request.Form = new FormCollection(dict);
        return http;
    }

    private static DefaultHttpContext JsonContext(string json)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        var http = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        http.Request.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(json);
        http.Request.Body = new MemoryStream(bytes);
        http.Request.ContentLength = bytes.Length;
        return http;
    }

    private static object? JsonValue(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private SynchronizationKey KeyFor(string filterId, string revisionId = "rev-movie-1", string itemId = "44444444-4444-4444-4444-444444444444") =>
        new(Guid.Parse(itemId), string.Empty, string.Empty, filterId, revisionId);

    // ---- manual set ----

    [Fact]
    public async Task SetManual_FormFields_PersistsAbsoluteOffset()
    {
        var controller = NewController(FormContext(
            ("filterId", "flt_sync_movie"),
            ("itemId", ItemId.ToString("D")),
            ("mediaSourceId", "ms-1"),
            ("episodeKey", ""),
            ("revisionId", "rev-movie-1"),
            ("offsetMs", "-425")));

        var result = await controller.SetManual();

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(-425, root.GetProperty("manual").GetProperty("offsetMs").GetInt64());
        Assert.Equal("flt_sync_movie", root.GetProperty("manual").GetProperty("filterId").GetString());
        var stored = _store.GetManual(new SynchronizationKey(ItemId, "ms-1", string.Empty, "flt_sync_movie", "rev-movie-1"));
        Assert.NotNull(stored);
        Assert.Equal(-425, stored!.OffsetMs);
    }

    [Fact]
    public async Task SetManual_JsonBody_PersistsAbsoluteOffset()
    {
        var json = $$"""
            {
              "filterId": "flt_sync_movie",
              "itemId": "{{ItemId:D}}",
              "mediaSourceId": "",
              "episodeKey": "",
              "revisionId": "rev-movie-1",
              "offsetMs": 2300
            }
            """;
        var controller = NewController(JsonContext(json));

        var result = await controller.SetManual();

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(2300, root.GetProperty("manual").GetProperty("offsetMs").GetInt64());
    }

    [Fact]
    public void SetManual_ValidatesInputs_AndBounds()
    {
        var controller = NewController();

        // Blank filterId
        var blank = controller.SetManualCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            " ", ItemId.ToString("D"), "", "", null, 100, null));
        Assert.IsType<BadRequestObjectResult>(blank);

        // Invalid item id
        var badItem = controller.SetManualCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", "not-a-guid", "", "", null, 100, null));
        Assert.IsType<BadRequestObjectResult>(badItem);

        // Over the manual offset limit (default 300000 ms)
        var over = controller.SetManualCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", ItemId.ToString("D"), "", "", null, 300_001, null));
        Assert.IsType<BadRequestObjectResult>(over);

        var under = controller.SetManualCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", ItemId.ToString("D"), "", "", null, -300_001, null));
        Assert.IsType<BadRequestObjectResult>(under);

        var atLimit = controller.SetManualCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", ItemId.ToString("D"), "", "", null, -300_000, null));
        Assert.IsType<OkObjectResult>(atLimit);
    }

    // ---- reset / disable ----

    [Fact]
    public void ResetManual_RemovesRecord_AndReportsRemovedFlag()
    {
        var controller = NewController();
        var request = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", ItemId.ToString("D"), "", "", "rev-movie-1", 1500, null);

        Assert.IsType<OkObjectResult>(controller.SetManualCore(request));

        var first = (JsonElement)JsonValue(controller.ResetManualCore(request))!;
        Assert.True(first.GetProperty("ok").GetBoolean());
        Assert.True(first.GetProperty("removed").GetBoolean());

        var second = (JsonElement)JsonValue(controller.ResetManualCore(request))!;
        Assert.True(second.GetProperty("ok").GetBoolean());
        Assert.False(second.GetProperty("removed").GetBoolean());
        Assert.Null(_store.GetManual(KeyFor("flt_sync_movie")));
    }

    [Fact]
    public void DisableToggle_SetsFlagAndPreservesOffset()
    {
        var controller = NewController();
        var identity = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_movie", ItemId.ToString("D"), "", "", "rev-movie-1", 1500, null);
        Assert.IsType<OkObjectResult>(controller.SetManualCore(identity));

        var disabled = (JsonElement)JsonValue(controller.SetDisabledCore(identity with { Disabled = true }))!;
        Assert.True(disabled.GetProperty("ok").GetBoolean());
        Assert.True(disabled.GetProperty("manual").GetProperty("disabled").GetBoolean());
        Assert.Equal(1500, disabled.GetProperty("manual").GetProperty("offsetMs").GetInt64());

        var enabled = (JsonElement)JsonValue(controller.SetDisabledCore(identity with { Disabled = false }))!;
        Assert.False(enabled.GetProperty("manual").GetProperty("disabled").GetBoolean());
        Assert.Equal(1500, enabled.GetProperty("manual").GetProperty("offsetMs").GetInt64());
    }

    [Fact]
    public void DisableCore_InvalidIdentity_Returns400()
    {
        var controller = NewController();
        var result = controller.SetDisabledCore(new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "", ItemId.ToString("D"), "", "", null, null, true));
        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ---- preview ----

    [Fact]
    public void Preview_ReturnsSummaryAndAdjustedSample()
    {
        var controller = NewController();

        var result = controller.GetPreview("flt_sync_movie", ItemId.ToString("D"), "", "", 2300, null);

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(2300, root.GetProperty("offsetMs").GetInt64());
        Assert.Equal(1.0, root.GetProperty("scaleFactor").GetDouble());
        var summary = root.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("totalEntries").GetInt32());
        Assert.True(summary.GetProperty("anyChange").GetBoolean());
        var sample = root.GetProperty("sample");
        Assert.Equal(JsonValueKind.Array, sample.ValueKind);
        Assert.True(sample.GetArrayLength() <= 12);
        var transformed = sample.EnumerateArray().Single(e => e.GetProperty("originalStartMs").GetInt64() == 60_000);
        Assert.Equal(62_300, transformed.GetProperty("adjustedStartMs").GetInt64());
        Assert.Equal(61_000, transformed.GetProperty("originalEndMs").GetInt64());
        Assert.Equal(63_300, transformed.GetProperty("adjustedEndMs").GetInt64());
        Assert.Equal("sexNudity", transformed.GetProperty("category").GetString());
    }

    [Fact]
    public void Preview_SampleIsCappedAtTwelveEntries()
    {
        var controller = NewController();

        var result = controller.GetPreview("flt_sync_many", null, null, null, 500, null);

        var root = (JsonElement)JsonValue(result)!;
        Assert.Equal(12, root.GetProperty("sample").GetArrayLength());
        Assert.Equal(20, root.GetProperty("summary").GetProperty("totalEntries").GetInt32());
    }

    [Fact]
    public void Preview_OmittedOffset_UsesStoredManualOrCachedResult()
    {
        var controller = NewController();
        var key = KeyFor("flt_sync_movie");
        _service.SetManualOffset(key, 1500, null, string.Empty);

        var withManual = (JsonElement)JsonValue(
            controller.GetPreview("flt_sync_movie", ItemId.ToString("D"), "", "", null, null))!;
        Assert.Equal(1500, withManual.GetProperty("offsetMs").GetInt64());
        Assert.Equal("ManualOverride", withManual.GetProperty("state").GetString());

        _service.ResetManualOffset(key);
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = ItemId.ToString("D"),
            FilterId = "flt_sync_movie",
            RevisionId = "rev-movie-1",
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 700,
            ScaleFactor = 1.0,
            Confidence = 0.9,
            AlgorithmVersion = 1,
            SettingsVersion = 1,
            AnalyzedAtUtc = DateTimeOffset.UtcNow
        });

        var withResult = (JsonElement)JsonValue(
            controller.GetPreview("flt_sync_movie", ItemId.ToString("D"), "", "", null, null))!;
        Assert.Equal(700, withResult.GetProperty("offsetMs").GetInt64());
        Assert.Equal("ConstantOffset", withResult.GetProperty("state").GetString());
    }

    [Fact]
    public void Preview_SeriesEpisodeBlock_IsResolved()
    {
        var controller = NewController();

        var result = controller.GetPreview("flt_sync_series", ItemId.ToString("D"), "", "S01E01", 500, null);

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var entry = root.GetProperty("sample").EnumerateArray().Single();
        Assert.Equal(60_000, entry.GetProperty("originalStartMs").GetInt64());
        Assert.Equal(60_500, entry.GetProperty("adjustedStartMs").GetInt64());
    }

    [Fact]
    public void Preview_Errors_MissingFilter_UnknownFilter_UnknownEpisode()
    {
        var controller = NewController();

        Assert.IsType<BadRequestObjectResult>(controller.GetPreview(" ", null, null, null, 100, null));
        Assert.IsType<NotFoundObjectResult>(controller.GetPreview("flt_unknown", null, null, null, 100, null));
        Assert.IsType<NotFoundObjectResult>(controller.GetPreview("flt_sync_series", null, null, "S09E09", 100, null));
    }

    // ---- settings ----

    [Fact]
    public void Settings_RoundTrip_PartialUpdate_AndClamp()
    {
        var controller = NewController();

        var get = Assert.IsType<OkObjectResult>(controller.GetSettings());
        var defaults = Assert.IsType<SynchronizationSettings>(get.Value);
        Assert.Equal("automatic", defaults.Mode);
        Assert.True(defaults.Enabled);
        Assert.False(defaults.ReportOnly);
        Assert.True(defaults.AutoAnalyzeOnMatch);
        Assert.True(defaults.AutoAcceptBinding);

        var patched = controller.SaveSettingsCore(new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            Enabled = false,
            ReportOnly = false,
            MaxAutomaticOffsetMs = -5,
            MaxAutomaticScaleDelta = 0.9,
            MinConfidence = 2.0,
            BackgroundAnalysisConcurrency = 9,
            ManualOffsetLimitMs = 99_999_999,
            FingerprintMinMatchedAnchors = 99,
            TermAnchorSearchRangeMs = 7_777_777
        });
        var root = (JsonElement)JsonValue(patched)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var settings = root.GetProperty("settings");
        Assert.False(settings.GetProperty("enabled").GetBoolean());
        Assert.False(settings.GetProperty("reportOnly").GetBoolean());
        Assert.Equal(0, settings.GetProperty("maxAutomaticOffsetMs").GetInt64());
        Assert.Equal(0.5, settings.GetProperty("maxAutomaticScaleDelta").GetDouble());
        Assert.Equal(1.0, settings.GetProperty("minConfidence").GetDouble());
        Assert.Equal(4, settings.GetProperty("backgroundAnalysisConcurrency").GetInt32());
        Assert.Equal(3_600_000, settings.GetProperty("manualOffsetLimitMs").GetInt64());
        Assert.Equal(32, settings.GetProperty("fingerprintMinMatchedAnchors").GetInt32());
        Assert.Equal(600_000, settings.GetProperty("termAnchorSearchRangeMs").GetInt64());

        // Partial update: omitted fields stay unchanged.
        var second = controller.SaveSettingsCore(new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            MinConfidence = 0.6
        });
        var secondRoot = (JsonElement)JsonValue(second)!;
        Assert.False(secondRoot.GetProperty("settings").GetProperty("enabled").GetBoolean());
        Assert.Equal(0.6, secondRoot.GetProperty("settings").GetProperty("minConfidence").GetDouble());
        Assert.Equal(0, secondRoot.GetProperty("settings").GetProperty("maxAutomaticOffsetMs").GetInt64());

        var persisted = _store.LoadSettings();
        Assert.False(persisted.Enabled);
        Assert.Equal(0.6, persisted.MinConfidence);
    }

    [Fact]
    public async Task Settings_FormPost_UpdatesAndClamps()
    {
        var controller = NewController(FormContext(
            ("minConfidence", "1.5"),
            ("backgroundAnalysisConcurrency", "0"),
            ("reportOnly", "false")));

        var result = await controller.SaveSettings();

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1.0, root.GetProperty("settings").GetProperty("minConfidence").GetDouble());
        Assert.Equal(1, root.GetProperty("settings").GetProperty("backgroundAnalysisConcurrency").GetInt32());
        Assert.False(root.GetProperty("settings").GetProperty("reportOnly").GetBoolean());
    }

    // ---- status ----

    [Fact]
    public void Status_ReturnsScopedRecords_AndEmptyForUnknownFilter()
    {
        var controller = NewController();
        var key = KeyFor("flt_sync_movie");
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2300,
            ScaleFactor = 1.0,
            Confidence = 0.95,
            MatchedAnchors = 47,
            TotalAnchors = 49,
            AlgorithmVersion = 1,
            SettingsVersion = 1,
            AnalyzedAtUtc = DateTimeOffset.UtcNow
        });
        _service.SetManualOffset(key, 2400, null, string.Empty);

        var root = (JsonElement)JsonValue(controller.GetStatus("flt_sync_movie"))!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("results").GetArrayLength());
        Assert.Equal(1, root.GetProperty("manual").GetArrayLength());
        Assert.Equal("rev-movie-1", root.GetProperty("results")[0].GetProperty("revisionId").GetString());
        Assert.Equal("ConstantOffset", root.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal(47, root.GetProperty("results")[0].GetProperty("matchedAnchors").GetInt32());
        Assert.Equal(2400, root.GetProperty("manual")[0].GetProperty("offsetMs").GetInt64());

        var unknown = (JsonElement)JsonValue(controller.GetStatus("flt_unknown"))!;
        Assert.Equal(0, unknown.GetProperty("results").GetArrayLength());
        Assert.Equal(0, unknown.GetProperty("manual").GetArrayLength());
    }

    [Fact]
    public void Status_MissingFilterId_Returns400()
    {
        var controller = NewController();
        Assert.IsType<BadRequestObjectResult>(controller.GetStatus(null));
        Assert.IsType<BadRequestObjectResult>(controller.GetStatus(" "));
    }

    // ---- panel ----

    [Fact]
    public void Panel_RendersSummaryAndControls_WithoutFormsOrFullDocument()
    {
        var controller = NewController();

        var result = controller.GetPanel("flt_sync_movie");

        var content = Assert.IsType<ContentResult>(result);
        Assert.Contains("text/html", content.ContentType);
        var html = content.Content ?? string.Empty;
        Assert.Contains("Automatic Synchronization", html);
        Assert.Contains("Not analyzed yet", html);
        Assert.Contains("data-af-sync-action='preview'", html);
        Assert.Contains("data-af-sync-action='apply'", html);
        Assert.Contains("data-af-sync-action='reset'", html);
        Assert.Contains("data-af-sync-action='toggle-disable'", html);
        Assert.Contains("data-af-sync-action='adjust'", html);
        Assert.Contains("data-delta-ms='-100'", html);
        Assert.Contains("data-delta-ms='100'", html);
        Assert.Contains("data-delta-ms='-500'", html);
        Assert.Contains("data-delta-ms='500'", html);
        Assert.Contains("data-delta-ms='-1000'", html);
        Assert.Contains("data-delta-ms='1000'", html);
        Assert.Contains("afSyncOffset", html);
        Assert.Contains("Preview correction", html);
        Assert.Contains("Apply correction", html);
        Assert.Contains("Reset correction", html);
        Assert.Contains("Disable synchronization", html);
        Assert.Contains("Analyze timing", html);
        Assert.Contains("data-af-sync-action='analyze'", html);
        Assert.DoesNotContain("disabled title='available after timing analysis ships'", html);
        Assert.Contains("<details", html);
        Assert.Contains("Diagnostic details", html);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<!DOCTYPE", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Panel_BlankAndUnknownFilter_RenderSafeEmptyState()
    {
        var controller = NewController();

        var blank = Assert.IsType<ContentResult>(controller.GetPanel(null, null, null, null));
        Assert.Contains("Automatic Synchronization", blank.Content ?? string.Empty);
        Assert.Contains("Select a filter", blank.Content ?? string.Empty);
        Assert.DoesNotContain("<form", blank.Content ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var unknown = Assert.IsType<ContentResult>(controller.GetPanel("flt_does_not_exist"));
        Assert.Contains("No loaded filter matches", unknown.Content ?? string.Empty);
        Assert.DoesNotContain("<form", unknown.Content ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Panel_WithResultAndManual_ShowsFriendlyLabels()
    {
        var controller = NewController();
        var key = KeyFor("flt_sync_movie");
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2300,
            ScaleFactor = 1.0,
            Confidence = 0.95,
            MatchedAnchors = 47,
            TotalAnchors = 49,
            MedianResidualMs = 84,
            P95ResidualMs = 120,
            TemporalCoverage = 0.9,
            RequiresReview = true,
            AlgorithmVersion = 1,
            SettingsVersion = 1,
            AnalyzedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
            ReviewReason = "possible different edition"
        });
        _service.SetManualOffset(key, 2400, null, string.Empty);

        var html = Assert.IsType<ContentResult>(controller.GetPanel("flt_sync_movie")).Content ?? string.Empty;

        Assert.Contains("Manual override", html);
        Assert.Contains("+2.400 seconds", html);
        Assert.Contains("1.000000x", html);
        Assert.Contains("47 of 49", html);
        Assert.Contains("84 ms", html);
        Assert.Contains("Possible different edition — review", html);
        Assert.Contains("Disable synchronization", html);
        Assert.Contains("Diagnostic details", html);
    }

    [Fact]
    public void Controller_IsNullSafe_WithoutHttpContextRequestServices()
    {
        var controller = new AngelFinSynchronizationController();

        var panel = controller.GetPanel("flt_sync_movie");
        Assert.IsType<ContentResult>(panel);

        var media = controller.GetMedia("flt_sync_movie");
        var ok = Assert.IsType<OkObjectResult>(media);
        Assert.Equal("[]", JsonSerializer.Serialize(ok.Value));

        var status = controller.GetStatus("flt_sync_movie");
        Assert.IsType<OkObjectResult>(status);

        var settings = controller.GetSettings();
        Assert.IsType<OkObjectResult>(settings);

        var preview = controller.GetPreview("flt_sync_movie", null, null, null, 100, null);
        Assert.IsType<OkObjectResult>(preview);
    }

    [Fact]
    public void Media_MissingFilterId_Returns400_UnknownFilter_ReturnsEmpty()
    {
        var controller = NewController();

        Assert.IsType<BadRequestObjectResult>(controller.GetMedia(" "));
        var unknown = (OkObjectResult)controller.GetMedia("flt_unknown");
        Assert.Equal("[]", JsonSerializer.Serialize(unknown.Value));
    }

    // ---- wave 2: analyze / reanalyze / approve ----

    private sealed class FixedSubtitleSource : ILocalSubtitleSource
    {
        private readonly IReadOnlyList<AngelFin.Plugin.Generation.Pipeline.SubtitleCue> _cues;

        public FixedSubtitleSource(IReadOnlyList<AngelFin.Plugin.Generation.Pipeline.SubtitleCue> cues) => _cues = cues;

        public Task<LocalSubtitleSet?> GetAsync(
            Guid itemId,
            string? mediaPath,
            long? runtimeMs,
            SynchronizationSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalSubtitleSet?>(
                new LocalSubtitleSet(_cues, "embedded:1:testkey00001", "embedded", "eng", false, null));
    }

    [Fact]
    public async Task AnalyzeCore_RunsAnalysis_PersistsResult_AndReturnsJson()
    {
        var controller = NewController();
        var prior = AngelFinRuntime.SynchronizationSubtitleSource;
        AngelFinRuntime.SynchronizationSubtitleSource = new FixedSubtitleSource(SyntheticFilterAndSubs.Cues(2400));
        try
        {
            var request = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_sync_synth", ItemId.ToString("D"), "", "", "rev-synth-1", null, null);

            var result = await controller.AnalyzeCore(request, reanalyze: false);

            var root = (JsonElement)JsonValue(result)!;
            Assert.True(root.GetProperty("ok").GetBoolean());
            var resultElement = root.GetProperty("result");
            Assert.Equal("ConstantOffset", resultElement.GetProperty("status").GetString());
            Assert.InRange(resultElement.GetProperty("offsetMs").GetInt64(), 2399, 2401);
            Assert.Equal("SubtitleAnchors", resultElement.GetProperty("method").GetString());
            Assert.Equal(23, resultElement.GetProperty("matchedAnchors").GetInt32());
            Assert.False(resultElement.GetProperty("approvedForEnforcement").GetBoolean());
            var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
            Assert.NotNull(_store.GetResult(key));
        }
        finally
        {
            AngelFinRuntime.SynchronizationSubtitleSource = prior;
        }
    }

    [Fact]
    public async Task AnalyzeCore_InvalidInput_UnknownFilter_UnavailableService()
    {
        var controller = NewController();

        var blank = await controller.AnalyzeCore(
            new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                " ", ItemId.ToString("D"), "", "", null, null, null), false);
        Assert.IsType<BadRequestObjectResult>(blank);

        var unknown = await controller.AnalyzeCore(
            new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_missing", ItemId.ToString("D"), "", "", null, null, null), false);
        Assert.IsType<NotFoundObjectResult>(unknown);

        var priorService = AngelFinRuntime.SynchronizationService;
        AngelFinRuntime.SynchronizationService = null;
        try
        {
            var unavailable = await controller.AnalyzeCore(
                new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                    "flt_sync_synth", ItemId.ToString("D"), "", "", null, null, null), false);
            var status = Assert.IsType<ObjectResult>(unavailable);
            Assert.Equal(503, status.StatusCode);
        }
        finally
        {
            AngelFinRuntime.SynchronizationService = priorService;
        }
    }

    [Fact]
    public async Task ApproveCore_Returns404WithoutResult_AndApprovesStoredResult()
    {
        var controller = NewController();
        var identity = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
            "flt_sync_synth", ItemId.ToString("D"), "", "", "rev-synth-1", null, null);

        var missing = await controller.ApproveCore(identity);
        Assert.IsType<NotFoundObjectResult>(missing);

        var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2400,
            Confidence = 0.95
        });

        var approved = await controller.ApproveCore(identity);

        var root = (JsonElement)JsonValue(approved)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("result").GetProperty("approvedForEnforcement").GetBoolean());
        Assert.True(_store.GetResult(key)!.ApprovedForEnforcement);
    }

    [Fact]
    public async Task FixCore_AppliedPath_ApprovesEligibleResult()
    {
        var controller = NewController();
        var prior = AngelFinRuntime.SynchronizationSubtitleSource;
        AngelFinRuntime.SynchronizationSubtitleSource = new FixedSubtitleSource(SyntheticFilterAndSubs.Cues(2400));
        try
        {
            var request = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_sync_synth", ItemId.ToString("D"), "", "", "rev-synth-1", null, null);

            var result = await controller.FixCore(request);

            var root = (JsonElement)JsonValue(result)!;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("applied", root.GetProperty("action").GetString());
            Assert.True(root.GetProperty("result").GetProperty("approvedForEnforcement").GetBoolean());
            var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
            Assert.True(_store.GetResult(key)!.ApprovedForEnforcement);
        }
        finally
        {
            AngelFinRuntime.SynchronizationSubtitleSource = prior;
        }
    }

    [Fact]
    public async Task FixCore_ReviewPath_WhenConfidenceBelowGate()
    {
        var controller = NewController();
        controller.SaveSettingsCore(new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            MinConfidence = 0.99
        });
        var prior = AngelFinRuntime.SynchronizationSubtitleSource;
        AngelFinRuntime.SynchronizationSubtitleSource = new FixedSubtitleSource(SyntheticFilterAndSubs.Cues(2400));
        try
        {
            var request = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_sync_synth", ItemId.ToString("D"), "", "", "rev-synth-1", null, null);

            var result = await controller.FixCore(request);

            var root = (JsonElement)JsonValue(result)!;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("review", root.GetProperty("action").GetString());
            Assert.False(root.GetProperty("result").GetProperty("approvedForEnforcement").GetBoolean());
            Assert.True(root.TryGetProperty("reason", out _));
            var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
            Assert.False(_store.GetResult(key)!.ApprovedForEnforcement);
        }
        finally
        {
            AngelFinRuntime.SynchronizationSubtitleSource = prior;
        }
    }

    [Fact]
    public async Task FixCore_WithoutItemId_ResolvesDefaultTargetFromManualRecord()
    {
        var controller = NewController();
        var prior = AngelFinRuntime.SynchronizationSubtitleSource;
        AngelFinRuntime.SynchronizationSubtitleSource = new FixedSubtitleSource(SyntheticFilterAndSubs.Cues(2400));
        try
        {
            var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
            _service.SetManualOffset(key, 100, null, string.Empty);

            var result = await controller.FixCore(
                new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                    "flt_sync_synth", null, null, null, null, null, null));

            var root = (JsonElement)JsonValue(result)!;
            Assert.True(root.GetProperty("ok").GetBoolean(), JsonSerializer.Serialize(root));
            Assert.Equal("applied", root.GetProperty("action").GetString());
        }
        finally
        {
            AngelFinRuntime.SynchronizationSubtitleSource = prior;
        }
    }

    [Fact]
    public async Task FixCore_WithoutItemIdAndNoDefaultTarget_Returns400()
    {
        var controller = NewController();

        var result = await controller.FixCore(
            new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_sync_movie", null, null, null, null, null, null));

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var root = JsonDocument.Parse(JsonSerializer.Serialize(bad.Value)).RootElement.Clone();
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("itemId", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ReanalyzeCore_ClearsApproval_AndStoresFreshResult()
    {
        var controller = NewController();
        var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            OffsetMs = 111,
            Confidence = 0.95,
            ApprovedForEnforcement = true
        });
        var prior = AngelFinRuntime.SynchronizationSubtitleSource;
        AngelFinRuntime.SynchronizationSubtitleSource = new FixedSubtitleSource(SyntheticFilterAndSubs.Cues(-1800));
        try
        {
            var request = new AngelFinSynchronizationController.SynchronizationIdentityRequest(
                "flt_sync_synth", ItemId.ToString("D"), "", "", "rev-synth-1", null, null);

            var result = await controller.AnalyzeCore(request, reanalyze: true);

            var root = (JsonElement)JsonValue(result)!;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.False(root.GetProperty("result").GetProperty("approvedForEnforcement").GetBoolean());
            Assert.InRange(root.GetProperty("result").GetProperty("offsetMs").GetInt64(), -1801, -1799);
        }
        finally
        {
            AngelFinRuntime.SynchronizationSubtitleSource = prior;
        }
    }

    [Fact]
    public void SettingsPatch_AppliesAndClampsWave2Fields()
    {
        var controller = NewController();
        var patch = new AngelFinSynchronizationController.SynchronizationSettingsPatch
        {
            MinMatchedAnchors = 25,
            MinTemporalCoverage = 0.70,
            MinInlierRatio = 1.5,
            MinHoldoutCoverage = 0.55,
            MaxMedianResidualMs = -5,
            MaxP95ResidualMs = 600,
            AlreadyAlignedToleranceMs = 25,
            MinInlierToleranceMs = 150,
            MaxInlierToleranceMs = 50,
            EnableTimingOnlyMatching = true,
            EnableSubtitlecatFallbackForSync = true
        };

        var result = controller.SaveSettingsCore(patch);

        var root = (JsonElement)JsonValue(result)!;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var stored = _store.LoadSettings();
        Assert.Equal(25, stored.MinMatchedAnchors);
        Assert.Equal(0.70, stored.MinTemporalCoverage, 3);
        Assert.Equal(1.0, stored.MinInlierRatio, 3); // clamped to 0..1
        Assert.Equal(0.55, stored.MinHoldoutCoverage, 3);
        Assert.Equal(0, stored.MaxMedianResidualMs); // clamped >= 0
        Assert.Equal(600, stored.MaxP95ResidualMs);
        Assert.Equal(25, stored.AlreadyAlignedToleranceMs);
        Assert.Equal(150, stored.MaxInlierToleranceMs); // clamped >= MinInlierToleranceMs
        Assert.True(stored.EnableTimingOnlyMatching);
        Assert.True(stored.EnableSubtitlecatFallbackForSync);
    }

    [Fact]
    public void Panel_WithAutomaticResultOnly_WiresReanalyzeAndApprove()
    {
        var controller = NewController();
        var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, "flt_sync_synth", "rev-synth-1");
        _store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2400,
            Confidence = 0.95,
            MatchedAnchors = 23,
            TotalAnchors = 23,
            MedianResidualMs = 0,
            TemporalCoverage = 0.9333
        });

        var html = Assert.IsType<ContentResult>(
            controller.GetPanel("flt_sync_synth", ItemId.ToString("D"), "", "")).Content ?? string.Empty;

        Assert.Contains("data-af-sync-action='reanalyze'", html);
        Assert.Contains("Reanalyze", html);
        Assert.Contains("data-apply-mode='approve'", html);
        Assert.Contains("Temporal coverage", html);
        Assert.Contains("0.9333", html);
        Assert.Contains("data-af-sync-action='apply-manual'", html);
    }
}
