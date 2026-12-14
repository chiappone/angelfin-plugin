using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// PLG-111 (issue #50): explicit movie picker for generation —
/// generation-search mapping (movies only, term filter, N-form ids,
/// filter flag, latest-job join) and generation-jobs enqueue gates
/// (enabled/consent/item/scope), dedupe and payload fields.
/// </summary>
public sealed class AngelFinGenerationJobsControllerTests : IDisposable
{
    private const string LoadedDocJson = """
        {"schemaVersion":1,"filterId":"flt-1","revisionId":"rev-1","work":{"title":"Alien Contact","year":2021},
         "edition":{"runtimeMs":7200000},
         "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
        """;

    private static readonly Guid MovieGuid = Guid.NewGuid();
    private static readonly Guid OtherMovieGuid = Guid.NewGuid();
    private static readonly Guid EpisodeGuid = Guid.NewGuid();

    private readonly string _dir;
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly Func<AngelFin.Plugin.Security.DeviceToken?>? _priorPublishTokenResolver;
    private readonly Func<AngelFin.Plugin.Registry.ICommunityDraftClient?>? _priorDraftClientFactory;

    public AngelFinGenerationJobsControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-gen-jobs-tests", Guid.NewGuid().ToString("N"));
        _genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_genDir);
        Directory.CreateDirectory(Path.Combine(_dir, "filters"));
        File.WriteAllText(Path.Combine(_dir, "filters", "alien-contact.json"), LoadedDocJson);
        _priorFilters = AngelFinRuntime.Filters;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance,
            new FilterLoadOptions { FilterDataDirectory = Path.Combine(_dir, "filters") });

        // Community publication is mandatory for generation: wire a publish-
        // scoped token and a (never-called) draft client so the happy-path
        // enqueue tests pass the new fail-closed gate. Individual tests
        // override these to exercise the gate itself.
        _priorPublishTokenResolver = AngelFinRuntime.PublishTokenResolver;
        _priorDraftClientFactory = AngelFinRuntime.CommunityDraftClientFactory;
        AngelFinRuntime.PublishTokenResolver = () => new AngelFin.Plugin.Security.DeviceToken
        {
            Token = "test-token",
            Scope = AngelFin.Plugin.Security.TokenScope.Publish
        };
        AngelFinRuntime.CommunityDraftClientFactory = () => new NeverCalledDraftClient();
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.PublishTokenResolver = _priorPublishTokenResolver;
        AngelFinRuntime.CommunityDraftClientFactory = _priorDraftClientFactory;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string N(Guid guid) => guid.ToString("N");

    private void EnableGeneration(Action<GenerationConfig>? configure = null)
    {
        var config = new GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true };
        configure?.Invoke(config);
        new GenerationConfigStore(_genDir).Save(config);
    }

    private StubProvisioner DefaultProvisioner()
    {
        var provisioner = new StubProvisioner();
        provisioner.Add(new GenerationItemInfo(
            N(MovieGuid), "Alien Contact", 2021, "Movie", 7_200_000));
        provisioner.Add(new GenerationItemInfo(
            N(OtherMovieGuid), "Deep Rift", 2019, "Movie", 6_600_000));
        return provisioner;
    }

    private (AngelFinGenerationJobsController Controller, GenerationJobQueue Queue) NewController(
        IGenerationConfigStore? configStore = null,
        IGenerationItemProvisioner? provisioner = null)
    {
        var store = configStore ?? new GenerationConfigStore(_genDir);
        var queue = new GenerationJobQueue(_genDir, store);
        var services = new ServiceCollection();
        services.AddSingleton<IGenerationConfigStore>(store);
        services.AddSingleton<IGenerationItemProvisioner>(provisioner ?? new StubProvisioner());
        services.AddSingleton<IGenerationPipeline>(new StubPipeline());
        services.AddSingleton(queue);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var controller = new AngelFinGenerationJobsController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        return (controller, queue);
    }

    private static JsonElement Body(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        var json = JsonSerializer.Serialize(objectResult.Value);
        return JsonDocument.Parse(json).RootElement;
    }

    private static IReadOnlyList<BaseItem> Library() => new List<BaseItem>
    {
        new Movie { Id = MovieGuid, Name = "Alien Contact", ProductionYear = 2021 },
        new Movie { Id = OtherMovieGuid, Name = "Deep Rift", ProductionYear = 2019 },
        new Episode { Id = EpisodeGuid, Name = "Alien Contact" }
    };

    // ---- generation-search ----

    [Fact]
    public void Search_MoviesOnly_TermFilter_MapsNFormYearAndFilterFlag()
    {
        var (controller, _) = NewController();

        var result = controller.SearchCore(Library(), "alien", null);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement;
        var items = body.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        var item = items[0];
        Assert.Equal(N(MovieGuid), item.GetProperty("itemId").GetString());
        Assert.Equal("Alien Contact", item.GetProperty("name").GetString());
        Assert.Equal(2021, item.GetProperty("year").GetInt32());
        Assert.True(item.GetProperty("hasFilter").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("job").ValueKind);
    }

    [Fact]
    public void Search_TermIsCaseInsensitive_AndNonMoviesAreExcluded()
    {
        var (controller, _) = NewController();

        var result = controller.SearchCore(Library(), "DEEP RIFT", null);

        var items = Body(result).GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal(N(OtherMovieGuid), items[0].GetProperty("itemId").GetString());
        Assert.False(items[0].GetProperty("hasFilter").GetBoolean());
    }

    [Fact]
    public void Search_NoQuery_ReturnsAllMovies_BoundedByLimit()
    {
        var (controller, _) = NewController();

        var all = Body(controller.SearchCore(Library(), null, null)).GetProperty("items");
        Assert.Equal(2, all.GetArrayLength()); // both movies, episode excluded
        Assert.Equal("Alien Contact", all[0].GetProperty("name").GetString()); // name-ordered

        var one = Body(controller.SearchCore(Library(), null, 1)).GetProperty("items");
        Assert.Equal(1, one.GetArrayLength());
    }

    [Fact]
    public void Search_JoinsLatestJobForTheItem_AnyDedupeKey()
    {
        var (controller, queue) = NewController();
        EnableGeneration(); // the queue re-checks the enabled gate on Enqueue
        var request = new GenerationJobRequest(N(MovieGuid), null, new[] { "language" });
        var (first, _) = queue.Enqueue(request, "fp");
        var (second, _) = queue.Enqueue(
            new GenerationJobRequest(N(MovieGuid), null, new[] { "violence" }), "fp");
        Assert.NotEqual(first!.JobId, second!.JobId); // different dedupe keys, same item
        // "first" is the latest by UpdatedUtc even though "second" was enqueued last.
        queue.Update(first with { UpdatedUtc = second.CreatedUtc.AddMinutes(1) });

        var items = Body(controller.SearchCore(Library(), null, null)).GetProperty("items");

        var row = items.EnumerateArray().Single(i =>
            i.GetProperty("itemId").GetString() == N(MovieGuid));
        Assert.Equal(first.JobId, row.GetProperty("job").GetProperty("jobId").GetString());
        Assert.Equal("Queued", row.GetProperty("job").GetProperty("status").GetString());
    }

    // ---- generation-jobs (enqueue) ----

    [Fact]
    public void CreateJob_HappyPath_CreatesQueuedJob_WithScopeCategoriesAndFingerprint()
    {
        EnableGeneration();
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        var body = Body(result);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("created").GetBoolean());
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.StartsWith("gen-", body.GetProperty("jobId").GetString());

        var job = queue.Jobs.Single();
        Assert.Equal(N(MovieGuid), job.ItemId);
        Assert.Equal(
            new[] { "language", "sexNudity", "violence", "substances", "misc" },
            job.RequestedCategories);
        Assert.Equal(
            GenerationJobQueue.ComputeDedupeKey(
                new GenerationJobRequest(N(MovieGuid), null, job.RequestedCategories),
                StubPipeline.Fingerprint),
            job.DedupeKey);
    }

    [Fact]
    public void CreateJob_DuplicateSubmission_DedupesAsNoOp()
    {
        EnableGeneration();
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var first = Body(controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid))));
        var second = Body(controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid))));

        Assert.True(first.GetProperty("created").GetBoolean());
        Assert.False(second.GetProperty("created").GetBoolean());
        Assert.Equal(first.GetProperty("jobId").GetString(), second.GetProperty("jobId").GetString());
        Assert.Equal("Queued", second.GetProperty("status").GetString());
        Assert.Single(queue.Jobs);
    }

    [Fact]
    public void CreateJob_Regenerate_AfterCompletedJob_CreatesFreshAttempt()
    {
        EnableGeneration();
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var first = Body(controller.CreateCore(
            new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid))));
        var job = queue.Jobs.Single();
        queue.Update(job with { Status = GenerationJobStatus.Completed, DraftPath = "/drafts/x.json" });

        // Plain Generate is still a no-op against the completed job...
        var duplicate = Body(controller.CreateCore(
            new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid))));
        Assert.False(duplicate.GetProperty("created").GetBoolean());

        // ...but Regenerate queues a new attempt.
        var regen = Body(controller.CreateCore(
            new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid), Regenerate: true)));

        Assert.True(regen.GetProperty("created").GetBoolean());
        Assert.Equal("Queued", regen.GetProperty("status").GetString());
        Assert.Equal(2, queue.Jobs.Count);
    }

    [Fact]
    public void CreateJob_MissingItemId_Returns400()
    {
        EnableGeneration();
        var (controller, _) = NewController();

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(" "));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("itemId is required", Body(result).GetProperty("error").GetString());
    }

    [Fact]
    public void CreateJob_ConfigStoreUnavailable_Returns503()
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
        var controller = new AngelFinGenerationJobsController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(
            "generation configuration store unavailable",
            Body(result).GetProperty("error").GetString());
    }

    [Fact]
    public void CreateJob_GenerationDisabled_Returns400()
    {
        // Consent on but the toggle off — the disabled gate must fire first.
        new GenerationConfigStore(_genDir).Save(new GenerationConfig
        {
            ExternalInferenceConsent = true,
            GenerationEnabled = false
        });
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("generation is disabled", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void CreateJob_ConsentMissing_Returns400ConsentMessage_NotDisabledMessage()
    {
        // GenerationEnabled bypassing Clamp: proves the consent gate is
        // checked explicitly and reported distinctly from "disabled".
        var stubStore = new StubConfigStore
        {
            Config = new GenerationConfig { ExternalInferenceConsent = false, GenerationEnabled = true }
        };
        var (controller, _) = NewController(configStore: stubStore, provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(
            "external-inference consent is required",
            Body(result).GetProperty("error").GetString());
    }

    [Fact]
    public void CreateJob_CommunityNotConfigured_Returns400_TokenRequiredMessage()
    {
        // The open-source flow auto-publishes every generated filter, so a
        // missing registry URL/token blocks generation entirely — even with
        // generation enabled and consent granted.
        EnableGeneration();
        AngelFinRuntime.CommunityDraftClientFactory = () => null;
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Contains("required to generate filters", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void CreateJob_ReadOnlyToken_Returns400_PublishScopeRequired()
    {
        EnableGeneration();
        AngelFinRuntime.PublishTokenResolver = () => new AngelFin.Plugin.Security.DeviceToken
        {
            Token = "read-only",
            Scope = AngelFin.Plugin.Security.TokenScope.Read
        };
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Contains("publish scope", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void CreateJob_MissingToken_Returns400_PublishScopeRequired()
    {
        EnableGeneration();
        AngelFinRuntime.PublishTokenResolver = () => null;
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Contains("publish scope", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void CreateJob_UnknownItem_Returns404()
    {
        EnableGeneration();
        var (controller, queue) = NewController();

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(Guid.NewGuid())));

        Assert.Equal(404, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("item not found", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void CreateJob_EmptyCategoryScope_Returns400()
    {
        EnableGeneration(c => c.CategoryScope = new Dictionary<string, bool>
        {
            ["language"] = false,
            ["sexNudity"] = false,
            ["violence"] = false,
            ["substances"] = false,
            ["misc"] = false
        });
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var result = controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(N(MovieGuid)));

        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(
            "no generation categories enabled in category scope",
            Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public async Task CreateJob_JsonPost_WiresThroughActionAndPersistsJob()
    {
        EnableGeneration();
        var (controller, queue) = NewController(provisioner: DefaultProvisioner());

        var payload = JsonSerializer.SerializeToUtf8Bytes(new { itemId = N(MovieGuid) });
        controller.ControllerContext.HttpContext.Request.ContentType = "application/json";
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(payload);
        controller.ControllerContext.HttpContext.Request.ContentLength = payload.Length;

        var result = await controller.CreateJob();

        var body = Body(result);
        Assert.True(body.GetProperty("created").GetBoolean());
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.Single(queue.Jobs);
    }

    // ---- dashboard Generation card ----

    [Fact]
    public void Dashboard_GenerationCard_RendersMoviePicker()
    {
        AngelFinRuntime.GenerationDirectory = _genDir;
        try
        {
            EnableGeneration();
            var html = (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

            Assert.Contains("gen-search-input", html);
            Assert.Contains("gen-search-btn", html);
            Assert.Contains("gen-search-results", html);
            Assert.Contains("generation-search", html);
            Assert.Contains("generation-jobs", html);
            Assert.Contains("<script>", html);
            // Stale PLG-110 auto-queue copy must be gone.
            Assert.DoesNotContain("queued automatically", html);
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = null;
        }
    }

    private sealed class StubConfigStore : IGenerationConfigStore
    {
        public GenerationConfig Config { get; set; } = new();

        public GenerationConfig Get() => Config.Clone();

        public void Save(GenerationConfig config) => Config = config;

        public bool IsCustomized() => true;
    }

    /// <summary>Draft client that fails any actual use — the enqueue gate only checks non-null.</summary>
    private sealed class NeverCalledDraftClient : AngelFin.Plugin.Registry.ICommunityDraftClient
    {
        public Task<AngelFin.Plugin.Registry.CommunityIngestResult> IngestDraftAsync(string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("generation enqueue must not call Community");

        public Task<AngelFin.Plugin.Registry.CommunityFetchLatestResult> FetchLatestAsync(
            string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("generation enqueue must not call Community");

        public Task<AngelFin.Plugin.Registry.CommunityPublishResult> PublishFilterAsync(string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("generation enqueue must not call Community");

        public Task<AngelFin.Plugin.Registry.CommunityPublishResult> PublishRevisionAsync(
            string filterId, string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("generation enqueue must not call Community");
    }

    private sealed class StubProvisioner : IGenerationItemProvisioner
    {
        private readonly Dictionary<string, GenerationItemInfo> _items = new(StringComparer.Ordinal);

        public GenerationItemInfo? Resolve(string itemId) =>
            _items.TryGetValue(itemId.Trim(), out var info) ? info : null;

        public void Add(GenerationItemInfo info) => _items[info.ItemId] = info;
    }

    private sealed class StubPipeline : IGenerationPipeline
    {
        public const string Fingerprint = "fp-plg111";

        public string ConfigurationFingerprint => Fingerprint;

        public IReadOnlyList<GenerationStageDescriptor> Stages => Array.Empty<GenerationStageDescriptor>();

        public Task<GenerationStageOutcome> ExecuteStageAsync(
            GenerationStageContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException("not exercised by controller tests");
    }
}
