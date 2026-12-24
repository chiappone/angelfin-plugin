using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Review 3: LLM outage fails the stage (no draft/publish, resume at stage),
/// language coverage requires full LLM evidence when LLM is configured, and
/// dedupe keeps higher severity with safe union timing.
/// </summary>
public sealed class Review3PipelineTests : GateMatrixHarness
{
    private static string Stamp(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static string FullMovieSrt(long runtimeMs, int cueCount = 12)
    {
        var endMs = (long)(runtimeMs * 0.96);
        const string text =
            "The quick brown fox jumps over the lazy dog while we are going to the old house tonight";
        return string.Join("\n\n", Enumerable.Range(0, cueCount).Select(i =>
        {
            var start = 1000 + (long)((double)i / cueCount * (endMs - 4000));
            return $"{i + 1}\n{Stamp(start)} --> {Stamp(start + 3000)}\n{text}";
        })) + "\n";
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static HttpResponseMessage Reply(string content)
    {
        var envelope = "{\"choices\":[{\"message\":{\"content\":"
            + JsonSerializer.Serialize(content) + "}}]}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage ServerError() => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent("down", Encoding.UTF8, "text/plain")
    };

    private GenerationConfigStore NewLlmConfigStore(bool visionConfirm = false, bool visionSweep = false)
    {
        var store = new GenerationConfigStore(Dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://llm.test/v1",
            LlmModel = "test-model",
            VisionConfirmEnabled = visionConfirm,
            VisionSweepEnabled = visionSweep
        });
        return store;
    }

    private GenerationPipeline NewPipeline(
        GenerationConfigStore store, ISubtitleAcquisitionService subtitles,
        HttpMessageHandler handler, long runtimeMs = 600_000)
    {
        var llm = new LlmChatClient(new HttpClient(handler));
        var trickplay = new TrickplaySheetReader();
        return new GenerationPipeline(
            subtitles,
            new FakeItemProvisioner(MovieItem(runtimeMs: runtimeMs)),
            trickplay,
            new SceneMergeService(),
            llm,
            new VisionConfirmService(trickplay, llm),
            new VisionSweepService(trickplay, llm),
            store,
            Dir,
            NullLogger<GenerationPipeline>.Instance);
    }

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue, IGenerationPipeline pipeline, GenerationConfigStore store,
        Action onPublishAttempt)
    {
        return new GenerationRunnerTask(
            queue,
            pipeline,
            store,
            Time,
            Registry,
            Dir,
            NullLogger<GenerationRunnerTask>.Instance,
            communityClientFactory: () =>
            {
                onPublishAttempt();
                return null;
            },
            itemProvisioner: new FakeItemProvisioner(MovieItem()),
            filterDataDirectory: null);
    }

    [Fact]
    public async Task LlmOutage_FailsStage_NoDraftNoPublishNoLlmJson_AndResumeRunsFromLlmStage()
    {
        var store = NewLlmConfigStore();
        var subtitles = new FakeSubtitleAcquisition(FullMovieSrt(600_000));
        var queue = NewQueue(store);
        var failingPipeline = NewPipeline(store, subtitles, new Handler(_ => ServerError()));
        var job = Enqueue(queue, failingPipeline);
        var publishAttempted = false;

        await NewRunner(queue, failingPipeline, store, () => publishAttempted = true)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        var failed = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Failed, failed.Status);
        Assert.Null(failed.DraftPath);
        Assert.False(publishAttempted, "an LLM outage must never publish or create a revision");

        var llmStage = failed.Stages.Single(s => s.StageId == "llm-classify");
        Assert.Equal(GenerationStageStatus.Cancelled, llmStage.Status);
        Assert.Contains("chunk", llmStage.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("succeeded", llmStage.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", llmStage.Detail, StringComparison.OrdinalIgnoreCase);

        var workDir = Path.Combine(Dir, "jobs", job.JobId);
        Assert.False(File.Exists(Path.Combine(workDir, "llm.json")));
        Assert.False(File.Exists(Path.Combine(workDir, "draft.json")));

        // Resume from the persisted completed stages: acquire+wordlist are not
        // re-run; the failing llm-classify stage is re-attempted.
        queue.Update(failed with
        {
            Status = GenerationJobStatus.Queued,
            DraftPath = null,
            Stages = failed.Stages.Where(s => s.Status == GenerationStageStatus.Completed).ToList()
        });
        var goodPipeline = NewPipeline(store, subtitles, new Handler(_ => Reply("[]")));
        await NewRunner(queue, goodPipeline, store, () => publishAttempted = true)
            .ExecuteAsync(NoProgress, CancellationToken.None);

        var completed = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, completed.Status);
        Assert.NotNull(completed.DraftPath);
        Assert.True(File.Exists(completed.DraftPath!));
        Assert.True(File.Exists(Path.Combine(workDir, "llm.json")));
        Assert.Equal(1, subtitles.CallCount); // acquisition was not re-run on resume
    }

    [Fact]
    public async Task LlmRetryCancelledByRunnerToken_RequeuesJobInsteadOfFailingOrLooping()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var store = NewLlmConfigStore();
        var subtitles = new FakeSubtitleAcquisition(FullMovieSrt(600_000));
        var queue = NewQueue(store);
        var pipeline = NewPipeline(store, subtitles, handler);
        var job = Enqueue(queue, pipeline);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewRunner(queue, pipeline, store, () => { })
                .ExecuteAsync(NoProgress, cts.Token));

        var requeued = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Queued, requeued.Status);
        Assert.Null(requeued.DraftPath);
        Assert.Contains(requeued.Stages, s => s.StageId == "acquire-subtitles" && s.Status == GenerationStageStatus.Completed);
        Assert.Contains(requeued.Stages, s => s.StageId == "wordlist-classify" && s.Status == GenerationStageStatus.Completed);
        Assert.DoesNotContain(requeued.Stages, s => s.StageId == "llm-classify" && s.Status == GenerationStageStatus.Completed);
    }

    private const string PassingSubtitleAnalysis =
        """{"source":"embedded","language":"en","cueCount":12,"dialogueWordCount":200,"firstCueMs":1000,"lastCueMs":527000,"runtimeRatio":0.878,"checksPassed":true}""";

    private async Task<FilterDocument> RunAssembleAsync(
        string jobId,
        GenerationConfigStore store,
        string? subtitleAnalysisJson,
        string? llmStageJson,
        IReadOnlyList<string> categories)
    {
        var workDir = Path.Combine(Dir, jobId);
        Directory.CreateDirectory(workDir);
        if (subtitleAnalysisJson is not null)
        {
            File.WriteAllText(Path.Combine(workDir, "subtitle-analysis.json"), subtitleAnalysisJson);
        }

        File.WriteAllText(Path.Combine(workDir, "cues.json"),
            JsonSerializer.Serialize(new[] { new SubtitleCue(1, 1000, 2000, "What the hell") }, GateMatrixJson.CamelCase));
        File.WriteAllText(Path.Combine(workDir, "merged.json"), "[]");
        if (llmStageJson is not null)
        {
            File.WriteAllText(Path.Combine(workDir, "llm-stage.json"), llmStageJson);
        }

        var job = new GenerationJob(
            jobId, "item1", null, categories, "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)), new Handler(_ => Reply("[]")));
        var stage = pipeline.Stages.Single(s => s.StageId == "assemble-draft");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage,
                new Dictionary<string, GenerationStageState>(), workDir),
            CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Detail);
        return JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(outcome.DraftPath!))!;
    }

    private static string LlmEvidenceJson(
        GenerationConfig config, bool ran, int total, int succeeded, int failed, int unparseable,
        string? fingerprint = null, string? model = null) =>
        JsonSerializer.Serialize(new LlmStageEvidence(
            ran, total, succeeded, failed, unparseable, 0,
            model ?? config.LlmModel, config.LlmProvider, config.LlmEndpointUrl,
            fingerprint ?? GenerationPipeline.LlmConfigFingerprint(config)), GateMatrixJson.CamelCase);

    [Fact]
    public async Task LanguageCoverage_IsPartial_WhenLlmConfiguredButEvidenceMissing()
    {
        var store = NewLlmConfigStore();
        var doc = await RunAssembleAsync(
            "job-cov-missing", store, PassingSubtitleAnalysis, llmStageJson: null,
            ["language", "violence"]);

        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.False(doc.Meta!.Method!.Llm);
        Assert.Equal("notAnalyzed", doc.Coverage.Violence);
    }

    [Fact]
    public async Task LanguageCoverage_IsPartial_WhenLlmEvidenceIsFromAnotherConfiguration()
    {
        var store = NewLlmConfigStore();
        var config = store.Get();
        var oldConfig = new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://old-llm.test/v1",
            LlmModel = "old-model"
        };
        var evidence = LlmEvidenceJson(oldConfig, ran: true, total: 1, succeeded: 1, failed: 0, unparseable: 0);

        var doc = await RunAssembleAsync(
            "job-cov-other-config", store, PassingSubtitleAnalysis, evidence,
            ["language", "violence"]);

        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.False(doc.Meta!.Method!.Llm);
    }

    [Theory]
    [InlineData(2, 1, 1, 0)] // one chunk failed
    [InlineData(2, 1, 0, 1)] // one chunk unparseable
    public async Task LanguageCoverage_IsPartial_WhenLlmDidNotFullySucceed(
        int total, int succeeded, int failed, int unparseable)
    {
        var store = NewLlmConfigStore();
        var config = store.Get();
        var evidence = LlmEvidenceJson(config, ran: true, total, succeeded, failed, unparseable);

        var doc = await RunAssembleAsync(
            $"job-cov-incomplete-{failed}-{unparseable}", store, PassingSubtitleAnalysis, evidence,
            ["language", "violence"]);

        Assert.Equal("partial", doc.Coverage!.Language);
    }

    [Fact]
    public async Task LanguageCoverage_IsComplete_WhenLlmConfiguredAndFullySucceeded()
    {
        var store = NewLlmConfigStore();
        var config = store.Get();
        var evidence = LlmEvidenceJson(config, ran: true, total: 2, succeeded: 2, failed: 0, unparseable: 0);

        var doc = await RunAssembleAsync(
            "job-cov-complete-llm", store, PassingSubtitleAnalysis, evidence,
            ["language", "violence"]);

        Assert.Equal("complete", doc.Coverage!.Language);
        Assert.True(doc.Meta!.Method!.Llm);
    }

    [Fact]
    public async Task LanguageCoverage_StaysComplete_ForDeliberateWordListOnlyPath()
    {
        var store = NewConfigStore(); // no LLM configured
        var doc = await RunAssembleAsync(
            "job-cov-wordlist-only", store, PassingSubtitleAnalysis, llmStageJson: null,
            ["language", "violence"]);

        // Before this work the word-list-only path declared language complete;
        // with the subtitle gate passed it stays complete.
        Assert.Equal("complete", doc.Coverage!.Language);
        Assert.False(doc.Meta!.Method!.Llm);
    }

    private static FilterEntry LanguageMute(
        long startMs, long endMs, int severity, string source, string label) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = "mute",
        Category = "language",
        Subcategory = "profanity",
        Severity = severity,
        Label = label,
        Provenance = new ProvenanceInfo { Source = source, Reviewed = false }
    };

    [Fact]
    public void Dedupe_LlmHigherSeverity_KeepsUnionSpan()
    {
        var wordlist = LanguageMute(880, 2120, 2, "wordlist", "cue");
        var llm = LanguageMute(1000, 2000, 4, "llm", "[REVIEW] cue");

        var merged = GenerationPipeline.DedupeLanguageEntries([wordlist, llm]);

        var entry = Assert.Single(merged);
        Assert.Equal(4, entry.Severity);
        Assert.Equal(880, entry.StartMs);
        Assert.Equal(2120, entry.EndMs);
    }

    [Fact]
    public void Dedupe_LlmExtendsSlightly_UsesUnionSpan()
    {
        var wordlist = LanguageMute(1000, 2000, 2, "wordlist", "cue");
        var llm = LanguageMute(900, 2100, 4, "llm", "[REVIEW] cue");

        var entry = Assert.Single(GenerationPipeline.DedupeLanguageEntries([wordlist, llm]));

        Assert.Equal(4, entry.Severity);
        Assert.Equal(900, entry.StartMs);
        Assert.Equal(2100, entry.EndMs);
    }

    [Fact]
    public void Dedupe_UnionExceeds1_5x_KeepsBothEntriesUnchanged()
    {
        var wordlist = LanguageMute(1000, 2000, 2, "wordlist", "cue");
        var llm = LanguageMute(0, 10_000, 5, "llm", "[REVIEW] long cue");

        var merged = GenerationPipeline.DedupeLanguageEntries([wordlist, llm]);

        Assert.Equal(2, merged.Count);
        Assert.Equal((1000L, 2000L, 2), (merged[0].StartMs, merged[0].EndMs, merged[0].Severity));
        Assert.Equal((0L, 10_000L, 5), (merged[1].StartMs, merged[1].EndMs, merged[1].Severity));
    }

    [Fact]
    public void Dedupe_OneLongLlmEntryOverlappingSeveralCues_KeepsAllWhenUnionTooLarge()
    {
        var first = LanguageMute(1000, 2000, 2, "wordlist", "first");
        var second = LanguageMute(5000, 6000, 2, "wordlist", "second");
        var llm = LanguageMute(0, 10_000, 5, "llm", "[REVIEW] spans both");

        var merged = GenerationPipeline.DedupeLanguageEntries([first, second, llm]);

        Assert.Equal(3, merged.Count);
        Assert.Equal((1000L, 2000L, 2), (merged[0].StartMs, merged[0].EndMs, merged[0].Severity));
        Assert.Equal((5000L, 6000L, 2), (merged[1].StartMs, merged[1].EndMs, merged[1].Severity));
        Assert.Equal((0L, 10_000L, 5), (merged[2].StartMs, merged[2].EndMs, merged[2].Severity));
    }

    [Fact]
    public void Dedupe_UnionAtMost1_5x_MergesAndDropsCoveredLlm()
    {
        var wordlist = LanguageMute(1000, 2000, 2, "wordlist", "cue"); // 1000 ms
        var llm = LanguageMute(1500, 2500, 4, "llm", "[REVIEW] cue");   // union = 1500 ms = 1.5x

        var entry = Assert.Single(GenerationPipeline.DedupeLanguageEntries([wordlist, llm]));

        Assert.Equal(4, entry.Severity);
        Assert.Equal(1000, entry.StartMs);
        Assert.Equal(2500, entry.EndMs);
    }

    private static bool IsLanguageMuteForTest(FilterEntry entry) =>
        string.Equals(entry.Category, "language", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Dedupe_PreservesEveryMutedMillisecondAndMaxSeverity_PropertyStyle()
    {
        var random = new Random(20261224);
        for (var caseIndex = 0; caseIndex < 300; caseIndex++)
        {
            var entries = new List<FilterEntry>();
            var wordlistCount = random.Next(0, 5);
            for (var i = 0; i < wordlistCount; i++)
            {
                var start = random.Next(0, 40);
                var duration = random.Next(2, 16);
                entries.Add(LanguageMute(start, start + duration, random.Next(1, 6), "wordlist", $"w{i}"));
            }

            var llmCount = random.Next(0, 4);
            for (var i = 0; i < llmCount; i++)
            {
                var start = random.Next(0, 40);
                var duration = random.Next(2, 21);
                entries.Add(LanguageMute(start, start + duration, random.Next(1, 6), "llm", $"l{i}"));
            }

            var nonLanguage = new FilterEntry
            {
                StartMs = 5,
                EndMs = 8,
                RecommendedAction = "skip",
                Category = "violence",
                Severity = 3,
                Label = "visual",
                Provenance = new ProvenanceInfo { Source = "llm", Reviewed = false }
            };
            entries.Add(nonLanguage);

            var result = GenerationPipeline.DedupeLanguageEntries(entries);
            Assert.Contains(result, e => ReferenceEquals(e, nonLanguage));

            var maxEnd = entries.Max(e => e.EndMs) + 1;
            for (var ms = 0; ms < maxEnd; ms++)
            {
                var before = entries.Where(e => IsLanguageMuteForTest(e) && e.StartMs <= ms && ms < e.EndMs).ToList();
                var after = result.Where(e => IsLanguageMuteForTest(e) && e.StartMs <= ms && ms < e.EndMs).ToList();
                Assert.True(before.Count > 0 == after.Count > 0,
                    $"case {caseIndex} ms {ms}: muted before={before.Count > 0}, after={after.Count > 0}");
                if (before.Count > 0)
                {
                    var beforeMax = before.Max(e => e.Severity);
                    var afterMax = after.Max(e => e.Severity);
                    Assert.True(afterMax >= beforeMax,
                        $"case {caseIndex} ms {ms}: severity dropped {beforeMax} -> {afterMax}");
                }
            }
        }
    }
}
