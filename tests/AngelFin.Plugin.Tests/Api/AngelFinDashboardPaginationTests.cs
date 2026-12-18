using System;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Generation.Runner;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Server-side pagination for the Filters and Generation dashboard tables
/// (25 rows/page, plain-link pager) on both /AngelFin and /AngelFin/generate.
/// </summary>
public sealed class AngelFinDashboardPaginationTests : IDisposable
{
    private const string RowPrefix = "<tr><td class='mono'>";

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _generationDir;
    private readonly FakeTimeProvider _time = new();

    public AngelFinDashboardPaginationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-pagination-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _generationDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_generationDir);
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = null;
        AngelFinRuntime.GenerationDirectory = null;
        AngelFinRuntime.CommunityPublicationStore = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void SeedFilters(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            var json = $$"""
                {"schemaVersion":1,"filterId":"flt-{{i:D3}}","revisionId":"rev-{{i:D3}}",
                 "work":{"title":"Movie {{i:D3}}","year":{{2000 + i}}},
                 "edition":{"runtimeMs":7200000},
                 "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
                """;
            File.WriteAllText(Path.Combine(_filterDir, $"flt-{i:D3}.json"), json);
        }

        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private void SeedJobs(int count)
    {
        var store = new GenerationConfigStore(_generationDir, _ => { });
        store.Save(new GenerationConfig { GenerationEnabled = true });
        var queue = new GenerationJobQueue(_generationDir, store, _time, _ => { });
        for (var i = 1; i <= count; i++)
        {
            var (job, created) = queue.Enqueue(
                new GenerationJobRequest($"item-{i:D3}", null, ["language"]), "fp");
            Assert.True(created);
            Assert.NotNull(job);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        AngelFinRuntime.GenerationDirectory = _generationDir;
    }

    private static string IndexHtml(int? filtersPage = null, int? jobsPage = null) =>
        (new AngelFinDashboardController().Index(filtersPage, jobsPage) as ContentResult)!.Content!;

    private static string GenerateHtml(int? jobsPage = null) =>
        (new AngelFinDashboardController().Generate(jobsPage) as ContentResult)!.Content!;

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

    private static string Pager(string html, string pager)
    {
        var start = html.IndexOf($"<div class='pager' data-pager='{pager}'", StringComparison.Ordinal);
        Assert.True(start >= 0, $"pager markup for '{pager}' not found");
        var end = html.IndexOf("</div>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start + "</div>".Length);
    }

    [Fact]
    public void FiltersPagination_Page1_Shows25Rows_AndNextLink()
    {
        SeedFilters(30);

        var html = IndexHtml();

        Assert.Equal(25, CountRows(html));
        Assert.Contains("<span class='count'>30</span>", html);
        Assert.Contains("Showing 1\u201325 of 30 filters", html);
        Assert.Contains("flt-001", html);
        Assert.DoesNotContain("flt-026", html);

        var pager = Pager(html, "filters");
        Assert.Contains("data-page='1' data-pages='2'", pager);
        Assert.Contains("Page 1 of 2", pager);
        Assert.Contains("pager-next", pager);
        Assert.Contains("filtersPage=2&amp;jobsPage=1", pager);
        Assert.DoesNotContain("pager-prev", html);
    }

    [Fact]
    public void FiltersPagination_Page2_ShowsRemainingRows_AndPrevLink()
    {
        SeedFilters(30);

        var html = IndexHtml(filtersPage: 2);

        Assert.Equal(5, CountRows(html));
        Assert.Contains("Showing 26\u201330 of 30 filters", html);
        Assert.Contains("flt-026", html);
        Assert.DoesNotContain("flt-001", html);

        var pager = Pager(html, "filters");
        Assert.Contains("data-page='2' data-pages='2'", pager);
        Assert.Contains("Page 2 of 2", pager);
        Assert.Contains("pager-prev", pager);
        Assert.Contains("filtersPage=1&amp;jobsPage=1", pager);
        Assert.DoesNotContain("pager-next", html);
    }

    [Fact]
    public void FiltersPagination_PageBeyondLast_ClampsToLastPage()
    {
        SeedFilters(30);

        var html = IndexHtml(filtersPage: 999);

        Assert.Equal(5, CountRows(html));
        Assert.Contains("Showing 26\u201330 of 30 filters", html);
        var pager = Pager(html, "filters");
        Assert.Contains("data-page='2' data-pages='2'", pager);
        Assert.Contains("Page 2 of 2", pager);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void FiltersPagination_BelowOne_ClampsToFirstPage(int requested)
    {
        SeedFilters(30);

        var html = IndexHtml(filtersPage: requested);

        Assert.Equal(25, CountRows(html));
        Assert.Contains("Showing 1\u201325 of 30 filters", html);
        var pager = Pager(html, "filters");
        Assert.Contains("data-page='1' data-pages='2'", pager);
        Assert.Contains("Page 1 of 2", pager);
    }

    [Fact]
    public void JobsPagination_Index_PagesAndLinksUseIndexRoute()
    {
        SeedFilters(3);
        SeedJobs(30);

        var page1 = IndexHtml();
        Assert.Contains("<span class='count'>30</span>", page1);
        Assert.Contains("Showing 1\u201325 of 30 jobs", page1);
        var pager1 = Pager(page1, "jobs");
        Assert.Contains("data-page='1' data-pages='2'", pager1);
        Assert.Contains("pager-next", pager1);
        Assert.Contains("/AngelFin?filtersPage=1&amp;jobsPage=2", pager1);
        Assert.DoesNotContain("pager-prev", page1);

        var page2 = IndexHtml(jobsPage: 2);
        Assert.Contains("Showing 26\u201330 of 30 jobs", page2);
        var pager2 = Pager(page2, "jobs");
        Assert.Contains("data-page='2' data-pages='2'", pager2);
        Assert.Contains("pager-prev", pager2);
        Assert.Contains("/AngelFin?filtersPage=1&amp;jobsPage=1", pager2);
        Assert.DoesNotContain("pager-next", page2);
    }

    [Fact]
    public void JobsPagination_Generate_PagerLinksUseGenerateRoute()
    {
        SeedJobs(30);

        var page1 = GenerateHtml();
        Assert.Contains("Showing 1\u201325 of 30 jobs", page1);
        var pager1 = Pager(page1, "jobs");
        Assert.Contains("data-page='1' data-pages='2'", pager1);
        Assert.Contains("/AngelFin/generate?jobsPage=2", pager1);
        Assert.DoesNotContain("filtersPage", page1);

        var page2 = GenerateHtml(jobsPage: 2);
        Assert.Contains("Showing 26\u201330 of 30 jobs", page2);
        var pager2 = Pager(page2, "jobs");
        Assert.Contains("data-page='2' data-pages='2'", pager2);
        Assert.Contains("pager-prev", pager2);
        Assert.Contains("/AngelFin/generate?jobsPage=1", pager2);
        Assert.DoesNotContain("pager-next", page2);
    }

    [Fact]
    public void Pagination_UpToPageSize_ShowsSinglePageSummary_NoPrevOrNext()
    {
        SeedFilters(3);
        SeedJobs(2);

        var html = IndexHtml();

        Assert.Contains("Showing 1\u20133 of 3 filters", html);
        Assert.Contains("Showing 1\u20132 of 2 jobs", html);
        Assert.Contains("Page 1 of 1", html);
        Assert.DoesNotContain("pager-prev", html);
        Assert.DoesNotContain("pager-next", html);
    }

    [Fact]
    public void Pagination_EmptyLists_RenderNoPagerMarkup()
    {
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        AngelFinRuntime.GenerationDirectory = _generationDir;

        var html = IndexHtml();

        Assert.Contains("No filter documents loaded.", html);
        Assert.Contains("No generation jobs yet", html);
        Assert.DoesNotContain("data-pager", html);
    }
}
