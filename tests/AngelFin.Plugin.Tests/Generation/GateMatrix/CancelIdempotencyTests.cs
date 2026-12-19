using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Runner;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>
/// PLG-109 matrix row 4: cancelling mid-job (OperationCanceledException from
/// a stage) never imports or records a draft, stage state stays persisted,
/// and a subsequent run completes correctly from the checkpoint (spec §6.1).
/// </summary>
public sealed class CancelIdempotencyTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (30_000, 31_000, "Clean line here"));

    [Fact]
    public async Task StageThrowsOperationCanceled_WhileCallerNotCancelled_MarksJobFailed()
    {
        // Mirrors the 2026-12-19 incident: a stage aborts internally (HTTP
        // timeout → OperationCanceledException) while the runner's own token
        // is NOT cancelled. That must fail the job, not re-queue it forever.
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var pipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            store,
            Dir))
        {
            OnBeforeStage = _ => throw new OperationCanceledException("internal timeout"),
        };
        var job = Enqueue(queue, pipeline);

        await NewRunner(queue, pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        var failed = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Failed, failed.Status);
        Assert.Null(failed.DraftPath);
    }

    [Fact]
    public async Task CancelFromStageMidRun_NoDraftRecorded_AndNextRunCompletes()
    {
        // Cancel from INSIDE the acquisition stage — the stage itself throws
        // OperationCanceledException (e.g. user cancels the scheduled task).
        using var cts = new CancellationTokenSource();
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var firstPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt, _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException("cancelled", cts.Token);
            }),
            new FakeItemProvisioner(MovieItem()),
            store,
            Dir));
        var job = Enqueue(queue, firstPipeline);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, firstPipeline, store).ExecuteAsync(NoProgress, cts.Token));

        var interrupted = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Queued, interrupted.Status); // resumable, not lost
        Assert.Null(interrupted.DraftPath);                           // no partial draft imported
        Assert.Empty(interrupted.Stages);                             // stage 1 never completed

        // ---- subsequent run completes cleanly from the checkpoint ----------
        var secondQueue = NewQueue(NewConfigStore());
        var secondPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            NewConfigStore(),
            Dir));
        await NewRunner(secondQueue, secondPipeline, NewConfigStore())
            .ExecuteAsync(NoProgress, CancellationToken.None);

        var finished = secondQueue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);
        Assert.True(File.Exists(finished.DraftPath), "draft must exist after the retry run");
        Assert.Equal(7, finished.Stages.Count);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));
    }

    [Fact]
    public async Task CancelAfterCompletedStages_StateStaysPersisted_AndResumeCompletes()
    {
        // Cancel from inside vision-confirm: stages 1–3 already completed and
        // checkpointed when the cancellation hits.
        using var cts = new CancellationTokenSource();
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var firstPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            store,
            Dir))
        {
            OnBeforeStage = ctx =>
            {
                if (ctx.Stage.StageId == "vision-confirm")
                {
                    cts.Cancel();
                    throw new OperationCanceledException("cancelled", cts.Token);
                }

                return Task.CompletedTask;
            }
        };
        var job = Enqueue(queue, firstPipeline);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NewRunner(queue, firstPipeline, store).ExecuteAsync(NoProgress, cts.Token));

        var interrupted = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Queued, interrupted.Status);
        Assert.Null(interrupted.DraftPath);
        Assert.Equal(
            ["acquire-subtitles", "wordlist-classify", "llm-classify"],
            interrupted.Stages.Select(s => s.StageId).ToArray());
        Assert.All(interrupted.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));

        // Stage state is PERSISTED, not just in-memory: a fresh queue over the
        // same data dir (what a restart does) sees the identical checkpoint.
        var persisted = NewQueue(NewConfigStore()).Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(
            ["acquire-subtitles", "wordlist-classify", "llm-classify"],
            persisted.Stages.Select(s => s.StageId).ToArray());
        Assert.Equal(GenerationJobStatus.Queued, persisted.Status);

        // ---- resume: only the remaining stages run, job completes ----------
        var resumedPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            NewConfigStore(),
            Dir));
        await NewRunner(NewQueue(NewConfigStore()), resumedPipeline, NewConfigStore())
            .ExecuteAsync(NoProgress, CancellationToken.None);

        Assert.Equal(
            ["vision-confirm", "vision-sweep", "merge-scenes", "assemble-draft"],
            resumedPipeline.ExecutedStageIds);

        var finished = NewQueue(NewConfigStore()).Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);
        Assert.True(File.Exists(finished.DraftPath));
    }
}
