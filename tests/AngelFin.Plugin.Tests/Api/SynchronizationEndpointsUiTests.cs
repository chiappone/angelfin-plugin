using System;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Wave 1 dashboard/UI assertions: the Filters table keeps its 6 columns and
/// gains a per-row Timing button inside the Actions cell, the empty
/// #afSyncPanel lives in the same Filters card, the settings JS carries the
/// delegated .af-sync-open / data-af-sync-action handler, and the injected
/// panel fragment never contains a nested &lt;form&gt;.
/// </summary>
public sealed class SynchronizationEndpointsUiTests : IDisposable
{
    private const string MovieDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_sync_ui_movie",
          "revisionId": "rev-ui-movie",
          "work": { "tmdbId": 12345, "title": "UI Sync Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": []
        }
        """;

    private const string SeriesDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_sync_ui_series",
          "revisionId": "rev-ui-series",
          "work": { "tmdbId": 1396, "title": "UI Sync Series", "year": 2008, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot",
              "edition": { "name": "theatrical", "runtimeMs": 3480000 },
              "coverage": { "language": "complete" },
              "entries": [] }
          ]
        }
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FilterLoader? _priorFilters;
    private readonly ISynchronizationStore? _priorSyncStore;
    private readonly IFilterSynchronizationService? _priorSyncService;

    public SynchronizationEndpointsUiTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-ui-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_ui_movie.json"), MovieDocJson);
        File.WriteAllText(Path.Combine(_filterDir, "flt_sync_ui_series.json"), SeriesDocJson);

        _priorFilters = AngelFinRuntime.Filters;
        _priorSyncStore = AngelFinRuntime.SynchronizationStore;
        _priorSyncService = AngelFinRuntime.SynchronizationService;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
        AngelFinRuntime.SynchronizationStore = null;
        AngelFinRuntime.SynchronizationService = null;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationStore = _priorSyncStore;
        AngelFinRuntime.SynchronizationService = _priorSyncService;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string IndexHtml() =>
        (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

    private static string ReadEmbedded(string resourcePath)
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static string FilterRow(string html, string filterId)
    {
        var start = html.IndexOf($"<tr><td class='mono'>{filterId}</td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"filter row for '{filterId}' not found");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start);
    }

    [Fact]
    public void FiltersTable_KeepsSixColumns_AndAddsTimingButtonInActionsCell()
    {
        var html = IndexHtml();

        Assert.Contains(
            "<th>Filter</th><th>Work</th><th>Compatibility</th><th>Coverage</th><th>Published</th><th>Actions</th>",
            html);
        Assert.DoesNotContain("<th>Timing</th>", html);

        var movieRow = FilterRow(html, "flt_sync_ui_movie");
        Assert.Equal(6, movieRow.Split("<td").Length - 1);
        Assert.Contains("<button type='button' class='btn btn-s af-sync-open' data-filter-id='flt_sync_ui_movie'>Timing</button>", movieRow);
        Assert.Contains("data-filter-delete='flt_sync_ui_movie'", movieRow);

        var seriesRow = FilterRow(html, "flt_sync_ui_series");
        Assert.Equal(6, seriesRow.Split("<td").Length - 1);
        Assert.Contains("<button type='button' class='btn btn-s af-sync-open' data-filter-id='flt_sync_ui_series'>Timing</button>", seriesRow);
        Assert.Contains("data-filter-delete='flt_sync_ui_series'", seriesRow);
    }

    [Fact]
    public void FiltersCard_HasEmptySyncPanel()
    {
        var html = IndexHtml();

        Assert.Contains("<div id='afSyncPanel' class='af-sync-panel'></div>", html);

        // Panel sits inside the Filters card body, below the table.
        var filtersCardEnd = html.IndexOf("<h2>Browse Community</h2>", StringComparison.Ordinal);
        Assert.True(filtersCardEnd > 0);
        var panelIndex = html.IndexOf("id='afSyncPanel'", StringComparison.Ordinal);
        Assert.True(panelIndex > 0 && panelIndex < filtersCardEnd);
        Assert.True(panelIndex > html.IndexOf("<table>", StringComparison.Ordinal));
    }

    [Fact]
    public void SettingsJs_HasDelegatedSyncHandler_MirroringBrowseInstallStyle()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("bindSync", settingsJs);
        Assert.Contains("data-sync-bound", settingsJs);
        Assert.Contains(".af-sync-open", settingsJs);
        Assert.Contains("data-af-sync-action", settingsJs);
        Assert.Contains("afSyncPanel", settingsJs);
        Assert.Contains("/AngelFin/synchronization?filterId=", settingsJs);
        Assert.Contains("/AngelFin/synchronization/manual", settingsJs);
        Assert.Contains("/AngelFin/synchronization/manual/reset", settingsJs);
        Assert.Contains("/AngelFin/synchronization/disable", settingsJs);
        Assert.Contains("/AngelFin/synchronization/preview", settingsJs);
        Assert.Contains("afSyncOffset", settingsJs);
        Assert.Contains("af-sync-media", settingsJs);
        Assert.Contains("scrollIntoView", settingsJs);
        Assert.Contains("/AngelFin/synchronization/analyze", settingsJs);
        Assert.Contains("/AngelFin/synchronization/reanalyze", settingsJs);
        Assert.Contains("/AngelFin/synchronization/approve", settingsJs);
        Assert.Contains("apply-manual", settingsJs);
        Assert.Contains("data-apply-mode", settingsJs);
        // Delegated buttons, not nested forms (settings shell wraps AfCfgForm).
        Assert.DoesNotContain("afSyncForm", settingsJs);
        Assert.DoesNotContain("<form class='af-sync", settingsJs);
    }

    [Fact]
    public void SyncPanelFragment_HasNoNestedForm_AndIsNotAFullDocument()
    {
        var html = (new AngelFinSynchronizationController()
            .GetPanel("flt_sync_ui_movie") as ContentResult)?.Content ?? string.Empty;

        Assert.Contains("Automatic Synchronization", html);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</form>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<!doctype", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-af-sync-action='preview'", html);
        Assert.Contains("data-af-sync-action='toggle-disable'", html);
        Assert.Contains("data-af-sync-action='analyze'", html);
        Assert.DoesNotContain("disabled title='available after timing analysis ships'", html);
    }

    [Fact]
    public void SettingsPageHtml_CarriesMirroredSyncStyles()
    {
        var settingsHtml = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-open", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-panel", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-card", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-diagnostics", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-warning", settingsHtml);
    }

    [Fact]
    public void SettingsPageHtml_HasSyncSettingsBlockWithOwnSaveButton_InsideTimingSection_NoNewNav()
    {
        var settings = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        Assert.Contains("id=\"afSyncCfgBlock\"", settings);
        Assert.Contains("Save synchronization settings", settings);
        Assert.Contains("id=\"afSyncCfgSaveBtn\" disabled", settings);
        Assert.Contains("<strong>Automatic</strong> mode analyzes matched titles", settings);
        Assert.Contains("<select id=\"afSyncCfg-mode\">", settings);
        Assert.Contains("<option value=\"off\">Off</option>", settings);
        Assert.Contains("<option value=\"analyze\">Analyze only</option>", settings);
        Assert.Contains("<option value=\"automatic\">Automatic</option>", settings);

        foreach (var key in new[]
                 {
                     "mode", "enabled", "reportOnly", "autoAnalyzeOnDownload", "autoAnalyzeOnMatch", "autoAcceptBinding",
                     "autoApplyHighConfidence",
                     "enableDriftCorrection", "enableAudioAnalysis", "maxAutomaticOffsetMs",
                     "maxAutomaticScaleDelta", "minConfidence", "backgroundAnalysisConcurrency",
                     "manualOffsetLimitMs", "excessiveClippingEntryRatio", "minMatchedAnchors",
                     "minTemporalCoverage", "minInlierRatio", "maxMedianResidualMs",
                     "maxP95ResidualMs", "minHoldoutCoverage", "alreadyAlignedToleranceMs",
                     "minInlierToleranceMs", "maxInlierToleranceMs", "enableTimingOnlyMatching",
                     "enableSubtitlecatFallbackForSync", "driftMinAnchorsPerThird",
                     "editionChangeMinJumpMs", "editionChangeMinAnchorsPerSegment",
                     "editionChangeMinSegments", "driftSnapTolerance", "timingOnlyMaxConfidence",
                     "fingerprintMinMatchedAnchors", "termAnchorSearchRangeMs", "enableCoarseEntrySnap",
                     "coarseSnapWindowMs", "coarseSnapPadMs", "ffmpegPath", "audioMinConfidence",
                     "audioWindowCount", "audioWindowSeconds", "audioValidationToleranceMs"
                 })
        {
            Assert.Contains($"id=\"afSyncCfg-{key}\"", settings);
        }

        // Block lives inside the existing timing section; nav order unchanged (8 nav buttons).
        var timingStart = settings.IndexOf("id=\"afSec-timing\"", StringComparison.Ordinal);
        var categoriesStart = settings.IndexOf("id=\"afSec-categories\"", StringComparison.Ordinal);
        var blockStart = settings.IndexOf("id=\"afSyncCfgBlock\"", StringComparison.Ordinal);
        Assert.True(timingStart > 0 && categoriesStart > timingStart && blockStart > timingStart && blockStart < categoriesStart);
        Assert.Equal(8, CountOccurrences(settings, "<button type=\"button\" data-section=\""));

        var navOrder = new[] { "connection", "dashboard", "enforcement", "timing", "categories", "generation", "users", "advanced" };
        var last = -1;
        foreach (var section in navOrder)
        {
            var index = settings.IndexOf($"<button type=\"button\" data-section=\"{section}\"", StringComparison.Ordinal);
            Assert.True(index > last, $"nav order changed at {section}");
            last = index;
        }

        // No nested form introduced by the sync block.
        Assert.DoesNotContain("id=\"afSyncForm\"", settings);
    }

    [Fact]
    public void SettingsJs_ContainsSyncSettingsAndQueueHandlers()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("afSyncCfgBlock", settingsJs);
        Assert.Contains("AF_SYNC_CONFIG_KEYS", settingsJs);
        Assert.Contains("afSyncCfgSaveBtn", settingsJs);
        Assert.Contains("/AngelFin/synchronization/settings", settingsJs);
        Assert.Contains("driftMinAnchorsPerThird", settingsJs);
        Assert.Contains("editionChangeMinJumpMs", settingsJs);
        Assert.Contains("driftSnapTolerance", settingsJs);
        Assert.Contains("timingOnlyMaxConfidence", settingsJs);
        Assert.Contains("fingerprintMinMatchedAnchors", settingsJs);
        Assert.Contains("termAnchorSearchRangeMs", settingsJs);
        Assert.Contains("enableCoarseEntrySnap", settingsJs);
        Assert.Contains("coarseSnapWindowMs", settingsJs);
        Assert.Contains("coarseSnapPadMs", settingsJs);
        Assert.Contains("ffmpegPath", settingsJs);
        Assert.Contains("audioMinConfidence", settingsJs);
        Assert.Contains("audioWindowCount", settingsJs);
        Assert.Contains("audioWindowSeconds", settingsJs);
        Assert.Contains("audioValidationToleranceMs", settingsJs);
        Assert.Contains("AF_SYNC_CONFIG_STRINGS", settingsJs);
        Assert.Contains("bindSyncSettings", settingsJs);
        Assert.Contains("loadSyncSettings", settingsJs);
        Assert.Contains("saveSyncSettings", settingsJs);
        Assert.Contains("data-af-queue-action", settingsJs);
        Assert.Contains("afSyncQueueAction", settingsJs);
        Assert.Contains("/AngelFin/synchronization/queue/pause", settingsJs);
        Assert.Contains("/AngelFin/synchronization/queue/resume", settingsJs);
        Assert.Contains("/AngelFin/synchronization/queue/cancel", settingsJs);
        Assert.Contains("/AngelFin/synchronization/queue/scan", settingsJs);
        // Wave 7: mode select + auto-match/auto-binding switches + Fix timing action.
        Assert.Contains("afSyncCfg-mode", settingsJs);
        Assert.Contains("autoAnalyzeOnMatch", settingsJs);
        Assert.Contains("autoAcceptBinding", settingsJs);
        Assert.Contains("AF_SYNC_MODE_PRESETS", settingsJs);
        Assert.Contains("/AngelFin/synchronization/fix", settingsJs);
        Assert.Contains("data-af-sync-action", settingsJs);
        Assert.Contains("'fix'", settingsJs);
    }

    [Fact]
    public void SyncPanel_RendersFixTimingButton_AsDelegatedButton_NoNestedForm()
    {
        var controller = new AngelFinSynchronizationController();
        var html = controller.BuildPanelHtml("flt_sync_ui_movie", null, null, null);

        Assert.Contains("<button type='button' class='btn btn-s af-sync-fix' data-af-sync-action='fix'>Fix timing</button>", html);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SyncPanel_PossibleDifferentEdition_RendersWarningAndQueueControls()
    {
        var key = new SynchronizationKey(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            string.Empty, string.Empty, "flt_sync_ui_movie", "rev-ui-movie");
        var storeDir = Path.Combine(_dir, "sync-store");
        var store = new JsonSynchronizationStore(storeDir);
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.PossibleDifferentEdition,
            Method = SynchronizationMethod.SubtitleAnchors,
            Confidence = 0.42,
            MatchedAnchors = 10,
            TotalAnchors = 10,
            RequiresReview = true,
            AlgorithmVersion = 1,
            SettingsVersion = 1,
            AnalyzedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
            ReviewReason = "abrupt timing change near 01:04:00 (Δ 45.4 s) — possible different edition",
            DiscontinuityReferenceMs = 3_840_000,
            DiscontinuityLocalMs = 3_885_400,
            DiscontinuityDeltaMs = 45_400,
            DiscontinuitySegmentCount = 2
        });
        var priorService = AngelFinRuntime.SynchronizationService;
        var priorStore = AngelFinRuntime.SynchronizationStore;
        var priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
        try
        {
            AngelFinRuntime.SynchronizationStore = store;
            AngelFinRuntime.SynchronizationService = new FilterSynchronizationService(store, warn: null);
            AngelFinRuntime.SynchronizationAnalysisQueue = null;

            var controller = new AngelFinSynchronizationController();
            var html = controller.BuildPanelHtml("flt_sync_ui_movie", null, null, null);

            Assert.Contains("warning: possible different edition — automatic correction withheld; detected a 45.4 s timing change near 01:04:00", html);
            Assert.Contains("Possible different edition (Δ 45.4 s near 01:04:00)", html);
            Assert.Contains("af-sync-warning", html);
            Assert.Contains("data-af-queue-action='pause'", html);
            Assert.Contains("data-af-queue-action='resume'", html);
            Assert.Contains("data-af-queue-action='scan'", html);
            Assert.Contains("Analyze unprocessed filters", html);
            Assert.Contains("data-queue-status='1'", html);
            Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AngelFinRuntime.SynchronizationService = priorService;
            AngelFinRuntime.SynchronizationStore = priorStore;
            AngelFinRuntime.SynchronizationAnalysisQueue = priorQueue;
        }
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }
}
