using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Scripted fake pipeline: each stage executes a caller-supplied behavior and
/// records what it was asked to run, so resume/skip/cancel behavior is
/// observable.
/// </summary>
public sealed class FakePipeline : IGenerationPipeline
{
    public FakePipeline(params string[] stageIds)
    {
        Stages = [.. stageIds.Select(id => new GenerationStageDescriptor(id, id))];
    }

    public List<string> ExecutedStageIds { get; } = [];
    public List<GenerationStageContext> ExecutedContexts { get; } = [];

    public string ConfigurationFingerprint { get; init; } = "fp1";

    public IReadOnlyList<GenerationStageDescriptor> Stages { get; init; }

    /// <summary>Behavior per stage id; a missing entry succeeds with no draft.</summary>
    public Dictionary<string, Func<GenerationStageContext, GenerationStageOutcome>> Behaviors { get; init; } = [];

    public Task<GenerationStageOutcome> ExecuteStageAsync(GenerationStageContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ExecutedStageIds.Add(context.Stage.StageId);
        ExecutedContexts.Add(context);
        return Task.FromResult(Behaviors.TryGetValue(context.Stage.StageId, out var behavior)
            ? behavior(context)
            : new GenerationStageOutcome(true));
    }
}

public sealed class GenerationRunnerTaskTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public GenerationRunnerTaskTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-runner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore(bool enabled = true)
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = enabled
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        GenerationConfigStore? store = null,
        Func<ICommunityDraftClient?>? communityClientFactory = null,
        IGenerationItemProvisioner? itemProvisioner = null,
        string? filterDataDirectory = null,
        SeriesGenerationBatchStore? seriesBatches = null,
        ILogger<GenerationRunnerTask>? logger = null) =>
        new(
            queue,
            pipeline,
            store ?? NewConfigStore(),
            _time,
            _registry,
            _dir,
            logger ?? NullLogger<GenerationRunnerTask>.Instance,
            communityClientFactory,
            itemProvisioner,
            filterDataDirectory,
            null,
            null,
            seriesBatches);

    private static Progress<double> NoProgress => new(_ => { });

    /// <summary>
    /// Synchronous <see cref="IProgress{T}"/> for assertions: <see cref="Progress{T}"/>
    /// posts every Report to the thread pool, so callbacks can be reordered or still
    /// queued when ExecuteAsync returns — that race made the stage-progress assertion
    /// intermittently observe only [0, 100].
    /// </summary>
    private sealed class SyncProgress : IProgress<double>
    {
        private readonly List<double> _values;

        public SyncProgress(List<double> values) => _values = values;

        public void Report(double value) => _values.Add(value);
    }

    private GenerationJob EnqueueOne(GenerationJobQueue queue, string itemId = "item1")
    {
        var (job, _) = queue.Enqueue(new GenerationJobRequest(itemId, "edition-a", ["language", "violence"]), "fp1");
        Assert.True(job is not null);
        return job!;
    }

    [Fact]
    public async Task RunsAllStages_RecordsDraft_AndReportsStageProgressThroughRegistry()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var pipeline = new FakePipeline("wordlist", "llm", "merge")
        {
            Behaviors =
            {
                ["merge"] = _ => new GenerationStageOutcome(true, Detail: "merged", DraftPath: "/drafts/draft.json")
            }
        };

        var reported = new List<double>();
        await NewRunner(queue, pipeline).ExecuteAsync(new SyncProgress(reported), CancellationToken.None);

        Assert.Equal(["wordlist", "llm", "merge"], pipeline.ExecutedStageIds);
        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json", finished.DraftPath);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));

        // Stage progress surfaced through the PLG-025 registry.
        var snapshot = _registry.TryGet(GenerationRunnerTask.TaskKey);
        Assert.NotNull(snapshot);
        Assert.Equal(100, snapshot!.Percent);
        Assert.Equal("Stage 3/3: completed", snapshot.Detail);
        Assert.Contains(reported, p => p is > 0 and < 100);
    }

    [Fact]
    public async Task CancelMidJob_PersistsStageState_RequeuesAndImportsNoDraft()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        using var cts = new CancellationTokenSource();
        var pipeline = new FakePipeline("wordlist", "llm", "merge")
        {
            Behaviors =
            {
                ["llm"] = _ =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException("user cancelled from Scheduled Tasks UI");
                }
            }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, pipeline).ExecuteAsync(NoProgress, cts.Token));

        var state = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Queued, state.Status); // resumable, not lost
        Assert.Null(state.DraftPath);                            // no partial draft imported
        Assert.Equal(["wordlist"], state.Stages.Select(s => s.StageId));
        Assert.Equal(GenerationStageStatus.Completed, state.Stages.Single().Status);
        Assert.Equal(PluginTaskState.Cancelled, _registry.TryGet(GenerationRunnerTask.TaskKey)!.State);
    }

    [Fact]
    public async Task RestartMidJob_ResumesFromPersistedStageState_SkipsCompletedStages()
    {
        // First "server lifetime": job cancelled during 'llm' after 'wordlist' completed.
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var job = EnqueueOne(queue);
        using var cts = new CancellationTokenSource();
        var firstPipeline = new FakePipeline("wordlist", "llm", "merge")
        {
            Behaviors =
            {
                ["llm"] = _ =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException();
                }
            }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, firstPipeline, store).ExecuteAsync(NoProgress, cts.Token));

        // Simulated restart: fresh queue + runner + pipeline from the same data dir.
        var restartedQueue = NewQueue(store);
        var secondPipeline = new FakePipeline("wordlist", "llm", "merge")
        {
            Behaviors =
            {
                ["merge"] = _ => new GenerationStageOutcome(true, Detail: "merged", DraftPath: "/drafts/draft.json")
            }
        };

        await NewRunner(restartedQueue, secondPipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        // Only the remaining stage ran; 'wordlist' was resumed from persisted state.
        Assert.Equal(["llm", "merge"], secondPipeline.ExecutedStageIds);
        var resumedContext = secondPipeline.ExecutedContexts.First(c => c.Stage.StageId == "merge");
        // 'wordlist' came from persisted state; 'llm' re-ran this attempt and
        // completed before 'merge'.
        Assert.Equal(new[] { "wordlist", "llm" }, resumedContext.CompletedStages.Keys);
        Assert.Equal(GenerationStageStatus.Completed, resumedContext.CompletedStages["wordlist"].Status);

        var finished = restartedQueue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json", finished.DraftPath);
        Assert.Equal(3, finished.Stages.Count);
    }

    [Fact]
    public async Task DuplicateSubmission_WhileQueued_RunsPipelineOnce()
    {
        var queue = NewQueue();
        var request = new GenerationJobRequest("item1", "edition-a", ["language", "violence"]);
        queue.Enqueue(request, "fp1");
        var (duplicate, created) = queue.Enqueue(request, "fp1");
        Assert.False(created);

        var pipeline = new FakePipeline("wordlist", "merge");
        await NewRunner(queue, pipeline).ExecuteAsync(NoProgress, CancellationToken.None);

        // One job in the queue, one pipeline execution, no duplicate work.
        Assert.Single(queue.Jobs);
        Assert.Equal(duplicate!.JobId, queue.Jobs.Single().JobId);
        Assert.Equal(["wordlist", "merge"], pipeline.ExecutedStageIds);
    }

    [Fact]
    public async Task StageFailure_MarksJobFailed_StopsBeforeLaterStages()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var pipeline = new FakePipeline("wordlist", "llm", "merge")
        {
            Behaviors =
            {
                ["llm"] = _ => new GenerationStageOutcome(false, Detail: "LLM endpoint unreachable")
            }
        };

        await NewRunner(queue, pipeline).ExecuteAsync(NoProgress, CancellationToken.None);

        var state = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Failed, state.Status);
        Assert.Equal(["wordlist", "llm"], pipeline.ExecutedStageIds);
        Assert.Null(state.DraftPath);
        Assert.Contains("LLM endpoint unreachable", _registry.TryGet(GenerationRunnerTask.TaskKey)!.Detail);
    }

    [Fact]
    public async Task NotConfiguredPipeline_FailsJobsWithClearMessage()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var pipeline = new NotConfiguredGenerationPipeline();

        await NewRunner(queue, pipeline).ExecuteAsync(NoProgress, CancellationToken.None);

        var state = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Failed, state.Status);
        Assert.Null(state.DraftPath);
        Assert.Contains("not implemented yet", _registry.TryGet(GenerationRunnerTask.TaskKey)!.Detail);
    }

    [Fact]
    public async Task CancelledJob_ReenqueueWhileResumable_Dedupes_AndResumesToCompletion()
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var request = new GenerationJobRequest("item1", null, ["language"]);
        queue.Enqueue(request, "fp1");
        using var cts = new CancellationTokenSource();
        var cancelPipeline = new FakePipeline("wordlist", "merge")
        {
            Behaviors =
            {
                ["merge"] = _ =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException();
                }
            }
        };
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, cancelPipeline, store).ExecuteAsync(NoProgress, cts.Token));

        // A cancelled job stays queued (resumable), so re-submission dedupes
        // instead of duplicating work.
        var (existing, created) = queue.Enqueue(request, "fp1");
        Assert.False(created);
        Assert.Equal(GenerationJobStatus.Queued, existing!.Status);

        var pipeline = new FakePipeline("wordlist", "merge")
        {
            Behaviors = { ["merge"] = _ => new GenerationStageOutcome(true, DraftPath: "/drafts/draft.json") }
        };
        await NewRunner(queue, pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Single(queue.Jobs);
        // 'wordlist' resumed from persisted state; only 'merge' ran.
        Assert.Equal(["merge"], pipeline.ExecutedStageIds);
        Assert.Equal(GenerationJobStatus.Completed, queue.Jobs.Single().Status);
    }

    // ---- series generation batch integration (series filters wave 1c) ----

    private const string SeriesDraftJson = """
        {"schemaVersion":1,"work":{"title":"Pilot","year":2008},
         "edition":{"runtimeMs":3480000},
         "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
        """;

    private static FakePipeline DraftPipeline() =>
        new("assemble")
        {
            Behaviors =
            {
                ["assemble"] = context =>
                {
                    Directory.CreateDirectory(context.WorkingDirectory);
                    var draftPath = Path.Combine(context.WorkingDirectory, "draft.json");
                    File.WriteAllText(draftPath, SeriesDraftJson);
                    return new GenerationStageOutcome(true, Detail: "draft", DraftPath: draftPath);
                }
            }
        };

    private static SeriesGenerationBatch Batch(
        string batchId,
        IEnumerable<SeriesBatchEpisode> episodes,
        SeriesBatchStatus status = SeriesBatchStatus.Queued,
        DateTimeOffset? updatedUtc = null) =>
        new(
            batchId,
            "series-1",
            "Breaking Bad",
            1396,
            2008,
            null,
            status,
            new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
            updatedUtc,
            episodes.ToList());

    private sealed class CapturingLogger : ILogger<GenerationRunnerTask>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    /// <summary>Draft client that fails loudly if publish is ever attempted.</summary>
    private sealed class NeverPublishDraftClient : ICommunityDraftClient
    {
        public int PublishCalls { get; private set; }

        public Task<CommunityIngestResult> IngestDraftAsync(string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("batch child jobs must not publish");

        public Task<CommunityFetchLatestResult> FetchLatestAsync(
            string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("batch child jobs must not publish");

        public Task<CommunityPublishResult> PublishFilterAsync(string jsonDocument, CancellationToken cancellationToken = default)
        {
            PublishCalls++;
            throw new NotSupportedException("batch child jobs must not publish");
        }

        public Task<CommunityPublishResult> PublishRevisionAsync(
            string filterId, string jsonDocument, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("batch child jobs must not publish");

        public Task<CommunitySearchResult> SearchAsync(
            string? query, int page, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("batch child jobs must not publish");

        public Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
            string filterId, string revisionId,
            IReadOnlyList<CommunityEvidenceUploadItem> items,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("batch child jobs must not publish");
    }

    [Fact]
    public async Task BatchChildJobCompletion_SkipsLocalDeployAndCommunityPublish_AndReconcilesBatchToCompleted()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var batchStore = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batchStore.Upsert(Batch(
            "sgb-11111111-20261218120000000",
            [new SeriesBatchEpisode("item1", 1, 1, "Pilot", job.JobId, Reused: false)])
            with { SeriesDraftPath = "series-drafts/sgb-11111111-20261218120000000/series-draft.json" });

        var filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(filterDir);
        var item = new GenerationItemInfo(
            "item1", "Pilot", 2008, "Episode", 3_480_000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "1396" });
        var client = new NeverPublishDraftClient();
        var logger = new CapturingLogger();

        await NewRunner(
                queue,
                DraftPipeline(),
                communityClientFactory: () => client,
                itemProvisioner: new FakeItemProvisioner(item),
                filterDataDirectory: filterDir,
                seriesBatches: batchStore,
                logger: logger)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);

        // Per-job deploy/publish/evidence deferred to Wave-2 batch assembly.
        Assert.Null(finished.LocalFilterId);
        Assert.Null(finished.LocalDeployError);
        Assert.Null(finished.CommunityFilterId);
        Assert.Null(finished.CommunityIngestError);
        Assert.Equal(0, client.PublishCalls);
        Assert.False(Directory.Exists(filterDir) && Directory.EnumerateFiles(filterDir).Any());
        Assert.Contains(logger.Messages, m => m.Contains("deferring deploy/publish to batch assembly"));
        Assert.Contains(
            logger.Messages,
            m => m.Contains("AngelFin series batch sgb-11111111-20261218120000000 status -> Completed"));

        // Batch reconciled to terminal Completed with UpdatedUtc stamped.
        var persisted = new SeriesGenerationBatchStore(_dir).Get("sgb-11111111-20261218120000000")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.NotNull(persisted.UpdatedUtc);
    }

    [Fact]
    public async Task BatchReconciliation_ReachesPartial_WhenOneChildCompletedAndOneFailed()
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var (job1, _) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language"]), "fp1");
        var (job2, _) = queue.Enqueue(new GenerationJobRequest("item2", "edition-a", ["language"]), "fp1");
        Assert.NotNull(job1);
        Assert.NotNull(job2);
        queue.Update(job2! with { Status = GenerationJobStatus.Failed, UpdatedUtc = _time.UtcNow });

        var batchStore = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batchStore.Upsert(Batch(
            "sgb-22222222-20261218120000000",
            [
                new SeriesBatchEpisode("item1", 1, 1, "Pilot", job1!.JobId, Reused: false),
                new SeriesBatchEpisode("item2", 1, 2, "Cat's in the Bag", job2.JobId, Reused: false)
            ]));

        await NewRunner(queue, DraftPipeline(), seriesBatches: batchStore)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Equal(GenerationJobStatus.Completed, queue.Jobs.Single(j => j.JobId == job1.JobId).Status);
        var persisted = batchStore.Get("sgb-22222222-20261218120000000")!;
        Assert.Equal(SeriesBatchStatus.Partial, persisted.Status);
        Assert.NotNull(persisted.UpdatedUtc);
    }

    [Fact]
    public async Task BatchReconciliation_ReachesFailed_WhenOnlyChildFails()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var batchStore = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        batchStore.Upsert(Batch(
            "sgb-33333333-20261218120000000",
            [new SeriesBatchEpisode("item1", 1, 1, "Pilot", job.JobId, Reused: false)]));

        var failingPipeline = new FakePipeline("wordlist", "assemble")
        {
            Behaviors =
            {
                ["wordlist"] = _ => new GenerationStageOutcome(false, Detail: "boom")
            }
        };

        await NewRunner(queue, failingPipeline, seriesBatches: batchStore)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Equal(GenerationJobStatus.Failed, queue.Jobs.Single().Status);
        var persisted = batchStore.Get("sgb-33333333-20261218120000000")!;
        Assert.Equal(SeriesBatchStatus.Failed, persisted.Status);
    }

    [Fact]
    public async Task NonBatchJob_WithBatchStoreWired_StillDeploysLocally_AndTerminalBatchesStayUntouched()
    {
        var queue = NewQueue();
        var job = EnqueueOne(queue);
        var batchStore = new SeriesGenerationBatchStore(_dir, _time, _ => { });
        var terminalUpdated = new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
        batchStore.Upsert(Batch(
            "sgb-44444444-20261218120000000",
            [new SeriesBatchEpisode("other-item", 1, 1, "Other", "gen-other", Reused: false)],
            status: SeriesBatchStatus.Completed,
            updatedUtc: terminalUpdated)
            with { SeriesDraftPath = "series-drafts/sgb-44444444-20261218120000000/series-draft.json" });

        var filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(filterDir);
        var item = new GenerationItemInfo(
            "item1", "Pilot", 2008, "Video", 3_480_000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "550" });

        await NewRunner(
                queue,
                DraftPipeline(),
                itemProvisioner: new FakeItemProvisioner(item),
                filterDataDirectory: filterDir,
                seriesBatches: batchStore)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.LocalFilterId);
        Assert.True(Directory.EnumerateFiles(filterDir).Any());

        // Terminal batches are never rewritten by reconciliation.
        var persisted = batchStore.Get("sgb-44444444-20261218120000000")!;
        Assert.Equal(SeriesBatchStatus.Completed, persisted.Status);
        Assert.Equal(terminalUpdated, persisted.UpdatedUtc);
    }
}
