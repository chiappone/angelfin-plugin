using System;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using AngelFin.Plugin.Registry;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Filters table Delete action: an Actions column with a confirm-protected
/// form per row (movie and schema-v3 series), the HTTP delete round-trip
/// removes the row and drops the Filters count, and the JS mirrors carry the
/// data-confirm/window.confirm handling.
/// </summary>
public sealed class AngelFinDashboardFilterDeleteTests : IDisposable
{
    private const string MovieDocJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_fight_club_1999",
          "revisionId": "rev-movie-1",
          "work": { "title": "Fight Club", "year": 1999, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 8280000 },
          "entries": []
        }
        """;

    private const string SeriesDocJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking_bad_2008",
          "revisionId": "rev-series-1",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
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
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly string? _priorGenDir;
    private readonly string? _priorFilterDataDirectory;
    private readonly ICommunityPublicationStore? _priorPubStore;

    public AngelFinDashboardFilterDeleteTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-filter-delete-tests", Guid.NewGuid().ToString("N"));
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

    private void SeedMovie(string filterId = "flt_fight_club_1999")
    {
        File.WriteAllText(Path.Combine(_filterDir, $"{filterId}.json"), MovieDocJson);
    }

    private void SeedSeries() =>
        File.WriteAllText(Path.Combine(_filterDir, "flt_breaking_bad_2008.json"), SeriesDocJson);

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

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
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

    [Fact]
    public void FiltersTable_HasActionsColumn_AndDeleteFormPerRow()
    {
        SeedMovie();
        SeedSeries();

        var html = IndexHtml();

        Assert.Contains("<th>Actions</th>", html);
        Assert.Contains("<th>Published</th><th>Actions</th></tr>", html);

        // One delete form per rendered filter row (movie + series).
        Assert.Equal(2, CountOccurrences(html, "action='/AngelFin/filters/delete'"));

        var movieRow = FilterRow(html, "flt_fight_club_1999");
        Assert.Contains("<form method='post' action='/AngelFin/filters/delete' class='af-filter-delete' data-confirm='", movieRow);
        Assert.Contains("<input type='hidden' name='filterId' value='flt_fight_club_1999'/>", movieRow);
        Assert.Contains("data-filter-delete='flt_fight_club_1999'", movieRow);
        Assert.Contains("class='btn btn-s btn-danger'", movieRow);
        Assert.Contains("Delete</button>", movieRow);
        // Confirmation copy: title, year, and the "not deleted" Community note.
        Assert.Contains("Delete the local filter for &quot;Fight Club (1999)&quot; from this Jellyfin server?", movieRow);
        Assert.Contains("New playback sessions will stop using it.", movieRow);
        Assert.Contains("The Community publication (if any) is not deleted.", movieRow);

        // Schema-v3 series rows get the same Delete cell using the series title/year.
        var seriesRow = FilterRow(html, "flt_breaking_bad_2008");
        Assert.Contains("action='/AngelFin/filters/delete'", seriesRow);
        Assert.Contains("<input type='hidden' name='filterId' value='flt_breaking_bad_2008'/>", seriesRow);
        Assert.Contains("data-filter-delete='flt_breaking_bad_2008'", seriesRow);
        Assert.Contains("class='btn btn-s btn-danger'", seriesRow);
        Assert.Contains("Delete the local filter for &quot;Breaking Bad (2008)&quot; from this Jellyfin server?", seriesRow);
        Assert.Contains("The Community publication (if any) is not deleted.", seriesRow);
    }

    [Fact]
    public void FiltersTable_DeleteConfirmAttribute_EscapesQuotesInTitle()
    {
        var json = MovieDocJson.Replace("Fight Club", "Fight \\\"Club\\\"");
        File.WriteAllText(Path.Combine(_filterDir, "flt_fight_club_1999.json"), json);

        var html = IndexHtml();
        var row = FilterRow(html, "flt_fight_club_1999");

        // WebUtility.HtmlEncode turns the title's quotes into &quot; inside the
        // single-quoted data-confirm attribute (no attribute break-out).
        Assert.Contains("Delete the local filter for &quot;Fight &quot;Club&quot; (1999)&quot; from this Jellyfin server?", row);
        Assert.DoesNotContain("data-confirm='Delete the local filter for \"Fight", row);
    }

    [Fact]
    public void DeleteCore_ThenReRender_RowGoneAndCountDrops()
    {
        SeedMovie();
        SeedSeries();

        var before = IndexHtml();
        Assert.Contains("<span class='count'>2</span>", before);
        Assert.Contains("data-filter-delete='flt_fight_club_1999'", before);

        var result = new AngelFinFiltersController().DeleteCore("flt_fight_club_1999");
        Assert.IsType<OkObjectResult>(result);

        var after = IndexHtml();
        Assert.Contains("<span class='count'>1</span>", after);
        Assert.DoesNotContain("<tr><td class='mono'>flt_fight_club_1999</td>", after);
        Assert.DoesNotContain("data-filter-delete='flt_fight_club_1999'", after);
        Assert.DoesNotContain("action='/AngelFin/filters/delete' class='af-filter-delete' data-confirm='Delete the local filter for &quot;Fight Club", after);
        // The sibling series row survives.
        Assert.Contains("data-filter-delete='flt_breaking_bad_2008'", after);
        Assert.Equal(1, CountOccurrences(after, "action='/AngelFin/filters/delete'"));
    }

    [Fact]
    public void SettingsJs_HandlesDataConfirmBeforePosting()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("data-confirm", settingsJs);
        Assert.Contains("window.confirm", settingsJs);
        Assert.Contains("form.getAttribute('data-confirm')", settingsJs);
        Assert.Contains("if (confirmMsg && !window.confirm(confirmMsg)) return;", settingsJs);
    }

    [Fact]
    public void DashboardInlineScript_HandlesFormDataConfirm()
    {
        var html = IndexHtml();

        Assert.Contains("form[data-confirm]", html);
        Assert.Contains("window.confirm(msg)", html);
        Assert.Contains("form.getAttribute('data-confirm')", html);
        Assert.Contains("window.fetch(form.action", html);
        Assert.Contains("window.location.reload()", html);
    }
}
