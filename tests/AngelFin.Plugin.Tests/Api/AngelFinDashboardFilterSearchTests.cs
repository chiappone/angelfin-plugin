using System;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Registry;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Filters tab search box: server-side filtersQ matching (title / filter id /
/// revision / edition / year / series episode titles, case-insensitive), the
/// GET search form + Clear link, matched-count summary and empty state, pager
/// links preserving the query, HTML escaping, and the settings-shell / CSS
/// mirrors for the in-shell search handling.
/// </summary>
public sealed class AngelFinDashboardFilterSearchTests : IDisposable
{
    private const string RowPrefix = "<tr><td class='mono'>";

    private const string BearDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_the_bear_2022",
          "revisionId": "rev-bear-1",
          "work": { "title": "The Bear", "year": 2022, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 1800000 },
          "entries": []
        }
        """;

    private const string FightClubDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_fight_club_1999",
          "revisionId": "rev-fight-1",
          "work": { "title": "Fight Club", "year": 1999, "mediaType": "movie" },
          "edition": { "name": "extended", "runtimeMs": 8280000 },
          "entries": []
        }
        """;

    private const string BreakingBadDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking_bad_2008",
          "revisionId": "rev-series-1",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
          "episodes": [
            { "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot",
              "edition": { "name": "theatrical", "runtimeMs": 3480000 },
              "coverage": { "language": "complete" },
              "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 2, "episodeTitle": "Cat's in the Bag",
              "edition": { "name": "theatrical", "runtimeMs": 3000000 },
              "coverage": { "language": "complete" },
              "entries": [] }
          ]
        }
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly string? _priorGenDir;
    private readonly string? _priorFilterDataDirectory;
    private readonly ICommunityPublicationStore? _priorPubStore;

    public AngelFinDashboardFilterSearchTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-filter-search-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_genDir);

        _priorFilters = AngelFinRuntime.Filters;
        _priorGenDir = AngelFinRuntime.GenerationDirectory;
        _priorFilterDataDirectory = AngelFinRuntime.FilterDataDirectory;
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
        AngelFinRuntime.FilterDataDirectory = _priorFilterDataDirectory;
        AngelFinRuntime.CommunityPublicationStore = _priorPubStore;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void Seed(string fileName, string json) =>
        File.WriteAllText(Path.Combine(_filterDir, fileName), json);

    private void SeedStandardThree()
    {
        Seed("flt_the_bear_2022.json", BearDocJson);
        Seed("flt_fight_club_1999.json", FightClubDocJson);
        Seed("flt_breaking_bad_2008.json", BreakingBadDocJson);
    }

    private static string IndexHtml(string? filtersQ = null, int? filtersPage = null, int? jobsPage = null) =>
        (new AngelFinDashboardController().Index(filtersPage, jobsPage, filtersQ) as ContentResult)?.Content
        ?? string.Empty;

    private static string ReadEmbedded(string resourcePath)
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static int CountRows(string html)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(RowPrefix, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += RowPrefix.Length;
        }

        return count;
    }

    private static string FilterRow(string html, string filterId)
    {
        var start = html.IndexOf($"<tr><td class='mono'>{filterId}</td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"filter row for '{filterId}' not found");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start);
    }

    private static string FiltersCard(string html)
    {
        var start = html.IndexOf("<div class='card' id='filters'>", StringComparison.Ordinal);
        Assert.True(start >= 0, "filters card not found");
        var next = html.IndexOf("<div class='card'>", start, StringComparison.Ordinal);
        Assert.True(next > start, "next card after filters card not found");
        return html.Substring(start, next - start);
    }

    private static void AssertSearchFormMarkup(string html, string expectedValue, bool expectClear)
    {
        Assert.Contains("<form method='get' action='/AngelFin' class='af-filter-search' role='search'>", html);
        Assert.Contains(
            $"<input type='text' name='filtersQ' value='{expectedValue}' placeholder='Search loaded filters — title, filter ID, edition…' aria-label='Search loaded filters'/>",
            html);
        Assert.Contains("<button class='btn btn-s' type='submit'>Search</button>", html);
        if (expectClear)
        {
            Assert.Contains(
                "<a class='btn btn-s af-filter-search-clear' href='/AngelFin?filtersPage=1#filters'>Clear</a>",
                html);
        }
        else
        {
            Assert.DoesNotContain("af-filter-search-clear", html);
        }
    }

    [Fact]
    public void Search_ByTitle_ShowsMatchingRow_Count_Summary_AndClearLink()
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: "bear");

        // Only the Bear row renders, with its delete form untouched.
        var bearRow = FilterRow(html, "flt_the_bear_2022");
        Assert.Contains("<form method='post' action='/AngelFin/filters/delete' class='af-filter-delete' data-confirm='", bearRow);
        Assert.Contains("<input type='hidden' name='filterId' value='flt_the_bear_2022'/>", bearRow);
        Assert.Contains("data-filter-delete='flt_the_bear_2022'", bearRow);
        Assert.Contains("Delete</button>", bearRow);
        Assert.DoesNotContain("flt_fight_club_1999", html);
        Assert.DoesNotContain("flt_breaking_bad_2008", html);
        Assert.Equal(1, CountRows(html));

        // Header count shows the matched count; summary line names matched/total.
        Assert.Contains("<span class='count'>1</span>", html);
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>1 of 3 loaded filters match \"bear\".</p>",
            html);

        // Search input echoes the query and the Clear link renders only with a query.
        AssertSearchFormMarkup(html, "bear", expectClear: true);
    }

    [Fact]
    public void Search_ByFilterIdSubstring_ShowsOnlyFightClub()
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: "flt_fight");

        Assert.Contains("flt_fight_club_1999", html);
        Assert.DoesNotContain("flt_the_bear_2022", html);
        Assert.DoesNotContain("flt_breaking_bad_2008", html);
        Assert.Equal(1, CountRows(html));
        Assert.Contains("<span class='count'>1</span>", html);
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>1 of 3 loaded filters match \"flt_fight\".</p>",
            html);
        AssertSearchFormMarkup(html, "flt_fight", expectClear: true);
    }

    [Theory]
    [InlineData("BEAR", "BEAR")]
    [InlineData("  bear  ", "bear")]
    public void Search_IsCaseInsensitive_AndTrimsWhitespace(string filtersQ, string echoed)
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: filtersQ);

        Assert.Contains("flt_the_bear_2022", html);
        Assert.DoesNotContain("flt_fight_club_1999", html);
        Assert.DoesNotContain("flt_breaking_bad_2008", html);
        Assert.Equal(1, CountRows(html));
        Assert.Contains("<span class='count'>1</span>", html);
        Assert.Contains(
            $"<p class='muted af-filter-search-summary'>1 of 3 loaded filters match \"{echoed}\".</p>",
            html);
        AssertSearchFormMarkup(html, echoed, expectClear: true);
    }

    [Fact]
    public void Search_ByEdition_ShowsOnlyFightClub()
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: "extended");

        Assert.Contains("flt_fight_club_1999", html);
        Assert.DoesNotContain("flt_the_bear_2022", html);
        Assert.DoesNotContain("flt_breaking_bad_2008", html);
        Assert.Equal(1, CountRows(html));
        Assert.Contains("<span class='count'>1</span>", html);
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>1 of 3 loaded filters match \"extended\".</p>",
            html);
    }

    [Fact]
    public void Search_BySeriesEpisodeTitle_ShowsOnlySeriesRow()
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: "pilot");

        Assert.Contains("flt_breaking_bad_2008", html);
        Assert.DoesNotContain("flt_the_bear_2022", html);
        Assert.DoesNotContain("flt_fight_club_1999", html);
        Assert.Equal(1, CountRows(html));
        var row = FilterRow(html, "flt_breaking_bad_2008");
        Assert.Contains("data-filter-delete='flt_breaking_bad_2008'", row);
        Assert.Contains("<span class='count'>1</span>", html);
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>1 of 3 loaded filters match \"pilot\".</p>",
            html);
    }

    [Fact]
    public void Search_NoMatch_ShowsEmptySummary_NoTable_NoPager_ClearLinkPresent()
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: "zzz-nothing");
        var card = FiltersCard(html);

        Assert.Contains(
            "<p class='muted af-filter-search-summary'>No loaded filters match \"zzz-nothing\".</p>",
            card);
        Assert.Contains("<span class='count'>0</span>", card);
        Assert.DoesNotContain("<table", card);
        Assert.DoesNotContain("<th>Filter</th>", card);
        Assert.DoesNotContain(RowPrefix, card);
        Assert.DoesNotContain("data-filter-delete=", card);
        Assert.DoesNotContain("data-pager='filters'", card);
        Assert.DoesNotContain("No filter documents loaded.", card);
        AssertSearchFormMarkup(html, "zzz-nothing", expectClear: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Search_BlankOrWhitespaceQuery_BehavesLikeNoQuery(string? filtersQ)
    {
        SeedStandardThree();

        var html = IndexHtml(filtersQ: filtersQ);

        Assert.Contains("flt_the_bear_2022", html);
        Assert.Contains("flt_fight_club_1999", html);
        Assert.Contains("flt_breaking_bad_2008", html);
        Assert.Equal(3, CountRows(html));
        Assert.Contains("<span class='count'>3</span>", html);
        Assert.DoesNotContain("af-filter-search-summary", html);
        AssertSearchFormMarkup(html, string.Empty, expectClear: false);
    }

    [Fact]
    public void Search_PagerPreservesQuery_AcrossPages()
    {
        for (var i = 1; i <= 30; i++)
        {
            var json = $$"""
                {"schemaVersion":1,"filterId":"flt_bulk_{{i:D3}}","revisionId":"rev-bulk-{{i:D3}}",
                 "work":{"title":"Bulk Movie {{i:D3}}","year":{{2000 + i}}},
                 "edition":{"name":"theatrical","runtimeMs":7200000},
                 "entries":[]}
                """;
            Seed($"flt_bulk_{i:D3}.json", json);
        }

        // Page 1: 25 rows, Next keeps filtersQ and points at page 2.
        var page1 = IndexHtml(filtersQ: "flt_bulk");

        Assert.Equal(25, CountRows(page1));
        Assert.Contains("<span class='count'>30</span>", page1);
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>30 of 30 loaded filters match \"flt_bulk\".</p>",
            page1);
        Assert.Contains("Showing 1\u201325 of 30 filters", page1);
        Assert.Contains("data-page='1' data-pages='2'", page1);
        Assert.Contains(
            "/AngelFin?filtersQ=flt_bulk&amp;filtersPage=2&amp;jobsPage=1#filters",
            page1);
        Assert.DoesNotContain("pager-prev", page1);
        Assert.Contains("flt_bulk_001", page1);
        Assert.DoesNotContain("flt_bulk_026", page1);

        // Page 2: the remaining 5 rows, Prev keeps filtersQ.
        var page2 = IndexHtml(filtersQ: "flt_bulk", filtersPage: 2);

        Assert.Equal(5, CountRows(page2));
        Assert.Contains("<span class='count'>30</span>", page2);
        Assert.Contains("Showing 26\u201330 of 30 filters", page2);
        Assert.Contains("data-page='2' data-pages='2'", page2);
        Assert.Contains(
            "/AngelFin?filtersQ=flt_bulk&amp;filtersPage=1&amp;jobsPage=1#filters",
            page2);
        Assert.DoesNotContain("pager-next", page2);
        Assert.Contains("flt_bulk_026", page2);
        Assert.Contains("flt_bulk_030", page2);
        Assert.DoesNotContain("flt_bulk_001", page2);
    }

    [Fact]
    public void Search_EscapesQuotesAndAngles_InInputSummaryAndPagerHrefs()
    {
        // 30 docs whose title carries both a double quote and angle brackets so
        // the matched summary + pager href are exercised with hostile input.
        for (var i = 1; i <= 30; i++)
        {
            var json = $$"""
                {"schemaVersion":1,"filterId":"flt_quote_{{i:D3}}","revisionId":"rev-quote-{{i:D3}}",
                 "work":{"title":"Film \"<tag> One\" {{i:D3}}","year":{{2000 + i}}},
                 "edition":{"name":"theatrical","runtimeMs":7200000},
                 "entries":[]}
                """;
            Seed($"flt_quote_{i:D3}.json", json);
        }

        var html = IndexHtml(filtersQ: "\"<tag>");

        // Input value, summary text and pager href all HTML-encode the query;
        // no raw markup from the query appears anywhere.
        Assert.Contains("value='&quot;&lt;tag&gt;'", html);
        Assert.Contains(
            "30 of 30 loaded filters match \"&quot;&lt;tag&gt;\".</p>",
            html);
        Assert.Contains(
            "filtersQ=%22%3Ctag%3E&amp;filtersPage=2&amp;jobsPage=1",
            html);
        Assert.DoesNotContain("<tag>", html);
        Assert.DoesNotContain("value='\"<tag>'", html);
        Assert.DoesNotContain("match \"\"<tag>", html);

        // A no-match hostile query is encoded in the empty-state summary too.
        var empty = IndexHtml(filtersQ: "zz\"<");
        Assert.Contains(
            "<p class='muted af-filter-search-summary'>No loaded filters match \"zz&quot;&lt;\".</p>",
            empty);
        Assert.DoesNotContain("zz\"<", empty);
    }

    [Fact]
    public void SettingsJs_AndCssMirrors_CarryFilterSearchMarkers()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("af-filter-search", settingsJs);
        Assert.Contains("dashFiltersQ", settingsJs);
        Assert.Contains("dashFetchUrl", settingsJs);
        Assert.Contains("af-filter-search-clear", settingsJs);
        Assert.Contains("bindFilterSearch", settingsJs);
        Assert.Contains("data-filter-search-bound", settingsJs);
        Assert.Contains("renderDashCards(doc, scope, 'filters')", settingsJs);
        Assert.Contains("'Failed to search filters: '", settingsJs);
        Assert.Contains("bindFilterSearch(content, tab)", settingsJs);

        var dashCss = ReadEmbedded("AngelFin.Plugin.Api.AngelFinDashboard.css");
        Assert.Contains(
            ".af-filter-search{display:flex;flex-wrap:wrap;gap:6px;align-items:center;margin-bottom:10px}",
            dashCss);

        var settingsHtml = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        Assert.Contains(
            "#AngelFinSettingsPage .af-embed .af-filter-search { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; margin-bottom: 10px; }",
            settingsHtml);
    }
}
