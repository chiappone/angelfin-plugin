using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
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
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Lead-review iteration 2 (pipeline side): LLM stage evidence (chunks
/// succeeded/failed/unparseable + config mismatch on resume), failure message
/// rejection reasons, legacy unknown-source omission of the subtitles block,
/// and wordlist/LLM same-cue dedupe.
/// </summary>
public sealed class ScanTruthfulnessIteration2Tests : GateMatrixHarness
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

    private static HttpResponseMessage Json(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage Reply(string contentText)
    {
        var envelope = "{\"choices\":[{\"message\":{\"content\":"
            + JsonSerializer.Serialize(contentText) + "}}]}";
        return Json(envelope);
    }

    private sealed class CandidateProvider : IMultiTrackEmbeddedSubtitleProvider
    {
        private readonly IReadOnlyList<EmbeddedSubtitleExtraction> _candidates;
        public CandidateProvider(params EmbeddedSubtitleExtraction[] candidates) => _candidates = candidates;

        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null) =>
            Task.FromResult(_candidates.FirstOrDefault());

        public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
            string title, string preferredLanguage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            string? itemId = null)
        {
            foreach (var c in _candidates)
            {
                await Task.Yield();
                yield return c;
            }
        }
    }

    private GenerationConfigStore NewLlmConfigStore(
        string model = "test-model", bool visionConfirm = false, bool visionSweep = false)
    {
        var store = new GenerationConfigStore(Dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://llm.test/v1",
            LlmModel = model,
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

    private async Task<FilterDocument> RunAllStages(
        GenerationPipeline pipeline, GenerationConfigStore store,
        IReadOnlyList<string>? categories = null, long runtimeMs = 600_000, string jobId = "job-rev2")
    {
        var job = new GenerationJob(
            jobId, "item1", null, categories ?? ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, jobId);
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        string? draftPath = null;
        foreach (var stage in pipeline.Stages)
        {
            var outcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            Assert.True(outcome.Succeeded, $"{stage.StageId}: {outcome.Detail}");
            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, outcome.Detail, DateTimeOffset.UnixEpoch);
            if (outcome.DraftPath is not null) draftPath = outcome.DraftPath;
        }

        Assert.NotNull(draftPath);
        return JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(draftPath!))!;
    }

    [Fact]
    public async Task LlmStage_RecordsChunkOutcomeCounts_AndMethodLlmTrue()
    {
        var store = NewLlmConfigStore();
        var handler = new Handler(_ => Reply("[]"));
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)), handler);

        var doc = await RunAllStages(pipeline, store);

        using var evidence = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-rev2", "llm-stage.json")));
        var root = evidence.RootElement;
        Assert.True(root.GetProperty("ran").GetBoolean());
        Assert.True(root.GetProperty("totalChunks").GetInt32() >= 1);
        Assert.Equal(root.GetProperty("totalChunks").GetInt32(), root.GetProperty("succeededChunks").GetInt32());
        Assert.Equal(0, root.GetProperty("failedChunks").GetInt32());
        Assert.Equal(0, root.GetProperty("unparseableChunks").GetInt32());
        Assert.True(doc.Meta!.Method!.Llm);
        Assert.Equal("job-rev2", Path.GetFileName(Path.GetDirectoryName(Path.Combine(Dir, "job-rev2", "llm-stage.json"))));
    }

    [Fact]
    public async Task LlmStage_PersistentUnparseable_FailsStage_WithCounts_AndNoLlmJson()
    {
        var store = NewLlmConfigStore();
        var handler = new Handler(_ => Reply("I found nothing objectionable."));
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)), handler);
        var job = new GenerationJob(
            "job-unparseable", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-unparseable");
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        GenerationStageOutcome? llmOutcome = null;

        foreach (var stage in pipeline.Stages.Take(3))
        {
            llmOutcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            if (!llmOutcome.Succeeded)
            {
                break;
            }

            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, llmOutcome.Detail, DateTimeOffset.UnixEpoch);
        }

        Assert.NotNull(llmOutcome);
        Assert.False(llmOutcome!.Succeeded);
        Assert.Contains("chunk", llmOutcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unparseable", llmOutcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(workDir, "llm.json")));
    }

    [Fact]
    public async Task LlmStage_ChunkFailure_AfterRetries_FailsStageWithCounts()
    {
        // Two chunks (>1200 cues). Chunk 1 exhausts all attempts; chunk 2 succeeds.
        var calls = 0;
        var handler = new Handler(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            return n <= LlmClassifier.MaxChunkAttempts
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("boom", Encoding.UTF8, "text/plain")
                }
                : Reply("[]");
        });
        var manyCues = string.Join("\n\n", Enumerable.Range(0, 1300).Select(i =>
            $"{i + 1}\n{Stamp(i * 100)} --> {Stamp(i * 100 + 80)}\nthe and you"));
        var store = NewLlmConfigStore();
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(manyCues + "\n"), handler);
        var job = new GenerationJob(
            "job-chunk-failure", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-chunk-failure");
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        GenerationStageOutcome? llmOutcome = null;

        foreach (var stage in pipeline.Stages.Take(3))
        {
            llmOutcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            if (!llmOutcome.Succeeded)
            {
                break;
            }

            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, llmOutcome.Detail, DateTimeOffset.UnixEpoch);
        }

        Assert.NotNull(llmOutcome);
        Assert.False(llmOutcome!.Succeeded);
        Assert.Contains("chunk", llmOutcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", llmOutcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(workDir, "llm.json")));
    }

    [Fact]
    public async Task ResumedJob_ConfigChangedAfterLlmStage_DoesNotClaimLlm()
    {
        var store = NewLlmConfigStore(model: "old-model");
        var handler = new Handler(_ => Reply("[]"));
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)), handler);
        var job = new GenerationJob(
            "job-resume", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-resume");
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);

        // Run through llm-classify with the old model.
        foreach (var stage in pipeline.Stages.Take(3))
        {
            var outcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            Assert.True(outcome.Succeeded, $"{stage.StageId}: {outcome.Detail}");
            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, outcome.Detail, DateTimeOffset.UnixEpoch);
        }

        // Configuration changes before the job resumes its remaining stages.
        store.Save(new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://llm.test/v1",
            LlmModel = "new-model",
            VisionConfirmEnabled = false,
            VisionSweepEnabled = false
        });

        string? draftPath = null;
        foreach (var stage in pipeline.Stages.Skip(3))
        {
            var outcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            Assert.True(outcome.Succeeded, $"{stage.StageId}: {outcome.Detail}");
            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, outcome.Detail, DateTimeOffset.UnixEpoch);
            if (outcome.DraftPath is not null) draftPath = outcome.DraftPath;
        }

        Assert.NotNull(draftPath);
        var doc = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(draftPath!))!;
        Assert.False(doc.Meta!.Method!.Llm);
        Assert.Equal("notAnalyzed", doc.Coverage!.Violence);
    }

    [Fact]
    public async Task LegacyArtifacts_MissingLlmStageEvidence_WithLlmConfig_DoesNotClaimLlm()
    {
        var store = NewLlmConfigStore();
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)),
            new Handler(_ => Reply("[]")));
        var workDir = Path.Combine(Dir, "job-legacy-llm");
        Directory.CreateDirectory(workDir);
        var cues = new[]
        {
            new SubtitleCue(1, 1000, 2000, "What the hell"),
            new SubtitleCue(2, 5000, 6500, "Get out of my way, damn it")
        };
        File.WriteAllText(Path.Combine(workDir, "cues.json"),
            JsonSerializer.Serialize(cues, GateMatrixJson.CamelCase));
        var entries = new[]
        {
            new FilterEntry
            {
                StartMs = 1000, EndMs = 2000, RecommendedAction = "mute", Category = "language",
                Subcategory = "profanity", Severity = 2, Label = "hell",
                Provenance = new ProvenanceInfo { Source = "wordlist", Reviewed = false }
            }
        };
        File.WriteAllText(Path.Combine(workDir, "merged.json"),
            JsonSerializer.Serialize(entries, GateMatrixJson.CamelCase));

        var job = new GenerationJob(
            "job-legacy-llm", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var stage = pipeline.Stages.Single(s => s.StageId == "assemble-draft");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage,
                new Dictionary<string, GenerationStageState>(), workDir),
            CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Detail);
        var doc = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(outcome.DraftPath!))!;
        Assert.False(doc.Meta!.Method!.Llm);
    }

    [Fact]
    public async Task AcquireFailureMessage_IncludesRejectionReasonsAfterExistingText()
    {
        var provider = new CandidateProvider(
            new EmbeddedSubtitleExtraction("1\n00:00:01,000 --> 00:00:02,000\nThe end\n\n", 1, "en", "English Forced", IsForced: true));
        var service = new SubtitleAcquisitionService(
            provider, null, new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });
        var store = NewConfigStore();
        var pipeline = NewPipeline(store, service, new Handler(_ => Reply("[]")));
        var job = new GenerationJob(
            "job-fail-reasons", "item1", null, ["language"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-fail-reasons");
        Directory.CreateDirectory(workDir);
        var stage = pipeline.Stages.Single(s => s.StageId == "acquire-subtitles");

        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage,
                new Dictionary<string, GenerationStageState>(), workDir),
            CancellationToken.None);

        Assert.False(outcome.Succeeded);
        const string existing =
            "No subtitles available (embedded extraction and fallback both failed); cannot generate.";
        Assert.StartsWith(existing, outcome.Detail);
        Assert.Contains("forced", outcome.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rejected", outcome.Detail!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LegacyArtifacts_UnknownSource_OmitsSubtitlesBlockInsteadOfGuessing()
    {
        var store = NewConfigStore();
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)),
            new Handler(_ => Reply("[]")));
        var workDir = Path.Combine(Dir, "job-legacy-unknown");
        Directory.CreateDirectory(workDir);
        var cues = new[]
        {
            new SubtitleCue(1, 1000, 2000, "What the hell"),
            new SubtitleCue(2, 5000, 6500, "Get out of my way, damn it")
        };
        File.WriteAllText(Path.Combine(workDir, "cues.json"),
            JsonSerializer.Serialize(cues, GateMatrixJson.CamelCase));
        var entries = new[]
        {
            new FilterEntry
            {
                StartMs = 1000, EndMs = 2000, RecommendedAction = "mute", Category = "language",
                Subcategory = "profanity", Severity = 2, Label = "hell",
                Provenance = new ProvenanceInfo { Source = "wordlist", Reviewed = false }
            }
        };
        File.WriteAllText(Path.Combine(workDir, "merged.json"),
            JsonSerializer.Serialize(entries, GateMatrixJson.CamelCase));

        var job = new GenerationJob(
            "job-legacy-unknown", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal)
        {
            ["acquire-subtitles"] = new GenerationStageState(
                "acquire-subtitles", GenerationStageStatus.Completed,
                "Acquired 2 cue(s) via None.", DateTimeOffset.UnixEpoch)
        };
        var stage = pipeline.Stages.Single(s => s.StageId == "assemble-draft");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage, completed, workDir),
            CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Detail);
        var doc = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(outcome.DraftPath!))!;
        Assert.NotNull(doc.Meta!.Analysis);
        Assert.Null(doc.Meta.Analysis!.Subtitles);
        Assert.NotNull(doc.Meta.Analysis.Vision);
        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.True(doc.Meta.Method!.Subtitles);

        using var raw = JsonDocument.Parse(File.ReadAllText(outcome.DraftPath!));
        var analysisJson = raw.RootElement.GetProperty("meta").GetProperty("analysis");
        Assert.False(analysisJson.TryGetProperty("subtitles", out _));
    }

    [Fact]
    public async Task WordlistAndLlmFlaggingSameCue_ProducesOneLanguageEntry()
    {
        var store = NewLlmConfigStore();
        var llmReply =
            "[{\"startMs\":1000,\"endMs\":2000,\"category\":\"language\",\"subcategory\":\"profanity\"," +
            "\"severity\":3,\"label\":\"same cue\",\"action\":\"mute\",\"review\":false}]";
        var handler = new Handler(_ => Reply(llmReply));
        var srt = "1\n00:00:01,000 --> 00:00:02,000\nWhat the fucking\n\n" +
                  FullMovieSrt(600_000, cueCount: 8).Split("\n\n", 2)[1];
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(srt), handler);

        var doc = await RunAllStages(pipeline, store, ["language", "violence"]);

        var language = doc.Entries.Where(e => e.Category == "language").ToList();
        Assert.Single(language);
        Assert.Equal(5, language[0].Severity);
        Assert.Equal("wordlist", language[0].Provenance!.Source);
    }
}
