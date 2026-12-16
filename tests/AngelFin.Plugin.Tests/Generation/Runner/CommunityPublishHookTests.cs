using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Community auto-publish hook on the generation runner — every completed
/// draft is published to the Community registry for review (PENDING_REVIEW)
/// without a manual step, publish failure never failing the job, the publish
/// scope gate failing closed with zero outbound HTTP, and an unconfigured
/// registry being disclosed on the job record.
/// </summary>
public sealed class CommunityPublishHookTests : IDisposable
{
    private const string DraftJson = """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""";

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public CommunityPublishHookTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-community-publish-hook-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore(bool consent = true)
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = consent
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        GenerationConfigStore? store = null,
        Func<ICommunityDraftClient?>? communityClientFactory = null,
        Func<DeviceToken?>? publishTokenResolver = null,
        ICommunityPublicationStore? publicationStore = null)
    {
        return new GenerationRunnerTask(
            queue,
            new FakePipeline("assemble")
            {
                Behaviors =
                {
                    ["assemble"] = context =>
                    {
                        Directory.CreateDirectory(context.WorkingDirectory);
                        var draftPath = Path.Combine(context.WorkingDirectory, "draft.json");
                        File.WriteAllText(draftPath, DraftJson);
                        return new GenerationStageOutcome(true, Detail: "draft", DraftPath: draftPath);
                    }
                }
            },
            store ?? NewConfigStore(),
            _time,
            _registry,
            _dir,
            NullLogger<GenerationRunnerTask>.Instance,
            communityClientFactory,
            new FakeItemProvisioner(new GenerationItemInfo(
                "item1", "Movie", 2021, "Video", 7_200_000,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "555368" })),
            filterDataDirectory: null,
            publishTokenResolver,
            publicationStore);
    }

    private GenerationJob EnqueueOne(GenerationJobQueue queue)
    {
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language"]), "fp1");
        Assert.True(job is not null);
        return job!;
    }

    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewClient(HttpStatusCode status = HttpStatusCode.OK, string? body = null)
    {
        var handler = new StubCommunityHandler
        {
            Responder = _ => (status, body ??
                """{"filterId":"flt-1","revisionId":"rev-1","revision":1,"status":"PENDING_REVIEW","etag":"\"e1\""}""")
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    [Fact]
    public async Task CompletionWithCommunityConfigured_PublishesDraft_AndRecordsPublicationOnJob()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient();

        await NewRunner(queue, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityDraftId); // legacy ingest field stays null
        Assert.Equal("flt-1", finished.CommunityFilterId);
        Assert.Equal("rev-1", finished.CommunityRevisionId);
        Assert.Equal(1, finished.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", finished.CommunityStatus);
        Assert.Null(finished.CommunityIngestError);
        Assert.NotNull(finished.CommunityIngestedUtc);

        // The publish call carried the draft document (via:"plugin") to the
        // new-chain endpoint — machine submissions land PENDING_REVIEW.
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/filters", request.Path);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("Movie", body.RootElement.GetProperty("document").GetProperty("work").GetProperty("title").GetString());
        Assert.Equal("plugin", body.RootElement.GetProperty("via").GetString());
    }

    [Fact]
    public async Task CompletionWithPublicationStore_RecordsPublicationIdentity()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, _) = NewClient();
        var storeDir = Path.Combine(_dir, "publications");
        var store = new CommunityPublicationStore(storeDir);

        await NewRunner(queue, communityClientFactory: () => client, publicationStore: store)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var publications = store.All().ToList();
        var publication = Assert.Single(publications);
        Assert.Equal("flt-1", publication.FilterId);
        Assert.Equal("rev-1", publication.RevisionId);
        Assert.Equal("PENDING_REVIEW", publication.Status);
    }

    [Fact]
    public async Task PublishServerFailure_JobStillCompletes_WithErrorRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient(HttpStatusCode.InternalServerError,
            """{"error":{"code":"internal","message":"boom"}}""");

        await NewRunner(queue, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        // Publish failure must NOT fail the generation job.
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("draft.json", Path.GetFileName(finished.DraftPath));
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains("500", finished.CommunityIngestError);
        Assert.Single(handler.Requests);

        // The draft stays on disk exactly as produced.
        Assert.True(File.Exists(finished.DraftPath));
        Assert.Equal(DraftJson, File.ReadAllText(finished.DraftPath!));
    }

    [Fact]
    public async Task RegistryNotConfigured_JobCompletes_WithDisclosedError_AndZeroHttpCalls()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient();

        // Registry NOT configured: factory returns null — but the (unused)
        // client's handler would record any accidental traffic.
        await NewRunner(queue, communityClientFactory: () => null)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityDraftId);
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains("not configured", finished.CommunityIngestError);
        Assert.Empty(handler.Requests);

        // Draft stays on disk exactly as produced.
        Assert.True(File.Exists(finished.DraftPath));
        Assert.Equal(DraftJson, File.ReadAllText(finished.DraftPath!));
    }

    [Fact]
    public async Task ReadOnlyToken_FailsClosed_ZeroHttpCalls_WithErrorRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient();

        await NewRunner(
                queue,
                communityClientFactory: () => client,
                publishTokenResolver: () => new DeviceToken { Token = "t", Scope = TokenScope.Read })
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains("fail closed", finished.CommunityIngestError);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishMissingToken_FailsClosed_ZeroHttpCalls_WithErrorRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient();

        await NewRunner(
                queue,
                communityClientFactory: () => client,
                publishTokenResolver: () => null)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CommunityFields_PersistAcrossQueueReload()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, _) = NewClient();

        await NewRunner(queue, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        // A fresh queue instance (e.g. dashboard section) reads the persisted job.
        var reloaded = new GenerationJobQueue(_dir, NewConfigStore(), _time, _ => { });
        var persisted = reloaded.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal("flt-1", persisted.CommunityFilterId);
        Assert.Equal("rev-1", persisted.CommunityRevisionId);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
    }

    // ---- reviewer evidence upload (best-effort, after publish) ---------------

    private static readonly byte[] EvidenceJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02];

    private GenerationRunnerTask NewEvidenceRunner(
        GenerationJobQueue queue, Func<ICommunityDraftClient?> communityClientFactory)
    {
        return new GenerationRunnerTask(
            queue,
            new FakePipeline("assemble")
            {
                Behaviors =
                {
                    ["assemble"] = context =>
                    {
                        Directory.CreateDirectory(context.WorkingDirectory);
                        var draftPath = Path.Combine(context.WorkingDirectory, "draft.json");
                        File.WriteAllText(draftPath, DraftJson);
                        var framesDir = Path.Combine(context.WorkingDirectory, "evidence");
                        Directory.CreateDirectory(framesDir);
                        File.WriteAllBytes(Path.Combine(framesDir, "frame-0000.jpg"), EvidenceJpegBytes);
                        File.WriteAllText(
                            Path.Combine(context.WorkingDirectory, "evidence.json"),
                            """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"}]""");
                        return new GenerationStageOutcome(true, Detail: "draft + evidence", DraftPath: draftPath);
                    }
                }
            },
            NewConfigStore(),
            _time,
            _registry,
            _dir,
            NullLogger<GenerationRunnerTask>.Instance,
            communityClientFactory,
            new FakeItemProvisioner(new GenerationItemInfo(
                "item1", "Movie", 2021, "Video", 7_200_000,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "555368" })),
            filterDataDirectory: null);
    }

    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewEvidenceClient(
        Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> responder)
    {
        var handler = new StubCommunityHandler { Responder = responder };
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    private const string PublishOkBody =
        """{"filterId":"flt-1","revisionId":"rev-1","revision":1,"status":"PENDING_REVIEW","etag":"\"e1\""}""";

    [Fact]
    public async Task CompletionWithEvidenceManifest_UploadsFramesToThePublishedRevision()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewEvidenceClient(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/evidence", StringComparison.Ordinal)
                ? (HttpStatusCode.Created, """{"revisionId":"rev-1","saved":1}""")
                : (HttpStatusCode.Created, PublishOkBody));

        await NewEvidenceRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("flt-1", finished.CommunityFilterId);
        Assert.Equal("rev-1", finished.CommunityRevisionId);
        Assert.Null(finished.CommunityEvidenceError);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/registry/v1/filters", handler.Requests[0].Path);
        var evidence = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, evidence.Method);
        Assert.Equal("/api/registry/v1/filters/flt-1/revisions/rev-1/evidence", evidence.Path);
        Assert.Equal("Bearer secret-token", evidence.Authorization);

        using var body = JsonDocument.Parse(evidence.Body!);
        var item = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(300000, item.GetProperty("hitStartMs").GetInt64());
        Assert.Equal("violence", item.GetProperty("type").GetString());
        Assert.Equal(0.74, item.GetProperty("confidence").GetDouble());
        Assert.Equal(Convert.ToBase64String(EvidenceJpegBytes), item.GetProperty("imageBase64").GetString());
    }

    [Fact]
    public async Task EvidenceUploadFailure_JobStaysCompleted_PublishKept_ErrorRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewEvidenceClient(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/evidence", StringComparison.Ordinal)
                ? (HttpStatusCode.InternalServerError, """{"error":{"code":"internal","message":"evidence boom"}}""")
                : (HttpStatusCode.Created, PublishOkBody));

        await NewEvidenceRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        // Evidence upload is best-effort: job completed, publication identity kept.
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("flt-1", finished.CommunityFilterId);
        Assert.Equal("rev-1", finished.CommunityRevisionId);
        Assert.NotNull(finished.CommunityEvidenceError);
        Assert.Contains("500", finished.CommunityEvidenceError);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task EvidenceUploadSkipped_WhenRegistryDoesNotAnswerPendingReview()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewEvidenceClient(_ =>
            (HttpStatusCode.Created,
                """{"filterId":"flt-1","revisionId":"rev-1","revision":1,"status":"APPROVED","etag":"\"e1\""}"""));

        await NewEvidenceRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityEvidenceError);
        Assert.Single(handler.Requests); // publish only — no evidence POST for a non-pending revision
    }
}
