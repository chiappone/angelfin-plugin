using System;
using System.Collections.Generic;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Wave 1/9 dashboard/UI assertions: the Filters table keeps its 6 columns and
/// each row's Actions cell renders a compact timing status pill (aligned /
/// corrected / review / pending) computed server-side in one pass, the empty
/// #afSyncPanel lives in the same Filters card, the panel hides manual offset
/// controls behind an Advanced disclosure, the queue controls live in the
/// Timing settings section, the settings JS carries the delegated
/// data-af-sync-open / data-af-sync-action handlers, and the injected panel
/// fragment never contains a nested &lt;form&gt;.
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
    public void FiltersTable_KeepsSixColumns_AndRendersTimingPillInActionsCell()
    {
        var store = new JsonSynchronizationStore(Path.Combine(_dir, "sync-store-aligned"));
        var key = new SynchronizationKey(Guid.NewGuid(), string.Empty, string.Empty, "flt_sync_ui_movie", "rev-ui-movie");
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.AlreadyAligned,
            Method = SynchronizationMethod.SubtitleAnchors,
            Confidence = 0.9,
            OffsetMs = 0,
            ScaleFactor = 1.0,
            AlgorithmVersion = 1,
            SettingsVersion = 1
        });
        AngelFinRuntime.SynchronizationStore = store;
        AngelFinRuntime.SynchronizationService = new FilterSynchronizationService(store, warn: null);

        var html = IndexHtml();

        Assert.Contains(
            "<th>Filter</th><th>Work</th><th>Compatibility</th><th>Coverage</th><th>Published</th><th>Actions</th>",
            html);
        Assert.DoesNotContain("<th>Timing</th>", html);

        var movieRow = FilterRow(html, "flt_sync_ui_movie");
        Assert.Equal(6, movieRow.Split("<td").Length - 1);
        Assert.Contains(
            "<button type='button' class='af-sync-pill ok' data-af-sync-open data-filter-id='flt_sync_ui_movie'",
            movieRow);
        Assert.Contains(">aligned</button>", movieRow);
        Assert.Contains("data-filter-delete='flt_sync_ui_movie'", movieRow);
        Assert.DoesNotContain(">Timing</button>", movieRow);

        var seriesRow = FilterRow(html, "flt_sync_ui_series");
        Assert.Equal(6, seriesRow.Split("<td").Length - 1);
        Assert.Contains(
            "<button type='button' class='af-sync-pill' data-af-sync-open data-filter-id='flt_sync_ui_series'",
            seriesRow);
        Assert.Contains(">not analyzed</button>", seriesRow);
        Assert.Contains("data-filter-delete='flt_sync_ui_series'", seriesRow);
        Assert.DoesNotContain(">Timing</button>", seriesRow);
    }

    [Fact]
    public void FiltersTable_NoPill_WhenSyncServiceUnavailable()
    {
        // Ctor leaves store/service null.
        var html = IndexHtml();

        Assert.DoesNotContain("af-sync-pill", html);
        Assert.DoesNotContain("data-af-sync-open", html);
        Assert.Contains("data-filter-delete='flt_sync_ui_movie'", FilterRow(html, "flt_sync_ui_movie"));
    }

    [Fact]
    public void SyncRowStates_MapsAlignedCorrectedReviewPending_AndManualOverride()
    {
        var entries = new List<EntryAdjustment>();
        for (var i = 0; i < 59; i++)
        {
            entries.Add(new EntryAdjustment { EntryIndex = i, OriginalStartMs = 48000, StartMs = 47505, EndMs = 51952 });
        }

        var results = new[]
        {
            new SynchronizationResult
            {
                FilterId = "f_aligned",
                Status = SynchronizationState.AlreadyAligned,
                Confidence = 0.9
            },
            new SynchronizationResult
            {
                FilterId = "f_corrected",
                Status = SynchronizationState.ConstantOffset,
                OffsetMs = 1958,
                Confidence = 0.7778,
                RequiresReview = true,
                ReviewReason = "holdout set too small for validation; only lower-confidence (non-wordlist) anchors",
                EntryAdjustments = entries,
                DiagnosticsJson = "{\"coarseSnap\":{\"snappedEntries\":59,\"languageEntries\":71,\"snapRatio\":0.831}}"
            },
            new SynchronizationResult
            {
                FilterId = "f_review",
                Status = SynchronizationState.LowConfidence,
                Confidence = 0.3,
                RequiresReview = true,
                ReviewReason = "low confidence"
            },
            new SynchronizationResult
            {
                FilterId = "f_approved",
                Status = SynchronizationState.LowConfidence,
                Confidence = 0.4,
                OffsetMs = 1500,
                ApprovedForEnforcement = true
            },
            new SynchronizationResult
            {
                FilterId = "f_failed",
                Status = SynchronizationState.Failed,
                ReviewReason = "analysis failed: no cues"
            }
        };
        var manual = new[]
        {
            new ManualTimingAdjustment
            {
                FilterId = "f_manual",
                MediaItemId = Guid.NewGuid().ToString("D"),
                OffsetMs = 2000,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }
        };
        var queued = new HashSet<string>(new[] { "f_queued" }, StringComparer.Ordinal);

        var states = AngelFinDashboardController.BuildSyncRowStates(results, manual, queued);

        Assert.Equal(SyncRowPillState.Aligned, states["f_aligned"].State);
        Assert.Equal("aligned", states["f_aligned"].Label);
        Assert.Equal("ok", states["f_aligned"].CssClass);

        Assert.Equal(SyncRowPillState.Corrected, states["f_corrected"].State);
        Assert.Equal("corrected +1.958 s · snapped 59/71", states["f_corrected"].Label);
        Assert.Equal("ok", states["f_corrected"].CssClass);

        Assert.Equal(SyncRowPillState.Review, states["f_review"].State);
        Assert.Equal("review", states["f_review"].Label);
        Assert.Equal("warn", states["f_review"].CssClass);
        Assert.Equal("low confidence", states["f_review"].Tooltip);

        Assert.Equal(SyncRowPillState.Corrected, states["f_approved"].State);
        Assert.Equal("corrected +1.500 s", states["f_approved"].Label);

        Assert.Equal(SyncRowPillState.Corrected, states["f_manual"].State);
        Assert.Equal("corrected +2.000 s", states["f_manual"].Label);
        Assert.Equal("ok", states["f_manual"].CssClass);

        Assert.Equal(SyncRowPillState.Pending, states["f_queued"].State);
        Assert.Equal("pending", states["f_queued"].Label);
        Assert.Equal(string.Empty, states["f_queued"].CssClass);

        Assert.Equal(SyncRowPillState.Pending, states["f_failed"].State);
        Assert.Equal("failed", states["f_failed"].Label);
    }

    [Fact]
    public void FiltersTable_ReviewRow_ShowsAmberPillAndRowFixButton()
    {
        var store = new JsonSynchronizationStore(Path.Combine(_dir, "sync-store-review"));
        var key = new SynchronizationKey(Guid.NewGuid(), string.Empty, string.Empty, "flt_sync_ui_movie", "rev-ui-movie");
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.LowConfidence,
            Method = SynchronizationMethod.SubtitleAnchors,
            Confidence = 0.3,
            RequiresReview = true,
            ReviewReason = "low confidence",
            AlgorithmVersion = 1,
            SettingsVersion = 1
        });
        AngelFinRuntime.SynchronizationStore = store;
        AngelFinRuntime.SynchronizationService = new FilterSynchronizationService(store, warn: null);

        var row = FilterRow(IndexHtml(), "flt_sync_ui_movie");

        Assert.Contains("<button type='button' class='af-sync-pill warn' data-af-sync-open data-filter-id='flt_sync_ui_movie' title='low confidence'>review</button>", row);
        Assert.Contains("<button type='button' class='btn btn-s af-sync-fix' data-af-sync-action='fix' data-filter-id='flt_sync_ui_movie'>Fix timing</button>", row);
        Assert.Equal(6, row.Split("<td").Length - 1);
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
        Assert.Contains("[data-af-sync-open]", settingsJs);
        Assert.Contains("afSyncOpenPanel", settingsJs);
        Assert.Contains("afSyncRowFix", settingsJs);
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
        // Wave 9: manual controls sit behind the Advanced disclosure; queue controls left the panel.
        Assert.Contains("<details class='af-sync-advanced'><summary>Advanced</summary>", html);
        Assert.DoesNotContain("data-af-queue-action", html);
        Assert.DoesNotContain("data-queue-status", html);
    }

    [Fact]
    public void SyncPanel_ManualControls_LiveInsideAdvancedDisclosure()
    {
        var controller = new AngelFinSynchronizationController();
        var html = controller.BuildPanelHtml("flt_sync_ui_movie", null, null, null);

        var advancedStart = html.IndexOf("<details class='af-sync-advanced'><summary>Advanced</summary>", StringComparison.Ordinal);
        Assert.True(advancedStart > 0);
        var advancedEnd = html.IndexOf("</details>", advancedStart, StringComparison.Ordinal);
        Assert.True(advancedEnd > advancedStart);
        var advanced = html.Substring(advancedStart, advancedEnd - advancedStart);

        foreach (var marker in new[]
                 {
                     "afSyncOffset",
                     "data-af-sync-action='adjust'",
                     "data-af-sync-action='apply-manual'",
                     "data-af-sync-action='apply'",
                     "data-af-sync-action='reset'",
                     "data-af-sync-action='toggle-disable'",
                     "Apply correction",
                     "Reset correction",
                     "Disable synchronization"
                 })
        {
            Assert.Contains(marker, advanced);
        }

        var visible = html.Substring(0, advancedStart);
        foreach (var marker in new[]
                 {
                     "af-sync-summary",
                     "Status",
                     "Method",
                     "Timing adjustment",
                     "Speed adjustment",
                     "Matched anchors",
                     "Median error",
                     "Edition differences",
                     "data-af-sync-action='analyze'",
                     "data-af-sync-action='fix'",
                     "data-af-sync-action='preview'",
                     "Preview correction",
                     "id='afSyncNote'",
                     "id='afSyncPreview'"
                 })
        {
            Assert.Contains(marker, visible);
        }

        Assert.DoesNotContain("afSyncOffset", visible);
        Assert.DoesNotContain("data-af-sync-action='adjust'", visible);
        Assert.DoesNotContain("data-af-sync-action='toggle-disable'", visible);
    }

    [Fact]
    public void SettingsPageHtml_CarriesMirroredSyncStyles()
    {
        var settingsHtml = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-open", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-pill", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-pill.ok", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-pill.warn", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-sync-advanced", settingsHtml);
        Assert.Contains("#AngelFinSettingsPage .af-sync-queue", settingsHtml);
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

        // Wave 9: background analysis queue status + Pause/Resume/Cancel/Scan
        // controls live in this static block (next to the mode select), not in
        // the per-filter panel.
        Assert.Contains("id=\"afSyncQueue\"", settings);
        Assert.Contains("id=\"afSyncQueueStatus\" data-queue-status=\"1\"", settings);
        Assert.Contains("data-af-queue-action=\"pause\"", settings);
        Assert.Contains("data-af-queue-action=\"resume\"", settings);
        Assert.Contains("data-af-queue-action=\"cancel\"", settings);
        Assert.Contains("data-af-queue-action=\"scan\"", settings);
        Assert.Contains("Pause analysis", settings);
        Assert.Contains("Resume analysis", settings);
        Assert.Contains("Cancel pending", settings);
        Assert.Contains("Analyze unprocessed filters", settings);
        var queueStart = settings.IndexOf("id=\"afSyncQueue\"", StringComparison.Ordinal);
        var enabledStart = settings.IndexOf("id=\"afSyncCfg-enabled\"", StringComparison.Ordinal);
        Assert.True(queueStart > blockStart && queueStart < enabledStart && queueStart < categoriesStart);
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
        // Wave 9: queue status line + controls wired in the settings-section JS
        // (inside bindSyncSettings), status text built from GET /queue.
        Assert.Contains("afSyncQueueStatusText", settingsJs);
        Assert.Contains("loadSyncQueueStatus", settingsJs);
        Assert.Contains("afSyncQueueNote", settingsJs);
        Assert.Contains("afSyncQueueAction(queueBtn, block)", settingsJs);
        Assert.Contains("/AngelFin/synchronization/queue'", settingsJs);
        Assert.Contains("data-af-sync-open", settingsJs);
        Assert.Contains("afSyncRowFix", settingsJs);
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
    public void SyncPanel_PossibleDifferentEdition_RendersWarning_AndNoQueueControls()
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
            Assert.Contains("<details class='af-sync-advanced'><summary>Advanced</summary>", html);
            Assert.DoesNotContain("data-af-queue-action='pause'", html);
            Assert.DoesNotContain("data-af-queue-action='resume'", html);
            Assert.DoesNotContain("data-af-queue-action='scan'", html);
            Assert.DoesNotContain("Analyze unprocessed filters", html);
            Assert.DoesNotContain("data-queue-status='1'", html);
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
