using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Discovery;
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
        AngelFinRuntime.PublishTokenResolver = null;
        AngelFinRuntime.CommunityPublicationStore = null;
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
        store.Save(new GenerationConfig { GenerationEnabled = true });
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

    private const string GladiatorFitDocJson = """{"schemaVersion":1,"filterId":"flt-g","work":{"title":"Gladiator","year":2000,"tmdbId":98},"edition":{"name":"Streaming cut","runtimeMs":8924000},"entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}""";

    private static LibraryInventorySnapshot InventoryWithMovie(string tmdbId, long runtimeMs) => new()
    {
        Items = new Dictionary<string, LibraryItemInfo>
        {
            ["g1"] = new LibraryItemInfo
            {
                ItemGuid = "g1",
                ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdbId },
                RuntimeMs = runtimeMs,
                MediaType = "Movie"
            }
        }
    };

    private ICommunityDraftClient GladiatorClient(string filterId = "flt-g") =>
        NewClient(HttpStatusCode.OK,
            "{\"revisionId\":\"rev-g\",\"revision\":1,\"etag\":\"W/\\\"g1\\\"\",\"status\":\"APPROVED\",\"filterId\":\""
            + filterId + "\",\"document\":\"" + GladiatorFitDocJson.Replace("\"", "\\\"") + "\"}");

    [Fact]
    public async Task FetchCore_LibraryFitMismatch_AppendsWarningNote()
    {
        var client = GladiatorClient();
        var inventory = InventoryWithMovie("98", 10_258_912);

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-g", cachedEtag: null, client: client, inventory: inventory);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Contains(
            "Warning: incompatible — no library file matches this edition runtime (closest library file is 2 h 51 m vs filter 2 h 29 m, Δ 22 m); the filter will not enforce until a matching file is present.",
            outcome.Detail);
    }

    [Fact]
    public async Task FetchCore_LibraryFitFits_AppendsMatchesFileNote()
    {
        // Edition 9,000,000 ms; library 9,060,000 ms (2 h 31 m) — within ±60 s gate.
        var doc = """{"schemaVersion":1,"filterId":"flt-gfit","work":{"title":"Gladiator","year":2000,"tmdbId":98},"edition":{"name":"theatrical","runtimeMs":9000000},"entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}""";
        var client = NewClient(HttpStatusCode.OK,
            "{\"revisionId\":\"rev-g\",\"revision\":1,\"etag\":\"W/\\\"g1\\\"\",\"status\":\"APPROVED\",\"filterId\":\"flt-gfit\",\"document\":\""
            + doc.Replace("\"", "\\\"") + "\"}");
        var inventory = InventoryWithMovie("98", 9_060_000);

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-gfit", cachedEtag: null, client: client, inventory: inventory);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Contains("Compatibility: matches a library file (2 h 31 m).", outcome.Detail);
    }

    [Fact]
    public async Task FetchCore_NoLibraryFile_AppendsNote()
    {
        var client = GladiatorClient();
        var inventory = InventoryWithMovie("999", 9_000_000);

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-g", cachedEtag: null, client: client, inventory: inventory);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Contains("Note: no library item matches this work in the local library.", outcome.Detail);
    }

    [Fact]
    public async Task FetchCore_NoTmdbId_AppendsNoLibraryFitLine()
    {
        var client = NewClient(HttpStatusCode.OK,
            "{\"revisionId\":\"rev-9\",\"revision\":9,\"etag\":\"W/\\\"r9\\\"\",\"status\":\"APPROVED\",\"filterId\":\"flt-1\",\"document\":\""
            + ApprovedDocJson.Replace("\"", "\\\"") + "\"}");
        var inventory = InventoryWithMovie("98", 9_000_000);

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client, inventory: inventory);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.DoesNotContain("Compatibility:", outcome.Detail);
        Assert.DoesNotContain("Warning:", outcome.Detail);
        Assert.DoesNotContain("Note:", outcome.Detail);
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
    public async Task PublishCore_WithItemResolver_MapsDraftToRegistrySchema()
    {
        // Live finding 2026-12-14: the raw pipeline draft (Jellyfin shapes,
        // no identity) was rejected 400 by the registry's schema-v1 validator.
        // With a resolver the document is mapped like the ingest hook.
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue,
                itemResolver: itemId => new AngelFin.Plugin.Generation.Pipeline.GenerationItemInfo(
                    itemId, "Movie", 2021, "Video", 7_200_000,
                    new Dictionary<string, string> { ["tmdb"] = "550", ["imdb"] = "tt0137523" }));

        Assert.True(outcome.Ok, outcome.Detail);
        var request = Assert.Single(_handler.Requests);
        Assert.Contains("\"tmdbId\":550", request.Body);
        Assert.Contains("\"mediaType\":\"movie\"", request.Body);
        Assert.Contains("\"imdbId\":\"tt0137523\"", request.Body);
        Assert.Contains("\"filterId\":\"pending-ingest\"", request.Body);
        Assert.Contains("\"name\":\"theatrical\"", request.Body);
    }

    [Fact]
    public async Task PublishCore_RevisionMode_MapsDraftWithTargetChainId()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-1","revisionId":"rev-2","revision":2,"etag":"W/\"p2\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "revision", filterId: "flt-1", confirm: "yes", client: client, queue: queue,
                itemResolver: itemId => new AngelFin.Plugin.Generation.Pipeline.GenerationItemInfo(
                    itemId, "Movie", 2021, "Video", 7_200_000,
                    new Dictionary<string, string> { ["tmdb"] = "550" }));

        Assert.True(outcome.Ok, outcome.Detail);
        var request = Assert.Single(_handler.Requests);
        Assert.Contains("/api/registry/v1/filters/flt-1/revisions", request.Path);
        Assert.Contains("\"filterId\":\"flt-1\"", request.Body);
    }

    [Fact]
    public async Task PublishCore_ItemWithoutTmdbId_FailsClosed_WithClearMessage()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created, "{}");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue,
                itemResolver: itemId => new AngelFin.Plugin.Generation.Pipeline.GenerationItemInfo(
                    itemId, "Movie", 2021, "Video", null, null));

        Assert.False(outcome.Ok);
        Assert.Contains("TMDB provider id", outcome.Detail);
        Assert.Empty(_handler.Requests); // nothing sent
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

    // ---- PLG-053: fail-closed publish scope (revoked/absent/read-only token
    // → ZERO outbound requests, disclosed in the dashboard outcome) ----

    [Fact]
    public async Task PublishCore_MissingToken_FailsClosed_BeforeAnyRequest()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created, """{"filterId":"flt-x","revisionId":"rev-1"}""");
        AngelFinRuntime.PublishTokenResolver = () => null; // token configured nowhere

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("fail closed", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no request was sent", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_handler.Requests); // the stub would have answered — it was never called
    }

    [Fact]
    public async Task PublishCore_RevokedToken_FailsClosed_BeforeAnyRequest()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created, """{"filterId":"flt-x","revisionId":"rev-1"}""");
        AngelFinRuntime.PublishTokenResolver = () => DeviceTokenRevocation.MarkInvalid(
            new DeviceToken { Token = "secret-token", Scope = TokenScope.Publish });

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("fail closed", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invalid/revoked", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task PublishCore_ReadOnlyToken_FailsClosed_BeforeAnyRequest()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created, """{"filterId":"flt-x","revisionId":"rev-1"}""");
        AngelFinRuntime.PublishTokenResolver = () =>
            new DeviceToken { Token = "secret-token", Scope = TokenScope.Read };

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "revision", filterId: "flt-1", confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("fail closed", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("read-only", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task PublishCore_ExplicitRevokedToken_FailsClosed_BeforeAnyRequest()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created, """{"filterId":"flt-x","revisionId":"rev-1"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue,
                publishToken: DeviceTokenRevocation.MarkInvalid(
                    new DeviceToken { Token = "secret-token", Scope = TokenScope.Publish }));

        Assert.False(outcome.Ok);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task PublishCore_PublishScopedToken_IsAllowedThrough()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");
        AngelFinRuntime.PublishTokenResolver = () =>
            new DeviceToken { Token = "secret-token", Scope = TokenScope.Publish };

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("/api/registry/v1/filters", Assert.Single(_handler.Requests).Path);
    }

    // ---- PLG-053: publication identity persistence ----

    [Fact]
    public async Task PublishCore_ConfirmedNewChain_PersistsPublicationIdentity()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");
        var publicationDir = Path.Combine(_dir, "community");
        var store = new CommunityPublicationStore(publicationDir);

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue,
                publications: store);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Contains("recorded locally", outcome.Detail);

        var record = store.Get("flt-new");
        Assert.NotNull(record);
        Assert.Equal("rev-1", record!.RevisionId);
        Assert.Equal(1, record.Revision);
        Assert.Equal("W/\"p1\"", record.ETag);
        Assert.Equal("PENDING_REVIEW", record.Status);
        Assert.True(record.PublishedAtUtc > DateTimeOffset.UtcNow.AddMinutes(-5));

        // Survives a restart: a fresh store over the same directory sees it.
        var reloaded = new CommunityPublicationStore(publicationDir).Get("flt-new");
        Assert.Equal("rev-1", reloaded!.RevisionId);
        Assert.Equal("PENDING_REVIEW", reloaded.Status);
    }

    [Fact]
    public async Task PublishCore_ConfirmedRevision_PersistsPublicationIdentity()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.OK,
            """{"filterId":null,"revisionId":"rev-5","revision":5,"etag":"W/\"r5\"","status":"PENDING_REVIEW"}""");
        var publicationDir = Path.Combine(_dir, "community");
        var store = new CommunityPublicationStore(publicationDir);

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "revision", filterId: "flt-1", confirm: "yes", client: client, queue: queue,
                publications: store);

        Assert.True(outcome.Ok, outcome.Detail);
        // Server payload omitted filterId — the revision-mode filterId is recorded.
        Assert.Equal("rev-5", store.Get("flt-1")!.RevisionId);
        Assert.Equal(5, store.Get("flt-1")!.Revision);
        Assert.Equal("W/\"r5\"", store.Get("flt-1")!.ETag);
    }

    [Fact]
    public async Task PublishCore_WithoutPublicationStore_StillPublishes()
    {
        var queue = NewQueueWithCompletedDraft();
        var job = queue.Jobs.Single();
        var client = NewClient(HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(job.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("rev-1", outcome.RevisionId);
    }

    // ---- v0.5.2.4: fetched Community filters record a publication identity ----

    private sealed class FakePublicationStore : ICommunityPublicationStore
    {
        public List<CommunityPublication> Records { get; } = [];

        public bool ThrowOnRecord { get; set; }

        public void Record(CommunityPublication publication)
        {
            if (ThrowOnRecord)
            {
                throw new InvalidOperationException("store is broken");
            }

            Records.Add(publication);
        }

        public CommunityPublication? Get(string filterId) =>
            Records.LastOrDefault(p => string.Equals(p.FilterId, filterId, StringComparison.Ordinal));

        public IReadOnlyList<CommunityPublication> All() => Records;
    }

    [Fact]
    public async Task FetchCore_Success_RecordsCommunityPublicationIdentity()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-9","revision":9,"etag":"W/\"r9\"","status":"APPROVED","filterId":"flt-1","document":"""
            + ApprovedDocJson + "}");
        var store = new FakePublicationStore();

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client, publications: store);

        Assert.True(outcome.Ok, outcome.Detail);
        var record = Assert.Single(store.Records);
        Assert.Equal("flt-1", record.FilterId);
        Assert.Equal("rev-9", record.RevisionId);
        Assert.Equal(9, record.Revision);
        Assert.Equal("W/\"r9\"", record.ETag);
        Assert.Equal("APPROVED", record.Status);
        Assert.True(record.PublishedAtUtc > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task FetchCore_NonApprovedRevision_RecordsNoPublication()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-2","revision":2,"etag":"W/\"r2\"","status":"PENDING_REVIEW","filterId":"flt-1","document":"""
            + ApprovedDocJson + "}");
        var store = new FakePublicationStore();

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client, publications: store);

        Assert.False(outcome.Ok);
        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task FetchCore_RegistryError_RecordsNoPublication()
    {
        var client = NewClient(HttpStatusCode.InternalServerError, "{}");
        var store = new FakePublicationStore();

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client, publications: store);

        Assert.False(outcome.Ok);
        Assert.Contains("Community fetch failed", outcome.Detail);
        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task FetchCore_NotModified_RecordsNoPublication()
    {
        var client = NewClient(HttpStatusCode.NotModified, string.Empty);
        var store = new FakePublicationStore();

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: "W/\"r9\"", client: client, publications: store);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Contains("unchanged", outcome.Detail);
        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task FetchCore_PublicationStoreThrows_StillDeploys()
    {
        var client = NewClient(HttpStatusCode.OK,
            """{"revisionId":"rev-9","revision":9,"etag":"W/\"r9\"","status":"APPROVED","filterId":"flt-1","document":"""
            + ApprovedDocJson + "}");
        var store = new FakePublicationStore { ThrowOnRecord = true };

        var outcome = await new AngelFinCommunityController()
            .FetchCore("flt-1", cachedEtag: null, client: client, publications: store);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.NotNull(outcome.WrittenPath);
        Assert.True(File.Exists(outcome.WrittenPath));
    }

    [Fact]
    public async Task FetchCore_AutoAnalyzeOnDownload_EnqueuesLocalMediaCandidates()
    {
        var itemId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var inventory = new LibraryInventorySnapshot
        {
            Items = new Dictionary<string, LibraryItemInfo>
            {
                [itemId.ToString("D")] = new LibraryItemInfo
                {
                    ItemGuid = itemId.ToString("D"),
                    ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "98" },
                    RuntimeMs = 8_924_000,
                    MediaType = "Movie",
                    Title = "Gladiator"
                }
            }
        };
        var syncDir = Path.Combine(_dir, "sync");
        var queue = new AngelFin.Plugin.Synchronization.SynchronizationAnalysisQueue(syncDir);
        var syncStore = new AngelFin.Plugin.Synchronization.JsonSynchronizationStore(syncDir);
        var settings = new AngelFin.Plugin.Synchronization.SynchronizationSettings
        {
            AutoAnalyzeOnDownload = true
        }.Clamp();
        var priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
        var priorStore = AngelFinRuntime.SynchronizationStore;
        var priorService = AngelFinRuntime.SynchronizationService;
        try
        {
            AngelFinRuntime.SynchronizationAnalysisQueue = queue;
            AngelFinRuntime.SynchronizationStore = syncStore;
            AngelFinRuntime.SynchronizationService = new AngelFin.Plugin.Synchronization.FilterSynchronizationService(
                syncStore, settings);

            var outcome = await new AngelFinCommunityController()
                .FetchCore("flt-g", cachedEtag: null, client: GladiatorClient(), inventory: inventory);

            Assert.True(outcome.Ok, outcome.Detail);
            var entry = Assert.Single(queue.Load());
            Assert.Equal(itemId.ToString("D"), entry.MediaItemId);
            Assert.Equal("flt-g", entry.FilterId);
            Assert.Equal(AngelFin.Plugin.Synchronization.SynchronizationQueueState.Queued, entry.State);
            Assert.Equal("auto-analyze-on-download", entry.Reason);
        }
        finally
        {
            AngelFinRuntime.SynchronizationAnalysisQueue = priorQueue;
            AngelFinRuntime.SynchronizationStore = priorStore;
            AngelFinRuntime.SynchronizationService = priorService;
        }
    }
}
