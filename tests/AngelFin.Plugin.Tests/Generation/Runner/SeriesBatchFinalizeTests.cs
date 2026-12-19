using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Runner series batch finalization (series filters wave 2): a terminal
/// Completed/Partial batch is assembled into ONE schemaVersion 3 series
/// document, deployed locally (when a filter data directory is configured),
/// published to the Community registry (new chain first, then revisions of
/// the same series chain), and every outcome is recorded on the batch record.
/// Failed batches get a terminal AssemblyError and are never retried.
/// </summary>
public sealed class SeriesBatchFinalizeTests : IDisposable
{
    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public SeriesBatchFinalizeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-series-finalize-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore()
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig { GenerationEnabled = true });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private static GenerationItemInfo SeriesItem(
        string itemId = "series-1",
        string title = "Breaking Bad",
        int? year = 2008,
        long? tmdb = 1396,
        string? imdb = "tt0903747")
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tmdb is long t)
        {
            ids["Tmdb"] = t.ToString(CultureInfo.InvariantCulture);
        }

        if (imdb is not null)
        {
            ids["Imdb"] = imdb;
        }

        return new GenerationItemInfo(itemId, title, year, "Series", null, ids);
    }

    private static SeriesGenerationBatch Batch(
        string batchId,
        IEnumerable<SeriesBatchEpisode> episodes,
        string seriesItemId = "series-1",
        string title = "Breaking Bad",
        long? tmdbId = 1396,
        int? year = 2008,
        SeriesBatchStatus status = SeriesBatchStatus.Queued,
        DateTimeOffset? createdUtc = null,
        DateTimeOffset? updatedUtc = null,
        string? seriesDraftPath = null,
        string? communityFilterId = null,
        string? communityIngestError = null)
    {
        return new SeriesGenerationBatch(
            batchId,
            seriesItemId,
            title,
            tmdbId,
            year,
            null,
            status,
            createdUtc ?? new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero),
            updatedUtc,
            episodes.ToList(),
            SeriesDraftPath: seriesDraftPath,
            CommunityFilterId: communityFilterId,
            CommunityIngestError: communityIngestError);
    }

    private static string EpisodeDraft(
        string title,
        long runtimeMs = 3_480_000,
        string action = "mute",
        string category = "language",
        int startMs = 1000,
        int endMs = 2000)
    {
        var doc = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["work"] = new Dictionary<string, object?> { ["title"] = title, ["year"] = 2008, ["mediaType"] = "Episode" },
            ["edition"] = new Dictionary<string, object?>
            {
                ["runtimeMs"] = runtimeMs,
                ["name"] = "theatrical",
                ["frameRate"] = 23.976,
                ["audioLanguage"] = "en"
            },
            ["coverage"] = new Dictionary<string, object?>
            {
                ["language"] = "complete",
                ["sexNudity"] = "notAnalyzed",
                ["violence"] = "notAnalyzed",
                ["substances"] = "notAnalyzed",
                ["misc"] = "notAnalyzed"
            },
            ["entries"] = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["startMs"] = startMs,
                    ["endMs"] = endMs,
                    ["recommendedAction"] = action,
                    ["category"] = category,
                    ["severity"] = 2,
                    ["label"] = "x",
                    ["provenance"] = new Dictionary<string, object?>
                    {
                        ["source"] = "wordlist",
                        ["confidence"] = 0.8,
                        ["reviewed"] = false
                    }
                }
            }
        };

        return JsonSerializer.Serialize(doc);
    }

    private static FakePipeline DraftPipeline(
        IReadOnlyDictionary<string, string> draftsByItemId,
        string? failItemId = null,
        IReadOnlyDictionary<string, string>? evidenceManifestByItemId = null)
    {
        return new FakePipeline("assemble")
        {
            Behaviors =
            {
                ["assemble"] = context =>
                {
                    if (failItemId is not null &&
                        string.Equals(context.Job.ItemId, failItemId, StringComparison.Ordinal))
                    {
                        return new GenerationStageOutcome(false, Detail: "boom");
                    }

                    Directory.CreateDirectory(context.WorkingDirectory);
                    var draftPath = Path.Combine(context.WorkingDirectory, "draft.json");
                    var json = draftsByItemId.TryGetValue(context.Job.ItemId, out var draft)
                        ? draft
                        : EpisodeDraft(context.Job.ItemId);
                    File.WriteAllText(draftPath, json);

                    if (evidenceManifestByItemId is not null &&
                        evidenceManifestByItemId.TryGetValue(context.Job.ItemId, out var manifest))
                    {
                        var framesDir = Path.Combine(context.WorkingDirectory, "evidence");
                        Directory.CreateDirectory(framesDir);
                        File.WriteAllBytes(Path.Combine(framesDir, "frame-0000.jpg"), EvidenceJpegBytes);
                        File.WriteAllText(Path.Combine(context.WorkingDirectory, "evidence.json"), manifest);
                    }

                    return new GenerationStageOutcome(true, Detail: "draft", DraftPath: draftPath);
                }
            }
        };
    }

    private static readonly byte[] EvidenceJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02];

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        SeriesGenerationBatchStore batches,
        string? filterDataDirectory,
        Func<ICommunityDraftClient?>? communityClientFactory = null,
        Func<DeviceToken?>? publishTokenResolver = null,
        IGenerationItemProvisioner? provisioner = null,
        ICommunityPublicationStore? publicationStore = null,
        ILogger<GenerationRunnerTask>? logger = null)
    {
        return new GenerationRunnerTask(
            queue,
            pipeline,
            NewConfigStore(),
            _time,
            _registry,
            _dir,
            logger ?? NullLogger<GenerationRunnerTask>.Instance,
            communityClientFactory,
            provisioner ?? new FakeItemProvisioner(SeriesItem()),
            filterDataDirectory,
            publishTokenResolver,
            publicationStore,
            batches);
    }

    private static GenerationJob EnqueueOne(GenerationJobQueue queue, string itemId)
    {
        var (job, _) = queue.Enqueue(new GenerationJobRequest(itemId, "edition-a", ["language", "violence"]), "fp1");
        Assert.NotNull(job);
        return job!;
    }

    private sealed class RecordingDraftClient : ICommunityDraftClient
    {
        public List<(string Kind, string? FilterId, string Json)> Calls { get; } = [];

        public CommunityPublishResult FilterResult { get; init; } =
            new("flt_remote_series", "rev-1", 1, "PENDING_REVIEW", "\"e1\"");

        public CommunityPublishResult RevisionResult { get; init; } =
            new("flt_remote_series", "rev-2", 2, "PENDING_REVIEW", "\"e2\"");

        public Exception? PublishException { get; init; }

        public List<(string FilterId, string RevisionId, IReadOnlyList<CommunityEvidenceUploadItem> Items)> EvidenceCalls
        {
            get;
        } = [];

        public Exception? EvidenceException { get; init; }

        public Task<CommunityPublishResult> PublishFilterAsync(
            string jsonDocument, CancellationToken cancellationToken = default)
        {
            Calls.Add(("filter", null, jsonDocument));
            if (PublishException is not null)
            {
                throw PublishException;
            }

            return Task.FromResult(FilterResult);
        }

        public Task<CommunityPublishResult> PublishRevisionAsync(
            string filterId, string jsonDocument, CancellationToken cancellationToken = default)
        {
            Calls.Add(("revision", filterId, jsonDocument));
            if (PublishException is not null)
            {
                throw PublishException;
            }

            return Task.FromResult(RevisionResult with { FilterId = filterId });
        }

        public Task<CommunityIngestResult> IngestDraftAsync(
            string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunityFetchLatestResult> FetchLatestAsync(
            string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunitySearchResult> SearchAsync(
            string? query, int page, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
            string filterId, string revisionId,
            IReadOnlyList<CommunityEvidenceUploadItem> items,
            CancellationToken cancellationToken = default)
        {
            EvidenceCalls.Add((filterId, revisionId, items.ToList()));
            if (EvidenceException is not null)
            {
                throw EvidenceException;
            }

            return Task.FromResult(new CommunityEvidenceUploadResult(items.Count));
        }
    }

    private sealed class CapturingLogger : ILogger<GenerationRunnerTask>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task CompletedBatch_Finalizes_AssemblesDeploysAndPublishesNewChain()
    {
        var queue = NewQueue();
        var job1 = EnqueueOne(queue, "ep1");
        var job2 = EnqueueOne(queue, "ep2");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-final",
            [
                new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job1.JobId, Reused: false),
                new SeriesBatchEpisode("ep2", 1, 2, "Cat's in the Bag", job2.JobId, Reused: false)
            ]));

        var drafts = new Dictionary<string, string>
        {
            ["ep1"] = EpisodeDraft("Pilot", 3_480_000, "mute", "language", 1000, 2000),
            ["ep2"] = EpisodeDraft("Cat's in the Bag", 3_600_000, "skip", "violence", 5000, 20000)
        };
        var client = new RecordingDraftClient();
        var publicationStore = new CommunityPublicationStore(Path.Combine(_dir, "publications"));
        var logger = new CapturingLogger();

        await NewRunner(
                queue,
                DraftPipeline(drafts),
                batches,
                _filterDir,
                communityClientFactory: () => client,
                publicationStore: publicationStore,
                logger: logger)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        // Per-job deploy/publish remain skipped for series batch child jobs.
        var finishedJob1 = queue.Jobs.Single(j => j.JobId == job1.JobId);
        var finishedJob2 = queue.Jobs.Single(j => j.JobId == job2.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finishedJob1.Status);
        Assert.Equal(GenerationJobStatus.Completed, finishedJob2.Status);
        Assert.Null(finishedJob1.LocalFilterId);
        Assert.Null(finishedJob1.LocalDeployError);
        Assert.Null(finishedJob1.CommunityFilterId);
        Assert.Null(finishedJob1.CommunityIngestError);
        Assert.Null(finishedJob2.LocalFilterId);
        Assert.Null(finishedJob2.CommunityFilterId);

        // Batch record carries assembly/deploy/publish identity.
        var persisted = new SeriesGenerationBatchStore(_dir).Get("sgb-final")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.Null(persisted.AssemblyError);
        var expectedDraftPath = Path.Combine(_dir, "series-drafts", "sgb-final", "series-draft.json");
        Assert.Equal(expectedDraftPath, persisted.SeriesDraftPath);
        Assert.True(File.Exists(expectedDraftPath));
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Equal("rev-1", persisted.CommunityRevisionId);
        Assert.Equal(1, persisted.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);
        // No evidence manifests written by the fake pipeline -> no evidence upload call.
        Assert.Null(persisted.CommunityEvidenceError);
        Assert.Empty(client.EvidenceCalls);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("evidence frame"));

        // Draft on disk is clean schema v3 series JSON.
        using (var raw = JsonDocument.Parse(File.ReadAllText(expectedDraftPath)))
        {
            var root = raw.RootElement;
            Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("series", root.GetProperty("work").GetProperty("mediaType").GetString());
            Assert.Equal("flt_breaking_bad_2008", root.GetProperty("filterId").GetString());
            Assert.Equal(2, root.GetProperty("episodes").GetArrayLength());
            Assert.False(root.TryGetProperty("edition", out _));
            Assert.False(root.TryGetProperty("entries", out _));
            Assert.False(root.TryGetProperty("coverage", out _));
        }

        // Local filter file written and loads through the directory scan.
        var filterPath = Path.Combine(_filterDir, "breaking-bad.json");
        Assert.True(File.Exists(filterPath));
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        var loaded = Assert.Single(loader.LoadFromDirectory().Loaded);
        Assert.Equal(3, loaded.Document.SchemaVersion);
        Assert.Equal("flt_breaking_bad_2008", loaded.Document.FilterId);
        Assert.Equal(2, loaded.Document.Episodes!.Count);
        Assert.Empty(loader.Validate(loaded.Document));

        // ONE new-chain publish whose document parses as v3 series with episodes[].
        var call = Assert.Single(client.Calls);
        Assert.Equal("filter", call.Kind);
        Assert.Null(call.FilterId);
        using (var published = JsonDocument.Parse(call.Json))
        {
            var root = published.RootElement;
            Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("series", root.GetProperty("work").GetProperty("mediaType").GetString());
            Assert.Equal("pending-ingest", root.GetProperty("filterId").GetString());
            Assert.Equal(2, root.GetProperty("episodes").GetArrayLength());
            Assert.Equal(1, root.GetProperty("episodes")[0].GetProperty("seasonNumber").GetInt32());
            Assert.Equal(1, root.GetProperty("episodes")[0].GetProperty("episodeNumber").GetInt32());
            Assert.Equal(2, root.GetProperty("episodes")[1].GetProperty("episodeNumber").GetInt32());
            Assert.False(root.TryGetProperty("edition", out _));
            Assert.False(root.TryGetProperty("entries", out _));
        }

        // Publication identity recorded locally.
        var publication = Assert.Single(publicationStore.All().ToList());
        Assert.Equal("flt_remote_series", publication.FilterId);
        Assert.Equal("rev-1", publication.RevisionId);
        Assert.Equal("PENDING_REVIEW", publication.Status);

        Assert.Contains(logger.Messages, m => m.Contains("assembled 2 episode(s)"));
    }

    [Fact]
    public async Task CompletedBatch_FinalizesAsRevision_WhenPriorBatchHasCommunityFilterId()
    {
        var batchStore = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        var priorCreated = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
        var priorUpdated = new DateTimeOffset(2026, 12, 17, 11, 0, 0, TimeSpan.Zero);
        batchStore.Upsert(Batch(
            "sgb-prior",
            [new SeriesBatchEpisode("ep-old", 1, 1, "Old", "job-old", Reused: false)],
            status: SeriesBatchStatus.Completed,
            createdUtc: priorCreated,
            updatedUtc: priorUpdated,
            seriesDraftPath: "series-drafts/sgb-prior/series-draft.json",
            communityFilterId: "flt_prior_chain"));

        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        batchStore.Upsert(Batch(
            "sgb-new",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)],
            createdUtc: new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)));

        var client = new RecordingDraftClient();
        await NewRunner(
                queue,
                DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
                batchStore,
                _filterDir,
                communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        // Revision targeting: PublishRevisionAsync(prior chain id, doc with
        // filterId overridden to the chain id), NOT PublishFilterAsync.
        var call = Assert.Single(client.Calls);
        Assert.Equal("revision", call.Kind);
        Assert.Equal("flt_prior_chain", call.FilterId);
        using (var published = JsonDocument.Parse(call.Json))
        {
            Assert.Equal("flt_prior_chain", published.RootElement.GetProperty("filterId").GetString());
            Assert.Equal(3, published.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("series", published.RootElement.GetProperty("work").GetProperty("mediaType").GetString());
        }

        var persisted = batchStore.Get("sgb-new")!;
        Assert.Equal("flt_prior_chain", persisted.CommunityFilterId);
        Assert.Equal("rev-2", persisted.CommunityRevisionId);
        Assert.Equal(2, persisted.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);

        // Prior (already finalized) batch is untouched.
        var prior = batchStore.Get("sgb-prior")!;
        Assert.Equal("flt_prior_chain", prior.CommunityFilterId);
        Assert.Equal(priorUpdated, prior.UpdatedUtc);
    }

    [Fact]
    public async Task ReFinalizedBatch_WithOnlyCommunityFilterId_PublishesRevisionToOwnChain()
    {
        // Recovery shape: a Completed batch whose draft/deploy/error fields
        // were cleared while CommunityFilterId was kept. IsFinalized must be
        // false, so the runner re-assembles from the completed child draft and
        // publishes a REVISION to the batch's OWN chain — NOT a new chain and
        // not another batch's chain.
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var draftDir = Path.Combine(_dir, "jobs", job.JobId);
        Directory.CreateDirectory(draftDir);
        var draftPath = Path.Combine(draftDir, "draft.json");
        File.WriteAllText(draftPath, EpisodeDraft("Pilot", 3_480_000, "mute", "language", 1000, 2000));
        queue.Update(job with
        {
            Status = GenerationJobStatus.Completed,
            DraftPath = draftPath,
            UpdatedUtc = _time.UtcNow
        });

        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-recover",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)],
            status: SeriesBatchStatus.Completed,
            communityFilterId: "flt_own_chain"));

        var client = new RecordingDraftClient();
        var runner = NewRunner(
            queue,
            DraftPipeline(new Dictionary<string, string>()),
            batches,
            _filterDir,
            communityClientFactory: () => client);

        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        // Revision targeting: the batch's OWN chain id, never PublishFilterAsync.
        var call = Assert.Single(client.Calls);
        Assert.Equal("revision", call.Kind);
        Assert.Equal("flt_own_chain", call.FilterId);
        using (var published = JsonDocument.Parse(call.Json))
        {
            Assert.Equal("flt_own_chain", published.RootElement.GetProperty("filterId").GetString());
            Assert.Equal(3, published.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("series", published.RootElement.GetProperty("work").GetProperty("mediaType").GetString());
        }

        var persisted = batches.Get("sgb-recover")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        var expectedDraftPath = Path.Combine(_dir, "series-drafts", "sgb-recover", "series-draft.json");
        Assert.Equal(expectedDraftPath, persisted.SeriesDraftPath);
        Assert.True(File.Exists(expectedDraftPath));
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Equal("flt_own_chain", persisted.CommunityFilterId);
        Assert.Equal("rev-2", persisted.CommunityRevisionId);
        Assert.Equal(2, persisted.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);
        Assert.Null(persisted.AssemblyError);

        // Now finalized again (SeriesDraftPath set): a second tick does not re-publish.
        _time.Advance(TimeSpan.FromHours(1));
        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task BatchWithOnlyCommunityIngestError_StaysFinalized_NoRetry()
    {
        // A failed publish records CommunityIngestError, which keeps the batch
        // terminal — the recovery shape only applies when that error is cleared.
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-ingest-err",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)],
            status: SeriesBatchStatus.Completed,
            communityIngestError: "RegistryClientException: registry returned 400 Bad Request"));
        var firstUpdated = batches.Get("sgb-ingest-err")!.UpdatedUtc;

        var client = new RecordingDraftClient();
        var runner = NewRunner(
            queue,
            DraftPipeline(new Dictionary<string, string>()),
            batches,
            _filterDir,
            communityClientFactory: () => client);

        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(1));
        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-ingest-err")!;
        Assert.Null(persisted.SeriesDraftPath);
        Assert.Null(persisted.CommunityFilterId);
        Assert.Null(persisted.LocalFilterId);
        Assert.Equal(
            "RegistryClientException: registry returned 400 Bad Request",
            persisted.CommunityIngestError);
        Assert.Equal(firstUpdated, persisted.UpdatedUtc);
        Assert.Empty(client.Calls);
        Assert.False(Directory.Exists(Path.Combine(_dir, "series-drafts", "sgb-ingest-err")));
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public async Task PartialBatch_FinalizesWithTheCompletedEpisode()
    {
        var queue = NewQueue();
        var job1 = EnqueueOne(queue, "ep1");
        var job2 = EnqueueOne(queue, "ep2");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-partial",
            [
                new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job1.JobId, Reused: false),
                new SeriesBatchEpisode("ep2", 1, 2, "Cat's in the Bag", job2.JobId, Reused: false)
            ]));

        var client = new RecordingDraftClient();
        await NewRunner(
                queue,
                DraftPipeline(
                    new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") },
                    failItemId: "ep2"),
                batches,
                _filterDir,
                communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        Assert.Equal(GenerationJobStatus.Completed, queue.Jobs.Single(j => j.JobId == job1.JobId).Status);
        Assert.Equal(GenerationJobStatus.Failed, queue.Jobs.Single(j => j.JobId == job2.JobId).Status);

        var persisted = batches.Get("sgb-partial")!;
        Assert.Equal(SeriesBatchStatus.Partial, persisted.Status);
        Assert.NotNull(persisted.SeriesDraftPath);
        Assert.True(File.Exists(persisted.SeriesDraftPath));
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Null(persisted.AssemblyError);

        using var raw = JsonDocument.Parse(File.ReadAllText(persisted.SeriesDraftPath!));
        Assert.Equal(1, raw.RootElement.GetProperty("episodes").GetArrayLength());
        Assert.Equal(1, raw.RootElement.GetProperty("episodes")[0].GetProperty("episodeNumber").GetInt32());

        var call = Assert.Single(client.Calls);
        Assert.Equal("filter", call.Kind);
        using var published = JsonDocument.Parse(call.Json);
        Assert.Equal(1, published.RootElement.GetProperty("episodes").GetArrayLength());
    }

    [Fact]
    public async Task FailedBatch_RecordsAssemblyError_AndSecondTickDoesNotRetry()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-failed",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var runner = NewRunner(
            queue,
            DraftPipeline(new Dictionary<string, string>(), failItemId: "ep1"),
            batches,
            _filterDir,
            communityClientFactory: () => new RecordingDraftClient());

        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-failed")!;
        Assert.Equal(SeriesBatchStatus.Failed, persisted.Status);
        Assert.Equal("no episode drafts completed", persisted.AssemblyError);
        Assert.Null(persisted.SeriesDraftPath);
        Assert.False(Directory.Exists(Path.Combine(_dir, "series-drafts", "sgb-failed")));
        var firstUpdated = persisted.UpdatedUtc;

        _time.Advance(TimeSpan.FromHours(1));
        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var afterSecondTick = batches.Get("sgb-failed")!;
        Assert.Equal("no episode drafts completed", afterSecondTick.AssemblyError);
        Assert.Equal(firstUpdated, afterSecondTick.UpdatedUtc);
    }

    [Fact]
    public async Task AssemblyFailure_NoTmdb_RecordsAssemblyError_AndSecondTickDoesNotRetry()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-no-tmdb",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)],
            tmdbId: null));

        var logger = new CapturingLogger();
        var client = new RecordingDraftClient();
        var runner = NewRunner(
            queue,
            DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
            batches,
            _filterDir,
            communityClientFactory: () => client,
            provisioner: new FakeItemProvisioner(SeriesItem(tmdb: null)),
            logger: logger);

        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-no-tmdb")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.Equal("series has no TMDB id — cannot assemble a series filter", persisted.AssemblyError);
        Assert.Null(persisted.SeriesDraftPath);
        Assert.Null(persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Null(persisted.CommunityFilterId);
        Assert.Empty(client.Calls);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
        Assert.Contains(logger.Messages, m => m.Contains("assembly failed"));
        var assemblyFailureLogs = logger.Messages.Count(m => m.Contains("assembly failed"));

        var firstUpdated = persisted.UpdatedUtc;
        _time.Advance(TimeSpan.FromHours(1));
        await runner.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var afterSecondTick = batches.Get("sgb-no-tmdb")!;
        Assert.Equal(firstUpdated, afterSecondTick.UpdatedUtc);
        Assert.Equal(assemblyFailureLogs, logger.Messages.Count(m => m.Contains("assembly failed")));
    }

    [Fact]
    public async Task DeployDisabled_NullFilterDataDirectory_StillPublishesToCommunity()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-no-deploy",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var client = new RecordingDraftClient();
        await NewRunner(
                queue,
                DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
                batches,
                filterDataDirectory: null,
                communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-no-deploy")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.NotNull(persisted.SeriesDraftPath);
        Assert.True(File.Exists(persisted.SeriesDraftPath));
        Assert.Null(persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Null(persisted.AssemblyError);
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Equal("rev-1", persisted.CommunityRevisionId);
        Assert.Null(persisted.CommunityIngestError);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task PublishGateBlocked_RecordsCommunityIngestError_LocalDeployStillRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-blocked",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var client = new RecordingDraftClient();
        await NewRunner(
                queue,
                DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
                batches,
                _filterDir,
                communityClientFactory: () => client,
                publishTokenResolver: () => new DeviceToken { Token = "t", Scope = TokenScope.Read })
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-blocked")!;
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.True(File.Exists(Path.Combine(_filterDir, "breaking-bad.json")));
        Assert.Null(persisted.CommunityFilterId);
        Assert.NotNull(persisted.CommunityIngestError);
        Assert.Contains("publish blocked (fail closed)", persisted.CommunityIngestError);
        Assert.Contains("no request was sent", persisted.CommunityIngestError);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ClientFactoryNull_RecordsNotConfiguredError_LocalDeployStillRecorded()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-no-client",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        await NewRunner(
                queue,
                DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
                batches,
                _filterDir,
                communityClientFactory: () => null)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-no-client")!;
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.True(File.Exists(Path.Combine(_filterDir, "breaking-bad.json")));
        Assert.Equal(
            "community registry not configured (URL/token missing) — series filter not published",
            persisted.CommunityIngestError);
        Assert.Null(persisted.CommunityFilterId);
    }

    [Fact]
    public async Task PublishFailure_RecordsTypedError_LocalDeployKept()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-publish-fail",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var client = new RecordingDraftClient
        {
            PublishException = new RegistryClientException("registry returned 400 Bad Request")
        };
        await NewRunner(
                queue,
                DraftPipeline(new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") }),
                batches,
                _filterDir,
                communityClientFactory: () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-publish-fail")!;
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.True(File.Exists(Path.Combine(_filterDir, "breaking-bad.json")));
        Assert.Null(persisted.CommunityFilterId);
        Assert.Equal("RegistryClientException: registry returned 400 Bad Request", persisted.CommunityIngestError);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task PendingReviewPublish_UploadsEvidenceTaggedWithEpisodeCoordinates_FromChildJobWorkdirs()
    {
        var queue = NewQueue();
        var job1 = EnqueueOne(queue, "ep1");
        var job2 = EnqueueOne(queue, "ep2");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-evidence",
            [
                new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job1.JobId, Reused: false),
                new SeriesBatchEpisode("ep2", 2, 3, "Bit by a Dead Bee", job2.JobId, Reused: false)
            ]));

        var drafts = new Dictionary<string, string>
        {
            ["ep1"] = EpisodeDraft("Pilot", 3_480_000, "mute", "language", 1000, 2000),
            ["ep2"] = EpisodeDraft("Bit by a Dead Bee", 3_600_000, "skip", "violence", 5000, 20000)
        };
        var evidence = new Dictionary<string, string>
        {
            ["ep1"] = """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"}]""",
            ["ep2"] = """[{"hitStartMs":420000,"type":"sexNudity","confidence":0.81,"file":"evidence/frame-0000.jpg"}]"""
        };
        var client = new RecordingDraftClient();
        var logger = new CapturingLogger();

        await NewRunner(
                queue,
                DraftPipeline(drafts, evidenceManifestByItemId: evidence),
                batches,
                _filterDir,
                communityClientFactory: () => client,
                logger: logger)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-evidence")!;
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Equal("rev-1", persisted.CommunityRevisionId);
        Assert.Equal(1, persisted.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);
        Assert.Null(persisted.CommunityEvidenceError);
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);

        var call = Assert.Single(client.EvidenceCalls);
        Assert.Equal("flt_remote_series", call.FilterId);
        Assert.Equal("rev-1", call.RevisionId);
        Assert.Equal(2, call.Items.Count);
        Assert.Equal(
            (1, 1, 300_000L, "violence"),
            (call.Items[0].SeasonNumber!.Value, call.Items[0].EpisodeNumber!.Value,
                call.Items[0].HitStartMs, call.Items[0].Type));
        Assert.Equal(
            (2, 3, 420_000L, "sexNudity"),
            (call.Items[1].SeasonNumber!.Value, call.Items[1].EpisodeNumber!.Value,
                call.Items[1].HitStartMs, call.Items[1].Type));
        Assert.Equal(Convert.ToBase64String(EvidenceJpegBytes), call.Items[0].ImageBase64);
        Assert.Contains(logger.Messages, m => m.Contains("uploaded 2 evidence frame(s) for series revision rev-1"));
    }

    [Fact]
    public async Task ApprovedStatus_SkipsEvidenceUpload_NoEvidenceError()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-approved",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var evidence = new Dictionary<string, string>
        {
            ["ep1"] = """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"}]"""
        };
        var client = new RecordingDraftClient
        {
            FilterResult = new CommunityPublishResult("flt_remote_series", "rev-1", 1, "APPROVED", "\"e1\"")
        };
        var logger = new CapturingLogger();

        await NewRunner(
                queue,
                DraftPipeline(
                    new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") },
                    evidenceManifestByItemId: evidence),
                batches,
                _filterDir,
                communityClientFactory: () => client,
                logger: logger)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-approved")!;
        Assert.Equal("APPROVED", persisted.CommunityStatus);
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Null(persisted.CommunityIngestError);
        Assert.Null(persisted.CommunityEvidenceError);
        Assert.Empty(client.EvidenceCalls);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("evidence frame"));
    }

    [Fact]
    public async Task EvidenceUploadFailure_RecordsCommunityEvidenceError_PublishFieldsStayIntact()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue, "ep1");
        var batches = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batches.Upsert(Batch(
            "sgb-evidence-fail",
            [new SeriesBatchEpisode("ep1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var evidence = new Dictionary<string, string>
        {
            ["ep1"] = """[{"hitStartMs":300000,"type":"violence","confidence":0.74,"file":"evidence/frame-0000.jpg"}]"""
        };
        var client = new RecordingDraftClient
        {
            EvidenceException = new RegistryClientException("registry returned 500 Internal Server Error")
        };
        var logger = new CapturingLogger();

        await NewRunner(
                queue,
                DraftPipeline(
                    new Dictionary<string, string> { ["ep1"] = EpisodeDraft("Pilot") },
                    evidenceManifestByItemId: evidence),
                batches,
                _filterDir,
                communityClientFactory: () => client,
                logger: logger)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var persisted = batches.Get("sgb-evidence-fail")!;
        // Evidence is best-effort: publication + deploy fields remain recorded.
        Assert.Equal("flt_breaking_bad_2008", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Equal("flt_remote_series", persisted.CommunityFilterId);
        Assert.Equal("rev-1", persisted.CommunityRevisionId);
        Assert.Equal(1, persisted.CommunityRevision);
        Assert.Equal("PENDING_REVIEW", persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);
        Assert.NotNull(persisted.CommunityEvidenceError);
        Assert.Contains("RegistryClientException", persisted.CommunityEvidenceError);
        Assert.Contains("500", persisted.CommunityEvidenceError);
        Assert.Single(client.EvidenceCalls);
        Assert.Contains(logger.Messages, m => m.Contains("evidence frame upload failed"));
    }
}
