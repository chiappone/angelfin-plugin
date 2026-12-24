using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Series filters wave 4a: dashboard UI for series filters — picker series
/// rows + season selection markers (controller inline script and the mirrored
/// settings-page JS), the Series batches table in the Generation card, and
/// schema-v3 series rows in the Filters table (episode count, aggregate
/// coverage, per-episode cells, published bridge via batches).
/// </summary>
public sealed class AngelFinDashboardSeriesTests : IDisposable
{
    private const string SeriesDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking_bad_2008",
          "revisionId": "rev-series-1",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot",
              "edition": { "name": "theatrical", "runtimeMs": 3480000 },
              "coverage": { "language": "complete", "sexNudity": "complete", "violence": "complete", "substances": "complete" },
              "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 2, "episodeTitle": "Cat's in the Bag",
              "edition": { "name": "theatrical", "runtimeMs": 3000000 },
              "coverage": { "language": "complete", "sexNudity": "complete", "violence": "partial" },
              "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 3, "episodeTitle": "…And the Bag's in the River",
              "edition": { "name": "theatrical", "runtimeMs": 3000000 },
              "coverage": { "language": "complete", "sexNudity": "notAnalyzed", "violence": "notAnalyzed" },
              "entries": [] }
          ]
        }
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly string? _priorGenDir;
    private readonly ICommunityPublicationStore? _priorPubStore;

    public AngelFinDashboardSeriesTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-series-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_genDir);

        _priorFilters = AngelFinRuntime.Filters;
        _priorGenDir = AngelFinRuntime.GenerationDirectory;
        _priorPubStore = AngelFinRuntime.CommunityPublicationStore;

        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        AngelFinRuntime.GenerationDirectory = _genDir;
        AngelFinRuntime.CommunityPublicationStore = null;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.GenerationDirectory = _priorGenDir;
        AngelFinRuntime.CommunityPublicationStore = _priorPubStore;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void SeedSeriesDoc()
    {
        File.WriteAllText(
            Path.Combine(_filterDir, "flt_breaking_bad_2008.json"),
            SeriesDocJson);
    }

    private SeriesGenerationBatch Batch(
        string batchId,
        SeriesBatchStatus status,
        int episodeCount,
        DateTimeOffset updatedUtc,
        string seriesTitle = "Breaking Bad",
        int? seriesYear = 2008,
        string? localFilterId = null,
        string? localDeployError = null,
        string? communityFilterId = null,
        string? communityRevisionId = null,
        string? communityIngestError = null,
        string? assemblyError = null)
    {
        var episodes = Enumerable.Range(1, episodeCount)
            .Select(n => new SeriesBatchEpisode(
                $"ep-{n}", 1, n, $"Episode {n}", $"job-{batchId}-{n}", Reused: false))
            .ToList();
        return new SeriesGenerationBatch(
            BatchId: batchId,
            SeriesItemId: Guid.NewGuid().ToString("N"),
            SeriesTitle: seriesTitle,
            SeriesTmdbId: 1396,
            SeriesYear: seriesYear,
            SeasonScope: null,
            Status: status,
            CreatedUtc: updatedUtc,
            UpdatedUtc: updatedUtc,
            Episodes: episodes,
            LocalFilterId: localFilterId,
            LocalDeployError: localDeployError,
            CommunityFilterId: communityFilterId,
            CommunityRevisionId: communityRevisionId,
            CommunityIngestError: communityIngestError,
            AssemblyError: assemblyError);
    }

    private void SeedBatch(SeriesGenerationBatch batch) =>
        new SeriesGenerationBatchStore(_genDir).Upsert(batch);

    private static string IndexHtml() =>
        (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

    private static string GenerateHtml() =>
        (new AngelFinDashboardController().Generate() as ContentResult)?.Content ?? string.Empty;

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

    // ---- 1.1 picker markers (controller inline script + settings JS) ----

    [Fact]
    public void DashboardPicker_Markers_PresentInControllerHtml_AndBehaviorInSettingsJs()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");
        foreach (var html in new[] { IndexHtml(), GenerateHtml() })
        {
            Assert.Contains("Generate a filter for a movie or series", html);
            Assert.Contains("search movies & series by title…", html);
            Assert.Contains("aria-label='title search'", html);
            Assert.Contains("gen-search-input", html);
            Assert.Contains("gen-search-btn", html);
            Assert.Contains("gen-search-results", html);
            Assert.Contains("No generation jobs yet.", html);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        }

        // The settings module carries the picker/series behavior (the server
        // HTML is markup-only now that there is no standalone page).
        foreach (var marker in new[]
        {
            "<th>Type</th>", "gen-series-generate", "gen-series-regenerate",
            "Generate series", "Regenerate series", "/AngelFin/generation-episodes",
            "seriesItemId", "gen-season-cb", "seriesBatch", "gen-series-panel",
            "gen-series-confirm", "gen-series-cancel", "Season 0 (Specials)",
            "Generate selected", "Regenerate selected", "select at least one season",
            "Series generation queued — refreshing…",
            "Already queued/running — duplicate request, nothing new queued."
        })
        {
            Assert.Contains(marker, settingsJs);
        }
    }

    [Fact]
    public void SettingsJs_MirrorsSeriesPickerMarkers()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        foreach (var marker in new[]
                 {
                     "gen-series-generate", "gen-series-regenerate", "Generate series", "Regenerate series",
                     "/AngelFin/generation-episodes", "seriesItemId", "gen-season-cb", "seriesBatch",
                     "gen-series-panel", "gen-series-confirm", "gen-series-cancel",
                     "Season 0 (Specials)", "Generate selected", "Regenerate selected",
                     "select at least one season", "Series generation queued — refreshing…",
                     "Already queued/running — duplicate request, nothing new queued.", "<th>Type</th>"
                 })
        {
            Assert.Contains(marker, settingsJs);
        }

        // Season panel expansion is wired from both button classes and keeps
        // the in-shell queue refresh (never window.location.reload()).
        Assert.Contains("openSeasonPanel", settingsJs);
        Assert.Contains("submitSeries", settingsJs);
        Assert.Contains("refreshQueues", settingsJs);
    }

    // ---- 1.3 Filters table: v3 series rows ----

    [Fact]
    public void FiltersCard_V3SeriesRow_RendersEpisodeCountAggregateCoverageAndPerEpisodeCells()
    {
        SeedSeriesDoc();

        var html = IndexHtml();
        var row = FilterRow(html, "flt_breaking_bad_2008");

        Assert.Contains("Breaking Bad (2008)", row);
        Assert.Contains("<span class='mono muted'>3 episodes</span>", row);
        Assert.DoesNotContain("<td>series</td>", row);

        // Edition column was removed: 6 cells = Filter, Work, Compatibility,
        // Coverage, Published, Actions.
        Assert.Equal(6, row.Split("<td").Length - 1);

        // Aggregate coverage across episode blocks:
        // language complete on all 3 episodes → Complete;
        // violence complete/partial/notAnalyzed → Partial;
        // misc absent everywhere → NotAnalyzed.
        Assert.Contains("<span class='status-pill ok'>language=Complete</span>", row);
        Assert.Contains("<span class='status-pill warn'>violence=Partial</span>", row);
        Assert.Contains("misc=NotAnalyzed", row);

        // The removed Match status / Bound edition columns left no per-episode
        // placeholders behind, and the row carries no revision/binding cells.
        Assert.DoesNotContain("per episode", row);
        Assert.DoesNotContain("rev-series-1", row);

        // No matching batch → falls back to movie behaviour (unpublished pill).
        Assert.Contains("<td><span class='status-pill'>unpublished</span></td>", row);
        Assert.DoesNotContain(">published<", row);
    }

    [Fact]
    public void FiltersCard_V3SeriesRow_BridgesPublication_ViaBatchLocalFilterId()
    {
        SeedSeriesDoc();
        SeedBatch(Batch(
            "sgb-aaaa1111-20261219120000000",
            SeriesBatchStatus.Completed,
            episodeCount: 2,
            updatedUtc: new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero),
            localFilterId: "flt_breaking_bad_2008",
            communityFilterId: "flt_registry_series_chain",
            communityRevisionId: "rev-series-42"));

        var pubStore = new CommunityPublicationStore(Path.Combine(_dir, "community-pub-primary"));
        pubStore.Record(new CommunityPublication(
            "flt_registry_series_chain", "rev-series-42", 4, "W/\"etag-42\"",
            new DateTimeOffset(2026, 12, 19, 12, 5, 0, TimeSpan.Zero), "PENDING_REVIEW"));
        AngelFinRuntime.CommunityPublicationStore = pubStore;

        var row = FilterRow(IndexHtml(), "flt_breaking_bad_2008");

        Assert.Contains("<td><span class='status-pill ok'>published</span></td>", row);
        Assert.DoesNotContain("rev-series-42", row);
        Assert.DoesNotContain(">unpublished<", row);
    }

    [Fact]
    public void FiltersCard_V3SeriesRow_BridgesPublication_ViaNormalizedTitleAndYearFallback()
    {
        SeedSeriesDoc();
        // Primary LocalFilterId does NOT match; title/year normalization bridges.
        SeedBatch(Batch(
            "sgb-bbbb2222-20261219120000000",
            SeriesBatchStatus.Completed,
            episodeCount: 1,
            updatedUtc: new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero),
            seriesTitle: "Breaking  Bad!",
            seriesYear: 2008,
            localFilterId: "flt_old_series_slug",
            communityFilterId: "flt_chain_fallback"));

        var pubStore = new CommunityPublicationStore(Path.Combine(_dir, "community-pub-fallback"));
        pubStore.Record(new CommunityPublication(
            "flt_chain_fallback", "rev-fallback-7", 1, null,
            new DateTimeOffset(2026, 12, 19, 12, 5, 0, TimeSpan.Zero), "PENDING_REVIEW"));
        AngelFinRuntime.CommunityPublicationStore = pubStore;

        var row = FilterRow(IndexHtml(), "flt_breaking_bad_2008");

        Assert.Contains("<td><span class='status-pill ok'>published</span></td>", row);
        Assert.DoesNotContain("rev-fallback-7", row);
    }

    [Fact]
    public void FiltersCard_V3SeriesRow_BatchIngestError_ShowsUnpublishedPillWithErrorTooltip()
    {
        SeedSeriesDoc();
        SeedBatch(Batch(
            "sgb-cccc3333-20261219120000000",
            SeriesBatchStatus.Completed,
            episodeCount: 1,
            updatedUtc: new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero),
            localFilterId: "flt_breaking_bad_2008",
            communityIngestError: "registry returned 400"));

        var row = FilterRow(IndexHtml(), "flt_breaking_bad_2008");

        Assert.Contains("<td><span class='status-pill' title='registry returned 400'>unpublished</span></td>", row);
        Assert.DoesNotContain("publish failed", row);
    }

    // ---- 1.2 Generation card: Series batches table ----

    [Fact]
    public void GenerationCard_RendersSeriesBatchesTable_AboveJobsTable()
    {
        var store = new GenerationConfigStore(_genDir, _ => { });
        store.Save(new GenerationConfig { GenerationEnabled = true });
        var queue = new GenerationJobQueue(_genDir, store, time: null, warn: _ => { });
        queue.Enqueue(new GenerationJobRequest("movie-1", null, ["language"]), "fp");

        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        SeedBatch(Batch(
            "sgb-aaaa1111-20261219130000000",
            SeriesBatchStatus.Completed,
            episodeCount: 2,
            updatedUtc: t0.AddMinutes(3),
            localFilterId: "flt_breaking_bad_2008",
            communityFilterId: "flt_chain_abcdefghijklmnop",
            communityRevisionId: "rev_0123456789abcdef"));
        SeedBatch(Batch(
            "sgb-bbbb2222-20261219130000000",
            SeriesBatchStatus.Failed,
            episodeCount: 1,
            updatedUtc: t0.AddMinutes(2),
            seriesTitle: "The Wire",
            seriesYear: 2002,
            localDeployError: "deploy disk full",
            assemblyError: "assemble boom",
            communityIngestError: "registry returned 400"));
        SeedBatch(Batch(
            "sgb-cccc3333-20261219130000000",
            SeriesBatchStatus.Queued,
            episodeCount: 3,
            updatedUtc: t0.AddMinutes(1),
            seriesTitle: "Mad Men",
            seriesYear: 2007));

        var html = IndexHtml();

        Assert.Contains("<h3>Series batches</h3>", html);
        Assert.Contains("<th>Batch</th><th>Series</th><th>Episodes</th><th>Status</th><th>Deployed</th><th>Community</th><th>Updated (UTC)</th>", html);

        // Above the existing jobs table.
        Assert.True(
            html.IndexOf("<h3>Series batches</h3>", StringComparison.Ordinal)
            < html.IndexOf("<table><tr><th>Job</th>", StringComparison.Ordinal),
            "Series batches table must render above the jobs table");

        // Batch row: short id, series title, episode count, status pills.
        Assert.Contains("sgb-aaaa1111…", html);
        Assert.Contains("Breaking Bad", html);
        Assert.Contains("2 episodes", html);
        Assert.Contains("<span class='status-pill ok'><span class='dot'></span>completed</span>", html);
        Assert.Contains("<span class='status-pill err'><span class='dot'></span>failed</span>", html);
        Assert.Contains("<span class='status-pill warn'><span class='dot'></span>queued</span>", html);
        Assert.Contains("1 episode</td>", html);
        Assert.Contains("3 episodes</td>", html);

        // Deployed pill + filter id; deploy-failed warn pill with tooltip.
        Assert.Contains("<span class='status-pill ok'>deployed</span> <span class='mono'>flt_breaking_bad_2008</span>", html);
        Assert.Contains("title='deploy disk full'>deploy failed</span>", html);

        // Community: published pill + short revision id; publish-failed pill title.
        Assert.Contains("<span class='status-pill ok'><span class='dot'></span>published</span> <span class='mono'>rev_0123456789…</span>", html);
        Assert.Contains("title='registry returned 400'><span class='dot'></span>publish failed</span>", html);
        Assert.Contains("not published", html);

        // Assembly-failed pill carries the error as tooltip.
        Assert.Contains("title='assemble boom'>assembly failed</span>", html);

        // Updated timestamp column.
        Assert.Contains("2026-12-19 12:03:00", html);
    }

    [Fact]
    public void GenerationCard_NoSeriesBatchesTable_WhenStoreAbsent()
    {
        var html = IndexHtml();

        Assert.Contains("No generation jobs yet. Search for a movie or series above and press Generate to queue a filter.", html);
        Assert.DoesNotContain("<h3>Series batches</h3>", html);
    }

    [Fact]
    public void GenerationCard_SeriesBatches_CapsAtLatest25_WithMutedCount()
    {
        var baseTime = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 27; i++)
        {
            SeedBatch(Batch(
                $"sgb-{i:D2}aabbccdd-20261219000000000",
                SeriesBatchStatus.Queued,
                episodeCount: 1,
                updatedUtc: baseTime.AddMinutes(i),
                seriesTitle: $"Series {i:D2}",
                seriesYear: 2000 + i));
        }

        var html = IndexHtml();

        Assert.Contains("showing the latest 25 of 27", html);
        Assert.Contains("Series 26", html);
        Assert.Contains("Series 02", html);
        Assert.DoesNotContain("Series 01", html);
        Assert.DoesNotContain("Series 00", html);
    }
}
