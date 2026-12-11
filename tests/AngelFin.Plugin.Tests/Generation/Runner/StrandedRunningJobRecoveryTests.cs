using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Wraps a pipeline with an after-stage hook: fires after a stage SUCCEEDED
/// (its result is about to be checkpointed). Cancelling the run token there is
/// observed at the runner's stage-loop top BETWEEN stages — not inside a
/// stage — which is exactly where an unclean shutdown between stages strands
/// the job as Running with no re-queue.
/// </summary>
public sealed class AfterStagePipeline : IGenerationPipeline
{
    private readonly IGenerationPipeline _inner;

    public AfterStagePipeline(IGenerationPipeline inner) =>
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public Action<GenerationStageContext>? OnAfterStage { get; init; }

    public string ConfigurationFingerprint => _inner.ConfigurationFingerprint;

    public IReadOnlyList<GenerationStageDescriptor> Stages => _inner.Stages;

    public async Task<GenerationStageOutcome> ExecuteStageAsync(
        GenerationStageContext context, CancellationToken cancellationToken)
    {
        var outcome = await _inner.ExecuteStageAsync(context, cancellationToken).ConfigureAwait(false);
        OnAfterStage?.Invoke(context);
        return outcome;
    }
}

/// <summary>
/// PLG-106 follow-up regression tests (gates #45 / PLG-109 residual risk 1):
/// a job persisted as <see cref="GenerationJobStatus.Running"/> with no active
/// runner used to be stranded forever — DequeueNext only picked Queued jobs
/// and dedupe treated Running as existing, so it was never resumed and never
/// re-enqueued. Cancellation observed BETWEEN stages (the runner's stage-loop
/// top ThrowIfCancellationRequested) produced exactly that state, as does an
/// unclean Jellyfin process kill between stages.
///
/// The runner now re-queues stranded Running jobs at the start of every tick
/// (serialized task ⇒ no active runner can exist at that moment), so a fresh
/// queue+runner over the same data dir resumes them from the first incomplete
/// stage. Dedupe is unaffected: a Running job (stranded or actively executed)
/// is still matched by Enqueue.
/// </summary>
public sealed class StrandedRunningJobRecoveryTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public StrandedRunningJobRecoveryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-stranded-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore()
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig
        {
            ExternalInferenceConsent = true,
            GenerationEnabled = true
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(GenerationJobQueue queue, IGenerationPipeline pipeline, GenerationConfigStore? store = null) =>
        new(
            queue,
            pipeline,
            store ?? NewConfigStore(),
            _time,
            _registry,
            _dir,
            NullLogger<GenerationRunnerTask>.Instance);

    private static Progress<double> NoProgress { get; } = new(_ => { });

    private GenerationJob EnqueueOne(GenerationJobQueue queue, string itemId = "item1")
    {
        var (job, _) = queue.Enqueue(new GenerationJobRequest(itemId, "edition-a", ["language", "violence"]), "fp1");
        Assert.True(job is not null);
        return job!;
    }

    private static FakePipeline CompletingPipeline() => new("wordlist", "llm", "merge")
    {
        Behaviors =
        {
            ["merge"] = _ => new GenerationStageOutcome(true, Detail: "merged", DraftPath: "/drafts/draft.json")
        }
    };

    [Fact]
    public async Task PersistedRunningJobWithCheckpoint_FreshRunnerRecovers_AndCompletesFromFirstIncompleteStage()
    {
        var store = NewConfigStore();

        // First "server lifetime": the job was dequeued, stage 1 checkpointed,
        // and then the process died — jobs.json keeps status Running with the
        // checkpoint (no re-queue ever ran).
        var seedQueue = NewQueue(store);
        var job = EnqueueOne(seedQueue);
        seedQueue.Update(job with
        {
            Status = GenerationJobStatus.Running,
            Stages = [new GenerationStageState("wordlist", GenerationStageStatus.Completed, "wordlist done", _time.UtcNow)]
        });

        // Stranded state is really persisted: a brand-new queue instance over
        // the same data dir sees Running + the checkpoint.
        var persisted = NewQueue(store).Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Running, persisted.Status);
        Assert.Equal(["wordlist"], persisted.Stages.Select(s => s.StageId).ToArray());
        Assert.Equal(GenerationStageStatus.Completed, persisted.Stages.Single().Status);

        // Fresh lifetime: brand-new queue + runner over the same data dir —
        // the exact shape of a Jellyfin restart.
        var recoveredQueue = NewQueue(store);
        var pipeline = CompletingPipeline();
        await NewRunner(recoveredQueue, pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        // Resumed from the FIRST INCOMPLETE stage: 'wordlist' did not re-run.
        Assert.Equal(["llm", "merge"], pipeline.ExecutedStageIds);
        var mergeContext = pipeline.ExecutedContexts.Single(c => c.Stage.StageId == "merge");
        Assert.Equal(GenerationStageStatus.Completed, mergeContext.CompletedStages["wordlist"].Status);

        var finished = recoveredQueue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json", finished.DraftPath);
        Assert.Equal(3, finished.Stages.Count);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));
    }

    [Fact]
    public async Task CancelledBetweenStages_JobPersistedRunning_NextRunExecutesOnlyRemainingStages()
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var job = EnqueueOne(queue);
        using var cts = new CancellationTokenSource();
        var firstPipeline = new AfterStagePipeline(new FakePipeline("wordlist", "llm", "merge"))
        {
            // Cancel once stage 1 has succeeded — the runner checkpoints it,
            // then observes the cancellation at its stage-loop top BETWEEN
            // stages. No stage-level re-queue runs.
            OnAfterStage = _ => cts.Cancel()
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, firstPipeline, store).ExecuteAsync(NoProgress, cts.Token));

        // The gap's exact stranded state: persisted Running with the
        // checkpoint, no draft.
        var stranded = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Running, stranded.Status);
        Assert.Null(stranded.DraftPath);
        var stage = Assert.Single(stranded.Stages);
        Assert.Equal("wordlist", stage.StageId);
        Assert.Equal(GenerationStageStatus.Completed, stage.Status);

        // And it is really on disk: a fresh queue over the same dir sees it.
        Assert.Equal(GenerationJobStatus.Running, NewQueue(store).Jobs.Single(j => j.JobId == job.JobId).Status);

        // Next lifetime: fresh queue + runner over the same data dir recovers
        // the job and executes ONLY the remaining stages.
        var resumedPipeline = CompletingPipeline();
        await NewRunner(NewQueue(store), resumedPipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Equal(["llm", "merge"], resumedPipeline.ExecutedStageIds);
        var finished = NewQueue(store).Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json", finished.DraftPath);
        Assert.Equal(3, finished.Stages.Count);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));
    }

    [Fact]
    public async Task ResubmitWhileStrandedRunning_Dedupes_AndRunnerRecoversTheExistingJob()
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var request = new GenerationJobRequest("item1", "edition-a", ["language", "violence"]);
        var job = EnqueueOne(queue);
        queue.Update(job with
        {
            Status = GenerationJobStatus.Running,
            Stages = [new GenerationStageState("wordlist", GenerationStageStatus.Completed, "wordlist done", _time.UtcNow)]
        });

        // Re-submission of the identical request while the job is stranded as
        // Running still dedupes (no duplicate work is ever created).
        var (existing, created) = NewQueue(store).Enqueue(request, "fp1");
        Assert.False(created);
        Assert.Equal(job.JobId, existing!.JobId);
        Assert.Equal(GenerationJobStatus.Running, existing.Status);

        // The next runner tick recovers the same (single) job to completion.
        var pipeline = CompletingPipeline();
        await NewRunner(NewQueue(store), pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Single(NewQueue(store).Jobs);
        Assert.Equal(job.JobId, NewQueue(store).Jobs.Single().JobId);
        // Only the remaining stages ran; the recovered job completed.
        Assert.Equal(["llm", "merge"], pipeline.ExecutedStageIds);
        var finished = NewQueue(store).Jobs.Single();
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/drafts/draft.json", finished.DraftPath);
        Assert.Equal(3, finished.Stages.Count);
    }
}
