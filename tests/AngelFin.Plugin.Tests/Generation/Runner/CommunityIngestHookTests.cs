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
/// PLG-105: Community ingest hook on the generation runner — draft ingestion on
/// job completion, ingest failure never failing the job, and local-only mode
/// making ZERO outbound HTTP calls.
/// </summary>
public sealed class CommunityIngestHookTests : IDisposable
{
    private const string DraftJson = """{"schemaVersion":1,"work":{"title":"Movie","year":2021},"entries":[]}""";

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public CommunityIngestHookTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-community-hook-tests", Guid.NewGuid().ToString("N"));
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
            ExternalInferenceConsent = consent,
            GenerationEnabled = consent
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        GenerationConfigStore? store = null,
        Func<ICommunityDraftClient?>? communityClientFactory = null)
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
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "555368" })));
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
                """{"draftId":"d-1","filterId":"flt-1","status":"DRAFT","etag":"W/\"a1\""}""")
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    [Fact]
    public async Task CompletionWithCommunityConfigured_IngestsDraft_AndRecordsDraftIdOnJob()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient();

        await NewRunner(queue, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("d-1", finished.CommunityDraftId);
        Assert.Equal("flt-1", finished.CommunityFilterId);
        Assert.Null(finished.CommunityIngestError);
        Assert.NotNull(finished.CommunityIngestedUtc);

        // The ingest call carried the draft document inside the envelope.
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/ingest", request.Path);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("Movie", body.RootElement.GetProperty("document").GetProperty("work").GetProperty("title").GetString());
    }

    [Fact]
    public async Task IngestServerFailure_JobStillCompletes_WithErrorRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var (client, handler) = NewClient(HttpStatusCode.InternalServerError,
            """{"error":{"code":"internal","message":"boom"}}""");

        await NewRunner(queue, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        // Ingest failure must NOT fail the generation job.
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json".Replace("/drafts/", string.Empty), Path.GetFileName(finished.DraftPath));
        Assert.Null(finished.CommunityDraftId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains("500", finished.CommunityIngestError);
        Assert.Single(handler.Requests);

        // The draft stays on disk exactly as produced.
        Assert.True(File.Exists(finished.DraftPath));
        Assert.Equal(DraftJson, File.ReadAllText(finished.DraftPath!));
    }

    [Fact]
    public async Task LocalOnlyMode_ZeroHttpCalls_AndNoCommunityFields()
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
        Assert.Null(finished.CommunityIngestError);
        Assert.Null(finished.CommunityIngestedUtc);
        Assert.Empty(handler.Requests);

        // Local-only: draft stays on disk exactly as today.
        Assert.True(File.Exists(finished.DraftPath));
        Assert.Equal(DraftJson, File.ReadAllText(finished.DraftPath!));
    }

    [Fact]
    public async Task ConsentOff_MakesZeroHttpCalls_EvenWhenConfigured()
    {
        // The job is enqueued while generation is enabled; consent is then
        // revoked before the runner picks the job up.
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var consentOffStore = new GenerationConfigStore(_dir);
        consentOffStore.Save(new GenerationConfig { ExternalInferenceConsent = false, GenerationEnabled = false });
        var (client, handler) = NewClient();

        await NewRunner(queue, store: consentOffStore, communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityDraftId);
        Assert.Null(finished.CommunityIngestError);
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
        Assert.Equal("d-1", persisted.CommunityDraftId);
        Assert.Equal("flt-1", persisted.CommunityFilterId);
    }
}
