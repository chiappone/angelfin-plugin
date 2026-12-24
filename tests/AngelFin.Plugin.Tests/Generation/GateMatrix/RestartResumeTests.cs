using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Runner;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>
/// PLG-109 matrix row 3 (code-level half): a Jellyfin restart mid-job resumes
/// from the persisted stage state and completes with correct results. Driven
/// through the REAL GenerationRunnerTask + GenerationJobQueue over a temp
/// data dir with the real GenerationPipeline; "restart" = fresh queue/runner/
/// pipeline instances over the same persisted jobs.json (exactly what a
/// service restart does). The live-host restart (real Jellyfin process)
/// stays pending — see docs/GATE-REVIEW-GENERATION.md.
///
/// FINDING from the original review — cancellation observed BETWEEN stages
/// (the runner's stage-loop-top ThrowIfCancellationRequested) used to leave
/// the job persisted as Running and stranded forever. FIXED (PLG-106
/// follow-up): the runner now re-queues stranded Running jobs at tick start;
/// regression coverage lives in
/// Generation/Runner/StrandedRunningJobRecoveryTests.
/// </summary>
public sealed class RestartResumeTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (30_000, 31_000, "Clean line here"));

    [Fact]
    public async Task RestartMidJob_ResumesFromFirstIncompleteStage_AndCompletes()
    {
        // ---- first "server lifetime": the runner is cancelled while stage 2
        //      (wordlist-classify) is in flight — the stage throws
        //      OperationCanceledException, stage 1 stays checkpointed and the
        //      job is re-queued for resume ----------------------------------
        var acquireCalls = 0;
        using var cts = new CancellationTokenSource();

        var store = NewConfigStore();
        var queue = NewQueue(store);
        var firstPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt, _ => Interlocked.Increment(ref acquireCalls)),
            new FakeItemProvisioner(MovieItem()),
            store,
            Dir))
        {
            OnBeforeStage = ctx =>
            {
                if (ctx.Stage.StageId == "wordlist-classify")
                {
                    cts.Cancel();
                    throw new OperationCanceledException("cancelled", cts.Token);
                }

                return Task.CompletedTask;
            }
        };
        var job = Enqueue(queue, firstPipeline);
        var firstRunner = NewRunner(queue, firstPipeline, store);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => firstRunner.ExecuteAsync(NoProgress, cts.Token));

        var interrupted = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Queued, interrupted.Status);
        Assert.Null(interrupted.DraftPath);
        var stage = Assert.Single(interrupted.Stages);
        Assert.Equal("acquire-subtitles", stage.StageId);
        Assert.Equal(GenerationStageStatus.Completed, stage.Status);

        // ---- simulated restart: brand-new instances over the same data dir -
        var restartedQueue = NewQueue(NewConfigStore());
        var restartedPipeline = new RecordingPipeline(NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt, _ => Interlocked.Increment(ref acquireCalls)),
            new FakeItemProvisioner(MovieItem()),
            NewConfigStore(),
            Dir));
        await NewRunner(restartedQueue, restartedPipeline, NewConfigStore())
            .ExecuteAsync(NoProgress, CancellationToken.None);

        // Resumed from the FIRST INCOMPLETE stage (stage 2), not stage 1:
        // acquisition never ran again.
        Assert.DoesNotContain("acquire-subtitles", restartedPipeline.ExecutedStageIds);
        Assert.Equal(
            ["wordlist-classify", "llm-classify", "vision-confirm", "vision-sweep", "merge-scenes", "assemble-draft"],
            restartedPipeline.ExecutedStageIds);
        Assert.Equal(1, acquireCalls); // once across both server lifetimes

        var finished = restartedQueue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);
        Assert.True(File.Exists(finished.DraftPath), "draft file must exist after resume");
        Assert.Equal(7, finished.Stages.Count);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));

        // Stage 1 state survived the restart untouched (same persisted detail).
        // The detail must state source, track, cue count and rejection outcome.
        var acquireDetail = finished.Stages.Single(s => s.StageId == "acquire-subtitles").Detail!;
        Assert.Contains("Acquired 2 cue(s) via embedded, track 0", acquireDetail);
        Assert.Contains("checks not passed", acquireDetail);
        Assert.Contains("rejected tracks: none", acquireDetail);
    }
}
