using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// PLG-053: the dashboard Filters section surfaces the locally persisted
/// Community publication identities — published revision id + ETag + status,
/// including PENDING_REVIEW for machine-generated submissions, across
/// restarts (server-rendered in the Filters card).
/// </summary>
public sealed class AngelFinDashboardPublicationTests : IDisposable
{
    private const string LoadedDocJson = """
        {"schemaVersion":1,"filterId":"flt-1","revisionId":"rev-3","work":{"title":"Movie","year":2021},
         "edition":{"runtimeMs":7200000},
         "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
        """;

    private readonly string _dir;
    private readonly string _filterDir;

    public AngelFinDashboardPublicationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dashboard-pub-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        File.WriteAllText(Path.Combine(_filterDir, "flt-1.json"), LoadedDocJson);
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = null;
        AngelFinRuntime.CommunityPublicationStore = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static CommunityPublicationStore NewStore() =>
        new(Path.Combine(Path.GetTempPath(), "angelfin-dashboard-pub-tests", Guid.NewGuid().ToString("N")));

    [Fact]
    public void FiltersSection_ShowsPublishedRevisionEtagAndStatus()
    {
        var store = NewStore();
        store.Record(new CommunityPublication(
            "flt-1", "rev-7", 7, "W/\"r7\"", DateTimeOffset.UtcNow, "PENDING_REVIEW"));
        AngelFinRuntime.CommunityPublicationStore = store;

        var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

        Assert.Contains("Published", html);
        Assert.Contains("rev-7", html);
        Assert.Contains("W/&quot;r7&quot;", html);
        Assert.Contains("PENDING_REVIEW", html);
    }

    [Fact]
    public void FiltersSection_ShowsUnloadedPublishedChain_AcrossRestart()
    {
        // A machine-generated draft published as a NEW chain: the filter is
        // not loaded locally, yet the persisted identity must stay visible.
        var store = NewStore();
        store.Record(new CommunityPublication(
            "flt-generated", "rev-1", 1, "W/\"p1\"", DateTimeOffset.UtcNow, "PENDING_REVIEW"));
        AngelFinRuntime.CommunityPublicationStore = store;

        var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

        Assert.Contains("Published to Community", html);
        Assert.Contains("flt-generated", html);
        Assert.Contains("rev-1", html);
        Assert.Contains("PENDING_REVIEW", html);
    }

    [Fact]
    public void FiltersSection_WithoutPublications_ShowsNotPublished()
    {
        AngelFinRuntime.CommunityPublicationStore = null;

        var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

        Assert.Contains("not published", html);
        Assert.DoesNotContain("Published to Community", html);
    }
}
