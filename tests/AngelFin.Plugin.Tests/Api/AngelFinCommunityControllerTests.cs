using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Generation.Runner;
using AngelFin.Plugin.Tests.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// PLG-105 dashboard Community actions: deploy (fetch approved latest → filter
/// data directory → existing loader path) and publish (explicit approval step →
/// PublishFilter/PublishRevision with the scoped token).
/// </summary>
public sealed class AngelFinCommunityControllerTests : IDisposable
{
    private const string DraftJson = """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""";
    private const string ApprovedDocJson = """{"schemaVersion":1,"filterId":"flt-1","work":{"title":"Movie","year":2021},"edition":{"runtimeMs":7200000},"entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}""";

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly StubCommunityHandler _handler;

    public AngelFinCommunityControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-community-controller-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        AngelFinRuntime.FilterDataDirectory = _filterDir;

        _handler = new StubCommunityHandler();
    }

    public void Dispose()
    {
        AngelFinRuntime.FilterDataDirectory = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private ICommunityDraftClient NewClient(HttpStatusCode status, string body)
    {
        _handler.Responder = _ => (status, body);
        var http = new HttpClient(_handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return new JellyfinCommunityDraftClient(http);
    }

    private GenerationJobQueue NewQueueWithCompletedDraft()
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true });
        var queue = new GenerationJobQueue(_dir, store, new FakeTimeProvider(), _ => { });
        var (job, created) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language"]), "fp1");
        Assert.True(created);
        var draftPath = Path.Combine(_dir, "draft.json");
        File.WriteAllText(draftPath, DraftJson);
        queue.Update(job! with { Status = GenerationJobStatus.Completed, DraftPath = draftPath });
        return queue;
    }

    [Fact]
    public async Task FetchCore_DeploysApprovedDocumentIntoFilterDirectory()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-9","revision":9,"etag":"W/\"r9\"","status":"APPROVED","filterId":"flt-1","document":"""
            + ApprovedDocJson + "}");

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("rev-9", outcome.RevisionId);
        Assert.Equal("APPROVED", outcome.Status);
        Assert.Equal("W/\"r9\"", outcome.ETag);
        Assert.NotNull(outcome.WrittenPath);
        Assert.True(File.Exists(outcome.WrittenPath));
        Assert.Contains("\"schemaVersion\":1", File.ReadAllText(outcome.WrittenPath!));

        // The deployed document lands in the filter data directory the
        // FilterLoader scans (existing filter-load path).
        Assert.Equal(Path.Combine(_filterDir, "flt-1.json"), outcome.WrittenPath);
        Assert.Equal("/api/registry/v1/filters/flt-1/latest", Assert.Single(_handler.Requests).Path);
    }

    [Fact]
    public async Task FetchCore_RefusesNonApprovedRevision()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-2","revision":2,"etag":"W/\"r2\"","status":"PENDING_REVIEW","filterId":"flt-1","document":"""
            + ApprovedDocJson + "}");

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client);

        Assert.False(outcome.Ok);
        Assert.Contains("not APPROVED", outcome.Detail);
        Assert.Empty(Directory.EnumerateFiles(_filterDir, "*.json"));
    }

    [Fact]
    public async Task FetchCore_InvalidDocumentIsNotDeployed()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-3","etag":"W/\"r3\"","status":"APPROVED","document":{"schemaVersion":1,"entries":[{"startMs":9000000,"endMs":9000001}]}}""");

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client);

        Assert.False(outcome.Ok);
        Assert.Contains("validation", outcome.Detail);
        Assert.Empty(Directory.EnumerateFiles(_filterDir, "*.json"));
    }

    [Fact]
    public async Task FetchCore_Unconfigured_IsLocalOnlyError()
    {
        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: null);

        Assert.False(outcome.Ok);
        Assert.Contains("local-only", outcome.Detail);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task PublishCore_FirstCallRequiresExplicitConfirmation_NoNetworkCall()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, summary) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: null, client: client, queue: queue);

        Assert.True(outcome.NeedsConfirmation);
        Assert.Contains("Movie", summary);
        Assert.Empty(_handler.Requests); // approval step sends nothing
    }

    [Fact]
    public async Task PublishCore_ConfirmedNewChain_PublishesAndSurfacesPendingReview()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("flt-new", outcome.FilterId);
        Assert.Equal("rev-1", outcome.RevisionId);
        Assert.Equal("PENDING_REVIEW", outcome.Status);
        Assert.Contains("PENDING_REVIEW", outcome.Detail);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("/api/registry/v1/filters", request.Path);
        Assert.Contains("\"via\":\"plugin\"", request.Body);
        Assert.Equal("Bearer secret-token", request.Authorization);
    }

    [Fact]
    public async Task PublishCore_ConfirmedRevision_PostsToExistingChain()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.OK,
            """{"filterId":"flt-1","revisionId":"rev-5","revision":5,"etag":"W/\"r5\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "revision", filterId: "flt-1", confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("rev-5", outcome.RevisionId);
        Assert.Equal("/api/registry/v1/filters/flt-1/revisions", Assert.Single(_handler.Requests).Path);
    }

    [Fact]
    public async Task PublishCore_PublishFailure_ReportsInsteadOfThrowing()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Forbidden,
            """{"error":{"code":"forbidden","message":"token lacks publish scope"}}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("403", outcome.Detail);
        Assert.Contains("publish scope", outcome.Detail);
    }
}
