using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Series filters wave 1c: series-aware generation-search rows (kind,
/// hasFilter from loaded series documents, seriesBatch summary),
/// generation-episodes endpoint + pure mapper, and the series
/// generation-jobs fan-out (gates, TMDB requirement, season scope, batch
/// dedupe, regenerate, persistence and response shape).
/// </summary>
public sealed class SeriesGenerationJobsControllerTests : IDisposable
{
    private static readonly Guid SeriesGuid = Guid.NewGuid();
    private static readonly Guid MovieGuid = Guid.NewGuid();
    private static readonly Guid SpecialGuid = Guid.NewGuid();
    private static readonly Guid S1E1Guid = Guid.NewGuid();
    private static readonly Guid S1E2Guid = Guid.NewGuid();
    private static readonly Guid S2E1Guid = Guid.NewGuid();

    private const string SeriesV3DocJson = """
        {"schemaVersion":3,"filterId":"flt_breaking_bad_2008",
         "work":{"tmdbId":1396,"title":"Breaking Bad","year":2008,"mediaType":"series"},
         "episodes":[{"seasonNumber":1,"episodeNumber":1,"episodeTitle":"Pilot",
           "edition":{"name":"theatrical","runtimeMs":3480000},"entries":[]}]}
        """;

    private readonly string _dir;
    private readonly string _genDir;
    private readonly FilterLoader? _priorFilters;
    private readonly Func<DeviceToken?>? _priorPublishTokenResolver;
    private readonly Func<ICommunityDraftClient?>? _priorDraftClientFactory;

    public SeriesGenerationJobsControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-series-jobs-tests", Guid.NewGuid().ToString("N"));
        _genDir = Path.Combine(_dir, "generation");
        Directory.CreateDirectory(_genDir);
        Directory.CreateDirectory(Path.Combine(_dir, "filters"));

        _priorFilters = AngelFinRuntime.Filters;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance,
            new FilterLoadOptions { FilterDataDirectory = Path.Combine(_dir, "filters") });

        _priorPublishTokenResolver = AngelFinRuntime.PublishTokenResolver;
        _priorDraftClientFactory = AngelFinRuntime.CommunityDraftClientFactory;
        AngelFinRuntime.PublishTokenResolver = () => new DeviceToken
        {
            Token = "test-token",
            Scope = TokenScope.Publish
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
        var config = new GenerationConfig { GenerationEnabled = true };
        configure?.Invoke(config);
        new GenerationConfigStore(_genDir).Save(config);
    }

    // ---- fixtures ----

    private static Series NewSeries(
        Guid id, string title = "Breaking Bad", int? year = 2008, string? tmdb = "1396")
    {
        var series = new Series { Id = id, Name = title, ProductionYear = year };
        if (tmdb is not null)
        {
            series.ProviderIds["Tmdb"] = tmdb;
        }

        return series;
    }

    private static Episode NewEpisode(Guid id, int? season, int? number, string name, bool isVirtual = false) =>
        new()
        {
            Id = id,
            Name = name,
            ParentIndexNumber = season,
            IndexNumber = number,
            IsVirtualItem = isVirtual
        };

    /// <summary>Series + Specials (S0E1) + S1E1 + S1E2 + S2E1.</summary>
    private static List<BaseItem> SeriesItems() =>
    [
        NewSeries(SeriesGuid),
        NewEpisode(SpecialGuid, 0, 1, "Pilot (Special)"),
        NewEpisode(S1E1Guid, 1, 1, "Pilot"),
        NewEpisode(S1E2Guid, 1, 2, "Cat's in the Bag"),
        NewEpisode(S2E1Guid, 2, 1, "Seven Thirty-Seven")
    ];

    private static FakeItemProvisioner SeriesProvisioner(long? tmdb = 1396)
    {
        IReadOnlyDictionary<string, string>? providers = null;
        if (tmdb is { } id)
        {
            providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = id.ToString(CultureInfo.InvariantCulture)
            };
        }

        return new FakeItemProvisioner(new GenerationItemInfo(
            N(SeriesGuid), "Breaking Bad", 2008, "Series", null, providers));
    }

    private static SeriesGenerationBatch BatchRecord(
        string batchId,
        string seriesItemId,
        SeriesBatchStatus status,
        DateTimeOffset createdUtc,
        DateTimeOffset? updatedUtc) =>
        new(
            batchId,
            seriesItemId,
            "Breaking Bad",
            1396,
            2008,
            null,
            status,
            createdUtc,
            updatedUtc,
            Array.Empty<SeriesBatchEpisode>());

    // ---- fake library manager (DispatchProxy over ILibraryManager) ----

    public class FakeLibraryManagerProxy : DispatchProxy
    {
        public Func<Guid, BaseItem?>? OnGetItemById { get; set; }

        public Func<InternalItemsQuery, List<BaseItem>>? OnGetItemList { get; set; }

        public Exception? GetItemListException { get; set; }

        public InternalItemsQuery? LastQuery { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            switch (targetMethod.Name)
            {
                case "GetItemById":
                    return OnGetItemById?.Invoke((Guid)args![0]!);
                case "GetItemList":
                    LastQuery = (InternalItemsQuery)args![0]!;
                    if (GetItemListException is not null)
                    {
                        throw GetItemListException;
                    }

                    return OnGetItemList?.Invoke((InternalItemsQuery)args[0]!) ?? new List<BaseItem>();
                default:
                    var returnType = targetMethod.ReturnType;
                    if (returnType == typeof(void))
                    {
                        return null;
                    }

                    return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
            }
        }
    }

    private static (ILibraryManager Manager, FakeLibraryManagerProxy Proxy) NewLibraryManager(
        IReadOnlyList<BaseItem> items,
        Exception? queryException = null)
    {
        var manager = DispatchProxy.Create<ILibraryManager, FakeLibraryManagerProxy>();
        var proxy = (FakeLibraryManagerProxy)(object)manager;
        proxy.OnGetItemById = id => items.FirstOrDefault(i => i.Id == id);
        proxy.OnGetItemList = _ => items.ToList();
        proxy.GetItemListException = queryException;
        return (manager, proxy);
    }

    // ---- controller factory ----

    private (AngelFinGenerationJobsController Controller, GenerationJobQueue Queue, SeriesGenerationBatchStore Batches)
        NewController(
            IGenerationItemProvisioner? provisioner = null,
            ILibraryManager? libraryManager = null,
            bool withBatchStore = true,
            bool withLibraryManager = true,
            IGenerationConfigStore? configStore = null,
            IGenerationPipeline? pipeline = null)
    {
        var store = configStore ?? new GenerationConfigStore(_genDir);
        var queue = new GenerationJobQueue(_genDir, store);
        var batches = new SeriesGenerationBatchStore(_genDir);
        var services = new ServiceCollection();
        services.AddSingleton<IGenerationConfigStore>(store);
        services.AddSingleton<IGenerationItemProvisioner>(provisioner ?? new FakeItemProvisioner());
        services.AddSingleton<IGenerationPipeline>(pipeline ?? new StubPipeline());
        services.AddSingleton(queue);
        if (withBatchStore)
        {
            services.AddSingleton(batches);
        }

        if (withLibraryManager)
        {
            services.AddSingleton(libraryManager ?? NewLibraryManager(Array.Empty<BaseItem>()).Manager);
        }

        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var controller = new AngelFinGenerationJobsController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        return (controller, queue, batches);
    }

    private static IActionResult CreateSeries(
        AngelFinGenerationJobsController controller,
        IReadOnlyList<int>? seasons = null,
        bool? regenerate = null) =>
        controller.CreateCore(new AngelFinGenerationJobsController.GenerationJobCreateRequest(
            null,
            Regenerate: regenerate,
            SeriesItemId: N(SeriesGuid),
            Seasons: seasons));

    private static JsonElement Body(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        var json = JsonSerializer.Serialize(objectResult.Value);
        return JsonDocument.Parse(json).RootElement;
    }

    private static int StatusOf(IActionResult result) =>
        Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;

    // ---- generation-search ----

    [Fact]
    public void SearchCore_ReturnsMovieAndSeriesRows_WithKindSeriesBatch_AndExcludesEpisodes()
    {
        var (controller, _, batches) = NewController();
        var created = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        batches.Upsert(BatchRecord("sgb-abc12345-20261218120000000", N(SeriesGuid), SeriesBatchStatus.Running, created, null));
        var items = new List<BaseItem>
        {
            NewSeries(SeriesGuid),
            new Movie { Id = MovieGuid, Name = "Alien Contact", ProductionYear = 2021 },
            NewEpisode(S1E1Guid, 1, 1, "Pilot")
        };

        var rows = Body(controller.SearchCore(items, null, null, batches)).GetProperty("items");

        Assert.Equal(2, rows.GetArrayLength()); // episode still excluded
        var seriesRow = rows.EnumerateArray().Single(r => r.GetProperty("itemId").GetString() == N(SeriesGuid));
        Assert.Equal("Breaking Bad", seriesRow.GetProperty("name").GetString());
        Assert.Equal(2008, seriesRow.GetProperty("year").GetInt32());
        Assert.Equal("series", seriesRow.GetProperty("kind").GetString());
        Assert.False(seriesRow.GetProperty("hasFilter").GetBoolean());
        Assert.Equal(JsonValueKind.Null, seriesRow.GetProperty("job").ValueKind);
        Assert.Equal(
            "sgb-abc12345-20261218120000000",
            seriesRow.GetProperty("seriesBatch").GetProperty("batchId").GetString());
        Assert.Equal("Running", seriesRow.GetProperty("seriesBatch").GetProperty("status").GetString());

        var movieRow = rows.EnumerateArray().Single(r => r.GetProperty("itemId").GetString() == N(MovieGuid));
        Assert.Equal("movie", movieRow.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, movieRow.GetProperty("seriesBatch").ValueKind);
        Assert.Equal(JsonValueKind.Null, movieRow.GetProperty("job").ValueKind);
    }

    [Fact]
    public void SearchCore_SeriesRow_SeriesBatchNull_WhenNoBatchOrNoStore()
    {
        var (controller, _, batches) = NewController();
        var items = new List<BaseItem> { NewSeries(SeriesGuid) };

        var withEmptyStore = Body(controller.SearchCore(items, null, null, batches)).GetProperty("items");
        Assert.Equal(JsonValueKind.Null, withEmptyStore.EnumerateArray().Single().GetProperty("seriesBatch").ValueKind);

        var withoutStore = Body(controller.SearchCore(items, null, null)).GetProperty("items");
        var row = withoutStore.EnumerateArray().Single();
        Assert.Equal(JsonValueKind.Null, row.GetProperty("seriesBatch").ValueKind);
        Assert.Equal("series", row.GetProperty("kind").GetString());
    }

    [Fact]
    public void SearchCore_SeriesHasFilter_FromLoadedSeriesDocument()
    {
        File.WriteAllText(Path.Combine(_dir, "filters", "breaking-bad.json"), SeriesV3DocJson);
        var (controller, _, batches) = NewController();
        var items = new List<BaseItem> { NewSeries(SeriesGuid), NewSeries(Guid.NewGuid(), "Other Show", 2010, tmdb: "999") };

        var rows = Body(controller.SearchCore(items, null, null, batches)).GetProperty("items").EnumerateArray().ToList();

        var breakingBad = rows.Single(r => r.GetProperty("name").GetString() == "Breaking Bad");
        Assert.True(breakingBad.GetProperty("hasFilter").GetBoolean());
        var other = rows.Single(r => r.GetProperty("name").GetString() == "Other Show");
        Assert.False(other.GetProperty("hasFilter").GetBoolean());
    }

    [Fact]
    public void MapSearchCandidates_MapsMoviesAndSeries_WithTmdbId_AndExcludesEpisodes()
    {
        var items = new List<BaseItem>
        {
            new Movie { Id = MovieGuid, Name = "Alien Contact", ProductionYear = 2021 },
            NewSeries(SeriesGuid, "Breaking Bad", 2008, tmdb: "1396"),
            NewSeries(Guid.NewGuid(), "No Tmdb Show", 2010, tmdb: null),
            NewSeries(Guid.NewGuid(), "Bad Tmdb Show", 2011, tmdb: "abc"),
            NewEpisode(S1E1Guid, 1, 1, "Pilot")
        };

        var candidates = AngelFinGenerationJobsController.MapSearchCandidates(items);

        Assert.Equal(4, candidates.Count); // episode excluded
        var movie = candidates.Single(c => c.ItemId == N(MovieGuid));
        Assert.Equal("movie", movie.Kind);
        Assert.Null(movie.TmdbId);
        Assert.Equal("Alien Contact", movie.Name);
        Assert.Equal(2021, movie.Year);

        var series = candidates.Single(c => c.ItemId == N(SeriesGuid));
        Assert.Equal("series", series.Kind);
        Assert.Equal(1396, series.TmdbId);
        Assert.Equal("Breaking Bad", series.Name);
        Assert.Equal(2008, series.Year);
        Assert.Null(candidates.Single(c => c.Name == "No Tmdb Show").TmdbId);
        Assert.Null(candidates.Single(c => c.Name == "Bad Tmdb Show").TmdbId);
    }

    [Fact]
    public void BuildSearchResponse_SeriesHasFilter_MatchesSeriesDocumentByTmdbId_WithTitleFallback()
    {
        var documents = new List<FilterDocument>
        {
            new()
            {
                SchemaVersion = 3,
                Work = new WorkInfo { MediaType = "series", TmdbId = 1396, Title = "Breaking Bad" }
            },
            new()
            {
                SchemaVersion = 1,
                Work = new WorkInfo { MediaType = "movie", TmdbId = 1396, Title = "Movie Collision" }
            }
        };
        var candidates = new List<AngelFinGenerationJobsController.GenerationSearchCandidate>
        {
            new("s-tmdb-match", "Breaking Bad", 2008, "series", 1396),
            new("s-tmdb-miss", "Other Show", 2010, "series", 9999),
            new("s-title-fallback", "Breaking Bad", 2008, "series", null),
            new("s-title-miss", "No Such Show", 2010, "series", null),
            new("s-movie-doc-only", "Movie Collision", 2021, "series", null)
        };

        var response = AngelFinGenerationJobsController.BuildSearchResponse(
            candidates, null, null, documents, Array.Empty<GenerationJob>());

        var rows = response.Items.ToDictionary(i => i.ItemId);
        Assert.True(rows["s-tmdb-match"].HasFilter);
        Assert.True(rows["s-title-fallback"].HasFilter);
        Assert.False(rows["s-tmdb-miss"].HasFilter);
        Assert.False(rows["s-title-miss"].HasFilter);
        // A movie document's tmdbId/title must not count as a series filter.
        Assert.False(rows["s-movie-doc-only"].HasFilter);
        Assert.All(rows.Values, r => Assert.Equal("series", r.Kind));
    }

    [Fact]
    public void BuildSearchResponse_SeriesBatch_IsLatestByUpdatedOrCreated_CaseInsensitiveItemMatch()
    {
        var created = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var batches = new List<SeriesGenerationBatch>
        {
            BatchRecord("sgb-old", "S-TMDB-MATCH", SeriesBatchStatus.Completed, created, null),
            BatchRecord("sgb-new", "s-tmdb-match", SeriesBatchStatus.Running, created, created.AddMinutes(5))
        };
        var candidates = new List<AngelFinGenerationJobsController.GenerationSearchCandidate>
        {
            new("s-tmdb-match", "Show", 2008, "series", 1396)
        };
        var jobs = new List<GenerationJob>
        {
            new("gen-1", "s-tmdb-match", null, Array.Empty<string>(), "key",
                GenerationJobStatus.Queued, created, null, Array.Empty<GenerationStageState>(), null)
        };

        var response = AngelFinGenerationJobsController.BuildSearchResponse(
            candidates, null, null, Array.Empty<FilterDocument>(), jobs, batches);

        var row = Assert.Single(response.Items);
        Assert.Equal("sgb-new", row.SeriesBatch!.BatchId);
        Assert.Equal("Running", row.SeriesBatch.Status);
        // Series rows never carry a per-item job summary.
        Assert.Null(row.Job);
        Assert.Equal("series", row.Kind);
    }

    // ---- generation-episodes ----

    [Fact]
    public void BuildEpisodeList_FiltersVirtualAndNonEpisodes_OrdersBySeasonEpisodeName_DefaultsNumbers()
    {
        var items = new List<BaseItem>
        {
            new Movie { Id = MovieGuid, Name = "Not an episode" },
            NewEpisode(S1E2Guid, 1, 2, "Cat's in the Bag"),
            NewEpisode(Guid.NewGuid(), 1, 1, "Virtual", isVirtual: true),
            NewEpisode(SpecialGuid, 0, 1, "Special"),
            NewEpisode(S1E1Guid, 1, 1, "Pilot"),
            NewEpisode(Guid.NewGuid(), 1, 2, "Alpha Tie Break"),
            NewEpisode(Guid.NewGuid(), null, null, "No Numbers")
        };

        var episodes = AngelFinGenerationJobsController.BuildEpisodeList(items);

        Assert.Equal(
            new[] { "Special", "Pilot", "Alpha Tie Break", "Cat's in the Bag", "No Numbers" },
            episodes.Select(e => e.Title).ToArray());
        Assert.Equal(0, episodes[0].SeasonNumber);
        Assert.Equal(1, episodes[0].EpisodeNumber);
        Assert.Equal(N(S1E1Guid), episodes[1].ItemId);
        Assert.Equal(1, episodes[1].SeasonNumber);
        Assert.Equal(1, episodes[1].EpisodeNumber);
        // Null season/episode sort last (int.MaxValue) and default to 0.
        Assert.Equal(0, episodes[4].SeasonNumber);
        Assert.Equal(0, episodes[4].EpisodeNumber);
        Assert.DoesNotContain(episodes, e => e.Title == "Virtual");
        Assert.DoesNotContain(episodes, e => e.Title == "Not an episode");
    }

    [Fact]
    public void Episodes_MissingOrInvalidSeriesItemId_Returns400()
    {
        var (controller, _, _) = NewController();
        foreach (var bad in new string?[] { null, string.Empty, "   ", "not-a-guid", "1234" })
        {
            var result = controller.Episodes(bad);

            Assert.Equal(400, StatusOf(result));
            Assert.Equal("seriesItemId is required (N-form guid)", Body(result).GetProperty("error").GetString());
        }
    }

    [Fact]
    public void Episodes_ReturnsOrderedEpisodes_WithQueryShape()
    {
        var items = SeriesItems();
        var (manager, proxy) = NewLibraryManager(items);
        var (controller, _, _) = NewController(libraryManager: manager);

        var result = controller.Episodes(N(SeriesGuid));

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement;
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal(N(SeriesGuid), body.GetProperty("seriesItemId").GetString());
        Assert.Equal("Breaking Bad", body.GetProperty("seriesTitle").GetString());

        var episodes = body.GetProperty("episodes").EnumerateArray().ToList();
        Assert.Equal(4, episodes.Count); // endpoint lists every season, specials included
        Assert.Equal(
            new[] { "Pilot (Special)", "Pilot", "Cat's in the Bag", "Seven Thirty-Seven" },
            episodes.Select(e => e.GetProperty("title").GetString()).ToArray());
        Assert.Equal(N(SpecialGuid), episodes[0].GetProperty("itemId").GetString());
        Assert.Equal(0, episodes[0].GetProperty("seasonNumber").GetInt32());
        Assert.Equal(1, episodes[0].GetProperty("episodeNumber").GetInt32());
        Assert.Equal(N(S2E1Guid), episodes[3].GetProperty("itemId").GetString());
        Assert.Equal(2, episodes[3].GetProperty("seasonNumber").GetInt32());
        Assert.Equal(1, episodes[3].GetProperty("episodeNumber").GetInt32());

        var query = proxy.LastQuery;
        Assert.NotNull(query);
        Assert.Equal(new[] { SeriesGuid }, query!.AncestorIds);
        Assert.Equal(new[] { Jellyfin.Data.Enums.BaseItemKind.Episode }, query.IncludeItemTypes);
        Assert.True(query.Recursive);
    }

    [Fact]
    public void Episodes_UnknownOrNonSeriesItem_Returns404()
    {
        var (emptyManager, _) = NewLibraryManager(Array.Empty<BaseItem>());
        var (controller, _, _) = NewController(libraryManager: emptyManager);
        var unknown = controller.Episodes(N(Guid.NewGuid()));
        Assert.Equal(404, StatusOf(unknown));
        Assert.Equal("series not found", Body(unknown).GetProperty("error").GetString());

        var (movieManager, _) = NewLibraryManager(new List<BaseItem>
        {
            new Movie { Id = MovieGuid, Name = "Alien Contact" }
        });
        var (movieController, _, _) = NewController(libraryManager: movieManager);
        var movie = movieController.Episodes(N(MovieGuid));
        Assert.Equal(404, StatusOf(movie));
        Assert.Equal("series not found", Body(movie).GetProperty("error").GetString());
    }

    [Fact]
    public void Episodes_LibraryQueryThrows_Returns503WithTypeName()
    {
        var (manager, _) = NewLibraryManager(SeriesItems(), new InvalidOperationException("db down"));
        var (controller, _, _) = NewController(libraryManager: manager);

        var result = controller.Episodes(N(SeriesGuid));

        Assert.Equal(503, StatusOf(result));
        Assert.Equal(
            "library query failed (InvalidOperationException)",
            Body(result).GetProperty("error").GetString());
    }

    [Fact]
    public void Episodes_LibraryManagerUnavailable_Returns503()
    {
        var (controller, _, _) = NewController(withLibraryManager: false);

        var result = controller.Episodes(N(SeriesGuid));

        Assert.Equal(503, StatusOf(result));
        Assert.Equal("library manager unavailable", Body(result).GetProperty("error").GetString());
    }

    // ---- generation-jobs series fan-out ----

    [Fact]
    public void CreateSeries_HappyPath_FansOutPerEpisodeJobs_PersistsBatch_AndReturnsShape()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(200, StatusOf(result));
        var body = Body(result);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("created").GetBoolean());
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        var batchId = body.GetProperty("batchId").GetString()!;
        Assert.Matches(@"^sgb-[0-9a-f]{8}-[0-9]{17}$", batchId);
        Assert.StartsWith($"sgb-{N(SeriesGuid)[..8]}-", batchId);

        var episodes = body.GetProperty("episodes").EnumerateArray().ToList();
        Assert.Equal(3, episodes.Count); // season 0 special excluded by default
        Assert.Equal(
            new[] { "Pilot", "Cat's in the Bag", "Seven Thirty-Seven" },
            episodes.Select(e => e.GetProperty("title").GetString()).ToArray());
        Assert.Equal(new[] { 1, 1, 2 }, episodes.Select(e => e.GetProperty("seasonNumber").GetInt32()).ToArray());
        Assert.Equal(new[] { 1, 2, 1 }, episodes.Select(e => e.GetProperty("episodeNumber").GetInt32()).ToArray());
        Assert.All(episodes, e => Assert.True(e.GetProperty("created").GetBoolean()));
        Assert.All(episodes, e => Assert.StartsWith("gen-", e.GetProperty("jobId").GetString()));

        var expectedCategories = new[] { "language", "sexNudity", "violence", "substances", "misc" };
        Assert.Equal(3, queue.Jobs.Count);
        Assert.DoesNotContain(queue.Jobs, j => j.ItemId == N(SpecialGuid));
        foreach (var ep in episodes)
        {
            var job = queue.Jobs.Single(j => j.JobId == ep.GetProperty("jobId").GetString());
            Assert.Equal(ep.GetProperty("itemId").GetString(), job.ItemId);
            Assert.Equal(GenerationJobStatus.Queued, job.Status);
            Assert.Equal(expectedCategories, job.RequestedCategories);
            Assert.Equal(
                GenerationJobQueue.ComputeDedupeKey(
                    new GenerationJobRequest(job.ItemId, null, expectedCategories),
                    StubPipeline.Fingerprint),
                job.DedupeKey);
        }

        var persisted = Assert.Single(new SeriesGenerationBatchStore(_genDir).Batches);
        Assert.Equal(batchId, persisted.BatchId);
        Assert.Equal(N(SeriesGuid), persisted.SeriesItemId);
        Assert.Equal("Breaking Bad", persisted.SeriesTitle);
        Assert.Equal(1396, persisted.SeriesTmdbId);
        Assert.Equal(2008, persisted.SeriesYear);
        Assert.Null(persisted.SeasonScope);
        Assert.Equal(SeriesBatchStatus.Queued, persisted.Status);
        Assert.Null(persisted.UpdatedUtc);
        Assert.Equal(3, persisted.Episodes.Count);
        Assert.All(persisted.Episodes, e => Assert.False(e.Reused));
        Assert.Equal(
            episodes.Select(e => e.GetProperty("jobId").GetString()).ToArray(),
            persisted.Episodes.Select(e => e.JobId).ToArray());
        Assert.Equal(N(S1E1Guid), persisted.Episodes[0].EpisodeItemId);
        Assert.Equal("Pilot", persisted.Episodes[0].EpisodeTitle);
        Assert.Equal(batchId, batches.Get(batchId)!.BatchId);
    }

    [Fact]
    public void CreateSeries_DefaultScope_ExcludesSpecials()
    {
        EnableGeneration();
        var items = new List<BaseItem>
        {
            NewSeries(SeriesGuid),
            NewEpisode(SpecialGuid, 0, 1, "Pilot (Special)"),
            NewEpisode(S1E1Guid, 1, 1, "Pilot")
        };
        var (manager, _) = NewLibraryManager(items);
        var (controller, queue, _) = NewController(provisioner: SeriesProvisioner(), libraryManager: manager);

        var body = Body(CreateSeries(controller));

        var only = Assert.Single(body.GetProperty("episodes").EnumerateArray());
        Assert.Equal(N(S1E1Guid), only.GetProperty("itemId").GetString());
        Assert.Single(queue.Jobs);
        Assert.Equal(N(S1E1Guid), queue.Jobs.Single().ItemId);
    }

    [Fact]
    public void CreateSeries_ExplicitSeasons_NarrowsToThoseSeasons_AndPersistsSeasonScope()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, _) = NewController(provisioner: SeriesProvisioner(), libraryManager: manager);

        var body = Body(CreateSeries(controller, seasons: new[] { 2 }));

        Assert.True(body.GetProperty("created").GetBoolean());
        var only = Assert.Single(body.GetProperty("episodes").EnumerateArray());
        Assert.Equal(N(S2E1Guid), only.GetProperty("itemId").GetString());
        Assert.Equal("Seven Thirty-Seven", only.GetProperty("title").GetString());
        Assert.Single(queue.Jobs);
        var persisted = Assert.Single(new SeriesGenerationBatchStore(_genDir).Batches);
        Assert.Equal(new[] { 2 }, persisted.SeasonScope!);
    }

    [Fact]
    public void CreateSeries_ExplicitSeasonZero_IncludesSpecialsOnly()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, _) = NewController(provisioner: SeriesProvisioner(), libraryManager: manager);

        var body = Body(CreateSeries(controller, seasons: new[] { 0 }));

        var only = Assert.Single(body.GetProperty("episodes").EnumerateArray());
        Assert.Equal(N(SpecialGuid), only.GetProperty("itemId").GetString());
        Assert.Equal(0, only.GetProperty("seasonNumber").GetInt32());
        Assert.Single(queue.Jobs);
        Assert.Equal(new[] { 0 }, Assert.Single(new SeriesGenerationBatchStore(_genDir).Batches).SeasonScope!);
    }

    [Fact]
    public void CreateSeries_ExplicitSeasonList_IncludesSpecialsWhenRequested_AndSortsScope()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, _) = NewController(provisioner: SeriesProvisioner(), libraryManager: manager);

        var body = Body(CreateSeries(controller, seasons: new[] { 1, 0, 1 }));

        var ids = body.GetProperty("episodes").EnumerateArray()
            .Select(e => e.GetProperty("itemId").GetString()).ToArray();
        Assert.Equal(new[] { N(SpecialGuid), N(S1E1Guid), N(S1E2Guid) }, ids);
        Assert.Equal(3, queue.Jobs.Count);
        Assert.Equal(new[] { 0, 1 }, Assert.Single(new SeriesGenerationBatchStore(_genDir).Batches).SeasonScope!);
    }

    [Fact]
    public void CreateSeries_NegativeSeason_Returns400_AndPersistsNothing()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller, seasons: new[] { 1, -2 });

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("seasons must be >= 0", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_OnlySpecialsInLibrary_DefaultScope_Returns400()
    {
        EnableGeneration();
        var specialOnly = new List<BaseItem>
        {
            NewSeries(SeriesGuid),
            NewEpisode(SpecialGuid, 0, 1, "Special")
        };
        var (manager, _) = NewLibraryManager(specialOnly);
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal(
            "no episodes found for series in the requested season scope",
            Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_NoEpisodesInLibrary_Returns400()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(new List<BaseItem> { NewSeries(SeriesGuid) });
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal(
            "no episodes found for series in the requested season scope",
            Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_SecondCallWhileQueued_ReturnsSameBatch_CreatedFalse_NoNewJobs()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var first = Body(CreateSeries(controller));
        Assert.True(first.GetProperty("created").GetBoolean());

        var second = Body(CreateSeries(controller));

        Assert.True(second.GetProperty("ok").GetBoolean());
        Assert.False(second.GetProperty("created").GetBoolean());
        Assert.Equal(first.GetProperty("batchId").GetString(), second.GetProperty("batchId").GetString());
        Assert.Equal("Queued", second.GetProperty("status").GetString());
        Assert.Equal(3, queue.Jobs.Count);
        Assert.Single(batches.Batches);
        var episodes = second.GetProperty("episodes").EnumerateArray().ToList();
        Assert.Equal(3, episodes.Count);
        Assert.All(episodes, e => Assert.False(e.GetProperty("created").GetBoolean()));
        Assert.Equal(
            first.GetProperty("episodes").EnumerateArray().Select(e => e.GetProperty("jobId").GetString()).ToArray(),
            episodes.Select(e => e.GetProperty("jobId").GetString()).ToArray());

        // Regenerate while queued still dedupes at the batch level.
        var regen = Body(CreateSeries(controller, regenerate: true));
        Assert.False(regen.GetProperty("created").GetBoolean());
        Assert.Equal(first.GetProperty("batchId").GetString(), regen.GetProperty("batchId").GetString());
        Assert.Equal(3, queue.Jobs.Count);
    }

    [Fact]
    public void CreateSeries_DifferentSeasonScope_IsNotDeduped_ReusesActiveJobs()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var all = Body(CreateSeries(controller));
        Thread.Sleep(3); // distinct batch-id millisecond timestamp
        var season1 = Body(CreateSeries(controller, seasons: new[] { 1 }));

        Assert.True(season1.GetProperty("created").GetBoolean());
        Assert.NotEqual(all.GetProperty("batchId").GetString(), season1.GetProperty("batchId").GetString());
        var episodes = season1.GetProperty("episodes").EnumerateArray().ToList();
        Assert.Equal(2, episodes.Count);
        Assert.All(episodes, e => Assert.False(e.GetProperty("created").GetBoolean())); // queued jobs reused
        Assert.Equal(3, queue.Jobs.Count);
        Assert.Equal(2, batches.Batches.Count);
        Assert.Equal(new[] { 1 }, batches.Get(season1.GetProperty("batchId").GetString()!)!.SeasonScope!);
    }

    [Fact]
    public void CreateSeries_AllCompleted_PlainGenerate_ReusesJobs_ReturnsTerminalCompletedBatch()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var first = Body(CreateSeries(controller));
        foreach (var job in queue.Jobs.ToList())
        {
            queue.Update(job with { Status = GenerationJobStatus.Completed, DraftPath = "/drafts/x.json" });
        }

        Thread.Sleep(3); // distinct batch-id millisecond timestamp
        var second = Body(CreateSeries(controller));

        Assert.True(second.GetProperty("created").GetBoolean());
        Assert.Equal("Completed", second.GetProperty("status").GetString());
        var episodes = second.GetProperty("episodes").EnumerateArray().ToList();
        Assert.Equal(3, episodes.Count);
        Assert.All(episodes, e => Assert.False(e.GetProperty("created").GetBoolean()));
        Assert.Equal(3, queue.Jobs.Count);
        Assert.Equal(2, batches.Batches.Count);
        var persisted = batches.Get(second.GetProperty("batchId").GetString()!)!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.Equal(
            first.GetProperty("episodes").EnumerateArray().Select(e => e.GetProperty("jobId").GetString()).ToArray(),
            episodes.Select(e => e.GetProperty("jobId").GetString()).ToArray());
    }

    [Fact]
    public void CreateSeries_Regenerate_CreatesNewChildJobs_AndNewQueuedBatch()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var first = Body(CreateSeries(controller));
        var firstJobIds = first.GetProperty("episodes").EnumerateArray()
            .Select(e => e.GetProperty("jobId").GetString()!).ToArray();
        foreach (var job in queue.Jobs.ToList())
        {
            queue.Update(job with { Status = GenerationJobStatus.Completed, DraftPath = "/drafts/x.json" });
        }

        Thread.Sleep(3); // distinct job/batch id millisecond timestamps
        var regen = Body(CreateSeries(controller, regenerate: true));

        Assert.True(regen.GetProperty("created").GetBoolean());
        Assert.Equal("Queued", regen.GetProperty("status").GetString());
        var episodes = regen.GetProperty("episodes").EnumerateArray().ToList();
        Assert.All(episodes, e => Assert.True(e.GetProperty("created").GetBoolean()));
        var newJobIds = episodes.Select(e => e.GetProperty("jobId").GetString()!).ToArray();
        Assert.Empty(firstJobIds.Intersect(newJobIds));
        Assert.Equal(6, queue.Jobs.Count);
        var persisted = batches.Get(regen.GetProperty("batchId").GetString()!)!;
        Assert.Equal(SeriesBatchStatus.Queued, persisted.Status);
        Assert.All(persisted.Episodes, e => Assert.False(e.Reused));
    }

    // ---- gates ----

    [Fact]
    public void CreateSeries_MissingCommunityToken_Returns400_SameAsMoviePath()
    {
        EnableGeneration();
        AngelFinRuntime.CommunityDraftClientFactory = () => null;
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Contains("required to generate filters", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_MissingOrReadOnlyToken_Returns400_PublishScopeRequired()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        AngelFinRuntime.PublishTokenResolver = () => null;
        var missing = CreateSeries(controller);
        Assert.Equal(400, StatusOf(missing));
        Assert.Contains("publish scope", Body(missing).GetProperty("error").GetString());

        AngelFinRuntime.PublishTokenResolver = () => new DeviceToken
        {
            Token = "read-only",
            Scope = TokenScope.Read
        };
        var readOnly = CreateSeries(controller);
        Assert.Equal(400, StatusOf(readOnly));
        Assert.Contains("publish scope", Body(readOnly).GetProperty("error").GetString());

        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_GenerationDisabled_Returns400_GateOrderMatchesMoviePath()
    {
        new GenerationConfigStore(_genDir).Save(new GenerationConfig { GenerationEnabled = false });
        // Later gate also failing: the disabled gate must fire first.
        AngelFinRuntime.CommunityDraftClientFactory = () => null;
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("generation is disabled", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_ConfigStoreUnavailable_Returns503()
    {
        var services = new ServiceCollection();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var controller = new AngelFinGenerationJobsController
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = CreateSeries(controller);

        Assert.Equal(503, StatusOf(result));
        Assert.Equal(
            "generation configuration store unavailable",
            Body(result).GetProperty("error").GetString());
    }

    [Fact]
    public void CreateSeries_EmptyCategoryScope_Returns400()
    {
        EnableGeneration(c => c.CategoryScope = new Dictionary<string, bool>
        {
            ["language"] = false,
            ["sexNudity"] = false,
            ["violence"] = false,
            ["substances"] = false,
            ["misc"] = false
        });
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal(
            "no generation categories enabled in category scope",
            Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_LibraryManagerUnavailable_Returns503()
    {
        EnableGeneration();
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), withLibraryManager: false);

        var result = CreateSeries(controller);

        Assert.Equal(503, StatusOf(result));
        Assert.Equal("library manager unavailable", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_BatchStoreUnavailable_Returns503()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, _) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager, withBatchStore: false);

        var result = CreateSeries(controller);

        Assert.Equal(503, StatusOf(result));
        Assert.Equal("series batch store unavailable", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    public void CreateSeries_SeriesWithoutValidTmdbId_Returns400(string? tmdb)
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        GenerationItemInfo info;
        if (tmdb is null)
        {
            info = new GenerationItemInfo(N(SeriesGuid), "Breaking Bad", 2008, "Series", null, null);
        }
        else
        {
            info = new GenerationItemInfo(
                N(SeriesGuid), "Breaking Bad", 2008, "Series", null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = tmdb });
        }

        var (controller, queue, batches) = NewController(
            provisioner: new FakeItemProvisioner(info), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal(
            "series has no TMDB id — Community publishing requires work.tmdbId",
            Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Theory]
    [InlineData("Movie")]
    [InlineData("Episode")]
    [InlineData("Video")]
    public void CreateSeries_NonSeriesItem_Returns400(string mediaType)
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var provisioner = new FakeItemProvisioner(new GenerationItemInfo(
            N(SeriesGuid), "Alien Contact", 2021, mediaType, 7_200_000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "1396" }));
        var (controller, queue, batches) = NewController(
            provisioner: provisioner, libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("seriesItemId must reference a Series item", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public void CreateSeries_UnknownSeries_Returns404()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: new FakeItemProvisioner(), libraryManager: manager);

        var result = CreateSeries(controller);

        Assert.Equal(404, StatusOf(result));
        Assert.Equal("series not found", Body(result).GetProperty("error").GetString());
        Assert.Empty(queue.Jobs);
        Assert.Empty(batches.Batches);
    }

    [Fact]
    public async Task CreateJob_JsonPost_BindsSeriesItemIdAndSeasons()
    {
        EnableGeneration();
        var (manager, _) = NewLibraryManager(SeriesItems());
        var (controller, queue, batches) = NewController(
            provisioner: SeriesProvisioner(), libraryManager: manager);

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            seriesItemId = N(SeriesGuid),
            seasons = new[] { 1 }
        });
        controller.ControllerContext.HttpContext.Request.ContentType = "application/json";
        controller.ControllerContext.HttpContext.Request.Body = new MemoryStream(payload);
        controller.ControllerContext.HttpContext.Request.ContentLength = payload.Length;

        var result = await controller.CreateJob();

        var body = Body(result);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("created").GetBoolean());
        Assert.Equal(2, body.GetProperty("episodes").EnumerateArray().Count());
        Assert.Equal(new[] { 1 }, batches.Batches.Single().SeasonScope!);
        Assert.Equal(2, queue.Jobs.Count);
    }

    // ---- stubs ----

    private sealed class NeverCalledDraftClient : ICommunityDraftClient
    {
        public Task<CommunityIngestResult> IngestDraftAsync(string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");

        public Task<CommunityFetchLatestResult> FetchLatestAsync(
            string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");

        public Task<CommunityPublishResult> PublishFilterAsync(string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");

        public Task<CommunityPublishResult> PublishRevisionAsync(
            string filterId, string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");

        public Task<CommunitySearchResult> SearchAsync(
            string? query, int page, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");

        public Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
            string filterId, string revisionId,
            IReadOnlyList<CommunityEvidenceUploadItem> items,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("series enqueue must not call Community");
    }

    private sealed class StubPipeline : IGenerationPipeline
    {
        public const string Fingerprint = "fp-series-wave1";

        public string ConfigurationFingerprint => Fingerprint;

        public IReadOnlyList<GenerationStageDescriptor> Stages => Array.Empty<GenerationStageDescriptor>();

        public Task<GenerationStageOutcome> ExecuteStageAsync(
            GenerationStageContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException("not exercised by controller tests");
    }
}