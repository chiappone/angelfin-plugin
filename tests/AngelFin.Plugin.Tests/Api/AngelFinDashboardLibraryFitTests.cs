using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Tests.Discovery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Pre-flight Compatibility column on the Filters tab: header cell placement,
/// per-state verdict markup, the summary line (search-filtered + all pages),
/// unavailable/unscanned inventory handling and the settings/CSS mirrors.
/// </summary>
public sealed class AngelFinDashboardLibraryFitTests : IDisposable
{
    private const string GladiatorDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_gladiator_2000",
          "revisionId": "rev-gladiator",
          "work": { "tmdbId": 98, "title": "Gladiator", "year": 2000, "mediaType": "movie" },
          "edition": { "name": "Streaming cut", "runtimeMs": 8924000 },
          "entries": []
        }
        """;

    private const string FitDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_fit_film_2020",
          "revisionId": "rev-fit",
          "work": { "tmdbId": 500, "title": "Fit Film", "year": 2020, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 9000000 },
          "entries": []
        }
        """;

    private const string NoLibraryDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_missing_film_1999",
          "revisionId": "rev-missing",
          "work": { "tmdbId": 777, "title": "Missing Film", "year": 1999, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": []
        }
        """;

    private const string NoTmdbDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_no_tmdb_2001",
          "revisionId": "rev-no-tmdb",
          "work": { "title": "No Id Film", "year": 2001, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": []
        }
        """;

    private const string SeriesPartialDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking_bad_2008",
          "revisionId": "rev-series-partial",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot",
              "edition": { "name": "theatrical", "runtimeMs": 3480000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 2, "episodeTitle": "Cat's in the Bag",
              "edition": { "name": "theatrical", "runtimeMs": 3000000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 3, "episodeTitle": "…And the Bag's in the River",
              "edition": { "name": "theatrical", "runtimeMs": 3000000 }, "entries": [] }
          ]
        }
        """;

    private const string SeriesFitsDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_better_call_saul_2015",
          "revisionId": "rev-series-fits",
          "work": { "tmdbId": 60059, "title": "Better Call Saul", "year": 2015, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Uno",
              "edition": { "name": "theatrical", "runtimeMs": 2820000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 2, "episodeTitle": "Mijo",
              "edition": { "name": "theatrical", "runtimeMs": 2850000 }, "entries": [] }
          ]
        }
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly string? _priorGenDir;
    private readonly string? _priorFilterDir;
    private readonly ICommunityPublicationStore? _priorPubStore;

    public AngelFinDashboardLibraryFitTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-library-fit-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_genDir);

        _priorFilters = AngelFinRuntime.Filters;
        _priorGenDir = AngelFinRuntime.GenerationDirectory;
        _priorFilterDir = AngelFinRuntime.FilterDataDirectory;
        _priorPubStore = AngelFinRuntime.CommunityPublicationStore;

        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        AngelFinRuntime.GenerationDirectory = _genDir;
        AngelFinRuntime.FilterDataDirectory = _filterDir;
        AngelFinRuntime.CommunityPublicationStore = null;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.GenerationDirectory = _priorGenDir;
        AngelFinRuntime.FilterDataDirectory = _priorFilterDir;
        AngelFinRuntime.CommunityPublicationStore = _priorPubStore;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void Seed(string fileName, string json) =>
        File.WriteAllText(Path.Combine(_filterDir, fileName), json);

    private void SeedLibraryInventoryDocuments()
    {
        Seed("flt_gladiator_2000.json", GladiatorDocJson);
        Seed("flt_fit_film_2020.json", FitDocJson);
        Seed("flt_missing_film_1999.json", NoLibraryDocJson);
        Seed("flt_no_tmdb_2001.json", NoTmdbDocJson);
        Seed("flt_breaking_bad_2008.json", SeriesPartialDocJson);
        Seed("flt_better_call_saul_2015.json", SeriesFitsDocJson);
    }

    private static LibraryItemInfo Movie(string guid, string? tmdb, long runtimeMs) => new()
    {
        ItemGuid = guid,
        ProviderIds = tmdb is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["Tmdb"] = tmdb },
        RuntimeMs = runtimeMs,
        MediaType = "Movie"
    };

    private static LibraryItemInfo Episode(
        string guid, string seriesTmdb, int season, int episode, long runtimeMs) => new()
    {
        ItemGuid = guid,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "ep-" + guid },
        RuntimeMs = runtimeMs,
        MediaType = "Episode",
        SeriesTmdbId = seriesTmdb,
        SeasonNumber = season,
        EpisodeNumber = episode
    };

    private LibraryInventoryService BuildInventory(params LibraryItemInfo[] items)
    {
        var service = new LibraryInventoryService(
            new FakeLibrarySource(items), Path.Combine(_dir, "inventory-" + Guid.NewGuid().ToString("N")));
        service.FullScan();
        return service;
    }

    private AngelFinDashboardController ControllerWithInventory(LibraryInventoryService inventory)
    {
        var services = new ServiceCollection();
        services.AddSingleton(inventory);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin"),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Administrator")
            }, "test"));
        return new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static string IndexHtml(AngelFinDashboardController controller,
        int? filtersPage = null, string? filtersQ = null) =>
        (controller.Index(filtersPage, jobsPage: 1, filtersQ) as ContentResult)?.Content ?? string.Empty;

    private static string FilterRow(string html, string filterId)
    {
        var start = html.IndexOf($"<tr><td class='mono'>{filterId}</td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"filter row for '{filterId}' not found");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start);
    }

    private static int CountRows(string html)
    {
        const string prefix = "<tr><td class='mono'>";
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(prefix, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += prefix.Length;
        }

        return count;
    }

    private static string ReadEmbedded(string resourcePath)
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private AngelFinDashboardController PopulatedController()
    {
        var inventory = BuildInventory(
            Movie("g1", "98", 10_258_912),
            Movie("f1", "500", 9_060_000),
            Episode("e1", "1396", 1, 1, 3_490_000),
            Episode("e2", "1396", 1, 2, 3_010_000),
            Episode("e3", "1396", 1, 3, 3_660_000),
            Episode("s1", "60059", 1, 1, 2_830_000),
            Episode("s2", "60059", 1, 2, 2_860_000));
        return ControllerWithInventory(inventory);
    }

    [Fact]
    public void FiltersTable_Header_HasNoEditionColumn()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(PopulatedController());

        Assert.Contains(
            "<th>Filter</th><th>Work</th><th>Compatibility</th><th>Coverage</th><th>Published</th><th>Actions</th>",
            html);
        Assert.DoesNotContain("<th>Edition</th>", html);
        Assert.DoesNotContain("<th>Revision</th>", html);
        Assert.DoesNotContain("Match status", html);
        Assert.DoesNotContain("<th>Bound edition</th>", html);
    }

    [Fact]
    public void FiltersTable_Rows_HaveNoRevisionOrBindingCells()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(PopulatedController());
        var gladiator = FilterRow(html, "flt_gladiator_2000");

        // Cell count = Filter, Work, Compatibility, Coverage, Published, Actions.
        Assert.Equal(6, gladiator.Split("<td").Length - 1);
        // No revision cell and no binding/match-status cells.
        Assert.DoesNotContain("rev-gladiator", gladiator);
        Assert.DoesNotContain("unmatched", gladiator);
        Assert.DoesNotContain("per episode", gladiator);
        var series = FilterRow(html, "flt_breaking_bad_2008");
        Assert.Equal(6, series.Split("<td").Length - 1);
        Assert.DoesNotContain("rev-series-partial", series);
        Assert.DoesNotContain("per episode", series);
    }

    [Fact]
    public void FiltersTable_Rows_RenderEveryCompatibilityState()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(PopulatedController());

        // Gladiator: library 10,258,912 ms (2 h 51 m) vs filter 8,924,000 ms (2 h 29 m), Δ 22 m.
        var gladiator = FilterRow(html, "flt_gladiator_2000");
        Assert.Contains(
            "<td><span class='status-pill warn'>incompatible</span> <span class='muted'>library 2 h 51 m vs filter 2 h 29 m (Δ 22 m)</span></td>",
            gladiator);

        // Compatible movie: 9,060,000 ms = 2 h 31 m.
        var fit = FilterRow(html, "flt_fit_film_2020");
        Assert.Contains(
            "<td><span class='status-pill ok'>compatible</span> <span class='muted'>file 2 h 31 m</span></td>",
            fit);

        // No matching library item.
        var missing = FilterRow(html, "flt_missing_film_1999");
        Assert.Contains("<td><span class='status-pill'>no library file</span></td>", missing);

        // Filter has no work.tmdbId.
        var noTmdb = FilterRow(html, "flt_no_tmdb_2001");
        Assert.Contains("<td><span class='status-pill'>no TMDB id</span></td>", noTmdb);

        // Series partial: 2 of 3 episodes compatible, S01E03 mismatches by 11 m.
        var seriesPartial = FilterRow(html, "flt_breaking_bad_2008");
        Assert.Contains(
            "<td><span class='status-pill warn'>compatible 2 of 3 episodes</span> <span class='muted'>S01E03 library 1 h 1 m vs filter 50 m (Δ 11 m)</span></td>",
            seriesPartial);

        // Series all episodes compatible.
        var seriesFits = FilterRow(html, "flt_better_call_saul_2015");
        Assert.Contains("<td><span class='status-pill ok'>compatible 2 of 2 episodes</span></td>", seriesFits);
    }

    [Fact]
    public void FiltersCard_SummaryLine_CountsAllStates_AndSkipsUnknownAndNoWorkId()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(PopulatedController());

        // 2 compatible (movie + series), 2 incompatible (movie + series partial),
        // 1 no library file; NoId filter skipped from the counters.
        Assert.Contains(
            "<p class='muted af-library-fit-summary'>Compatibility: 2 compatible · 2 incompatible · 1 no library file</p>",
            html);
    }

    [Fact]
    public void FiltersCard_SummaryLine_CountsSearchFilteredFilters_NotJustCurrentPage()
    {
        for (var i = 1; i <= 30; i++)
        {
            var json = $$"""
                {"schemaVersion":1,"filterId":"flt_bulk_fit_{{i:D3}}","revisionId":"rev-bulk-{{i:D3}}",
                 "work":{"tmdbId":500,"title":"Bulk Fit {{i:D3}}","year":2020},
                 "edition":{"name":"theatrical","runtimeMs":9000000},
                 "entries":[]}
                """;
            Seed($"flt_bulk_fit_{i:D3}.json", json);
        }

        var inventory = BuildInventory(Movie("f1", "500", 9_050_000));
        var html = IndexHtml(ControllerWithInventory(inventory));

        Assert.Equal(25, CountRows(html));
        Assert.Contains(
            "<p class='muted af-library-fit-summary'>Compatibility: 30 compatible · 0 incompatible · 0 no library file</p>",
            html);
    }

    [Fact]
    public void FiltersCard_SummaryLine_CountsOnlySearchMatchedFilters()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(PopulatedController(), filtersQ: "Gladiator");

        Assert.Contains(
            "<p class='muted af-library-fit-summary'>Compatibility: 0 compatible · 1 incompatible · 0 no library file</p>",
            html);
        Assert.Equal(1, CountRows(html));
    }

    [Fact]
    public void FiltersCard_UnscannedInventory_ShowsNoteAndUnknownCells()
    {
        SeedLibraryInventoryDocuments();
        var inventory = BuildInventory(); // empty snapshot → not scanned yet
        var html = IndexHtml(ControllerWithInventory(inventory));

        Assert.Contains(
            "<p class='muted af-library-fit-summary'>Compatibility: library inventory not scanned yet</p>",
            html);
        var row = FilterRow(html, "flt_gladiator_2000");
        Assert.Contains("<td><span class='muted'>-</span></td>", row);
    }

    [Fact]
    public void FiltersCard_NullRequestServices_RendersUnknownCells_AndOmitsSummary()
    {
        SeedLibraryInventoryDocuments();

        var html = IndexHtml(new AngelFinDashboardController());

        Assert.DoesNotContain("af-library-fit-summary", html);
        var row = FilterRow(html, "flt_gladiator_2000");
        Assert.Contains("<td><span class='muted'>-</span></td>", row);
    }

    [Fact]
    public void CssAndSettingsEmbed_CarryLibraryFitSummaryClass()
    {
        var css = ReadEmbedded("AngelFin.Plugin.Api.AngelFinDashboard.css");
        Assert.Contains(".af-library-fit-summary{margin:0 0 8px}", css);

        var settings = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-library-fit-summary { margin: 0 0 8px; }", settings);
    }
}
