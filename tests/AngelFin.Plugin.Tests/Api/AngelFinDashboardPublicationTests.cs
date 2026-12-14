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
/// Community publication identities — published revision id + ETag, across
/// restarts (server-rendered in the Filters card). The pill is binary
/// (published / publish failed); review state is NOT shown (user decision
/// 2026-12-14).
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
    public void FiltersSection_ShowsPublishedRevisionEtag_BinaryPill()
    {
        var store = NewStore();
        store.Record(new CommunityPublication(
            "flt-1", "rev-7", 7, "W/\"r7\"", DateTimeOffset.UtcNow, "PENDING_REVIEW"));
        AngelFinRuntime.CommunityPublicationStore = store;

        var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

        Assert.Contains("Published", html);
        Assert.Contains("rev-7", html);
        Assert.Contains("W/&quot;r7&quot;", html);
        Assert.Contains(">published<", html);
        Assert.DoesNotContain("PENDING_REVIEW", html);
    }

    [Fact]
    public void FiltersSection_MatchesPublicationViaGenerationJob_Bridge()
    {
        // The registry keys publication records by its own chain id, which
        // differs from the local filter id. The cell must bridge through the
        // generation job (draft work title/year → job → CommunityFilterId).
        var genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(genDir);
        AngelFinRuntime.GenerationDirectory = genDir;
        try
        {
            var draftPath = Path.Combine(_dir, "draft.json");
            File.WriteAllText(draftPath, """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""");
            var store = new AngelFin.Plugin.Generation.Config.GenerationConfigStore(genDir);
            store.Save(new AngelFin.Plugin.Generation.Config.GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true });
            var queue = new AngelFin.Plugin.Generation.Runner.GenerationJobQueue(genDir, store, new Generation.Runner.FakeTimeProvider(), _ => { });
            var enqueued = queue.Enqueue(new AngelFin.Plugin.Generation.Runner.GenerationJobRequest("item1", null, ["language"]), "fp");
            var job = enqueued.Job;
            queue.Update(job! with
            {
                Status = AngelFin.Plugin.Generation.Runner.GenerationJobStatus.Completed,
                DraftPath = draftPath,
                CommunityFilterId = "flt-registry-chain"
            });
            var pubStore = NewStore();
            pubStore.Record(new CommunityPublication(
                "flt-registry-chain", "rev-9", 9, null, DateTimeOffset.UtcNow, "PENDING_REVIEW"));
            AngelFinRuntime.CommunityPublicationStore = pubStore;

            var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

            Assert.Contains("rev-9", html);
            Assert.Contains(">published<", html);
            Assert.DoesNotContain(">not published<", html);
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = null;
        }
    }

    [Fact]
    public void FiltersSection_JobWithIngestError_ShowsPublishFailed()
    {
        var genDir = Path.Combine(_dir, "generation-failed");
        Directory.CreateDirectory(genDir);
        AngelFinRuntime.GenerationDirectory = genDir;
        try
        {
            var draftPath = Path.Combine(_dir, "draft-failed.json");
            File.WriteAllText(draftPath, """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""");
            var store = new AngelFin.Plugin.Generation.Config.GenerationConfigStore(genDir);
            store.Save(new AngelFin.Plugin.Generation.Config.GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true });
            var queue = new AngelFin.Plugin.Generation.Runner.GenerationJobQueue(genDir, store, new Generation.Runner.FakeTimeProvider(), _ => { });
            var enqueued = queue.Enqueue(new AngelFin.Plugin.Generation.Runner.GenerationJobRequest("item1", null, ["language"]), "fp");
            var job = enqueued.Job;
            queue.Update(job! with
            {
                Status = AngelFin.Plugin.Generation.Runner.GenerationJobStatus.Completed,
                DraftPath = draftPath,
                CommunityIngestError = "registry returned 400"
            });
            AngelFinRuntime.CommunityPublicationStore = NewStore(); // empty

            var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

            Assert.Contains(">publish failed<", html);
            Assert.Contains("registry returned 400", html);
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = null;
        }
    }

    [Fact]
    public void FiltersSection_LegacyJobWithoutStoreRecord_ShowsChainId_AsPublished()
    {
        var genDir = Path.Combine(_dir, "generation-legacy");
        Directory.CreateDirectory(genDir);
        AngelFinRuntime.GenerationDirectory = genDir;
        try
        {
            var draftPath = Path.Combine(_dir, "draft-legacy.json");
            File.WriteAllText(draftPath, """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""");
            var store = new AngelFin.Plugin.Generation.Config.GenerationConfigStore(genDir);
            store.Save(new AngelFin.Plugin.Generation.Config.GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true });
            var queue = new AngelFin.Plugin.Generation.Runner.GenerationJobQueue(genDir, store, new Generation.Runner.FakeTimeProvider(), _ => { });
            var enqueued = queue.Enqueue(new AngelFin.Plugin.Generation.Runner.GenerationJobRequest("item1", null, ["language"]), "fp");
            var job = enqueued.Job;
            queue.Update(job! with
            {
                Status = AngelFin.Plugin.Generation.Runner.GenerationJobStatus.Completed,
                DraftPath = draftPath,
                CommunityFilterId = "flt-old-chain"
            });
            AngelFinRuntime.CommunityPublicationStore = NewStore(); // empty

            var html = (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

            Assert.Contains("flt-old-chain", html);
            Assert.Contains(">published<", html);
            Assert.DoesNotContain(">not published<", html);
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = null;
        }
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
