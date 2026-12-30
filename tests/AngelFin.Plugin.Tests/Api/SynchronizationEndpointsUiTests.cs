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
    }
}
