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
using AngelFin.Plugin.Enforcement;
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
/// Scan truthfulness across the pipeline: meta.analysis contract block,
/// coverage derived from what really ran, method flags from actual stage
/// execution, honest resumed legacy artifacts, legacy-document compatibility,
/// per-episode series analysis and mapper passthrough.
/// </summary>
public sealed class ScanTruthfulnessTests : GateMatrixHarness
{
    private static string SrtTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static string FullMovieSrt(long runtimeMs, int cueCount = 12)
    {
        var endMs = (long)(runtimeMs * 0.96);
        return string.Join("\n\n", Enumerable.Range(0, cueCount).Select(i =>
        {
            var start = 1000 + (long)((double)i / cueCount * (endMs - 4000));
            return $"{i + 1}\n{SrtTime(start)} --> {SrtTime(start + 3000)}\nThe quick brown fox jumps over the lazy dog while we are going to the old house tonight";
        })) + "\n";
    }

    private sealed class EmptyArrayHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"[]\"}}]}",
                    Encoding.UTF8, "application/json")
            });
    }

    private sealed class SweepEmptyHitsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var reply = body.Contains("\"image_url\"", StringComparison.Ordinal)
                ? "{\"hits\":[]}"
                : "[]";
            var envelope = "{\"choices\":[{\"message\":{\"content\":"
                + JsonSerializer.Serialize(reply) + "}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        }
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

    private GenerationConfigStore NewLlmConfigStore(bool visionConfirm = true, bool visionSweep = true)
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
        HttpMessageHandler? handler = null, long runtimeMs = 600_000)
    {
        var llm = new LlmChatClient(new HttpClient(handler ?? new EmptyArrayHandler()));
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
        IReadOnlyList<string>? categories = null, long runtimeMs = 600_000)
    {
        var job = new GenerationJob(
            "job-truth", "item1", null, categories ?? ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-truth");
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

    private void WriteTrickplay()
    {
        var dir = Path.Combine(Dir, "trickplay", "it", "item1", "320 - 8x8");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "metadata.json"),
            "{\"tileWidth\":8,\"tileHeight\":8,\"width\":236,\"height\":132," +
            "\"interval\":4000,\"thumbnailCount\":4}");
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAAYACABAREAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIQAxAAAAF//8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABBQJ//8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAwEBPwF//8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAgEBPwF//8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQAGPwJ//8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPyF//9oADAMBAAIAAwAAABD/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAEDAQE/EB//xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAECAQE/EB//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAE/EB//2Q=="));
    }

    [Fact]
    public async Task Draft_MetaAnalysis_HasContractShape_AndCompleteLanguageOnlyWhenChecksPass()
    {
        var store = NewConfigStore(); // no LLM
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)));

        var doc = await RunAllStages(pipeline, store);

        var analysis = doc.Meta!.Analysis;
        Assert.NotNull(analysis);
        Assert.NotNull(analysis!.Subtitles);
        var sub = analysis.Subtitles!;
        Assert.Equal("embedded", sub.Source);
        Assert.True(sub.ChecksPassed);
        Assert.Equal(12, sub.CueCount);
        Assert.True(sub.DialogueWordCount >= 10);
        Assert.True(sub.FirstCueMs > 0);
        Assert.True(sub.LastCueMs > sub.FirstCueMs);
        Assert.True(sub.RuntimeRatio is > 0.85 and < 1.0);
        Assert.NotNull(analysis.Vision);
        Assert.False(analysis.Vision!.ConfirmRan);
        Assert.False(analysis.Vision.SweepRan);
        Assert.False(analysis.Vision.SheetsAvailable);
        Assert.Null(analysis.Vision.FramesScanned);

        Assert.Equal("complete", doc.Coverage!.Language);
        Assert.Equal("notAnalyzed", doc.Coverage.Violence); // requested, but no LLM/vision ran
        Assert.True(doc.Meta.Method!.Subtitles);
        Assert.False(doc.Meta.Method.Llm);
        Assert.False(doc.Meta.Method.Vision);

        // Raw JSON contract: explicit nulls are present on the wire.
        var raw = File.ReadAllText(Path.Combine(Dir, "job-truth", "draft.json"));
        using var json = JsonDocument.Parse(raw);
        var subJson = json.RootElement.GetProperty("meta").GetProperty("analysis").GetProperty("subtitles");
        foreach (var name in new[] { "source", "language", "cueCount", "dialogueWordCount", "firstCueMs", "lastCueMs", "runtimeRatio", "checksPassed" })
        {
            Assert.True(subJson.TryGetProperty(name, out _), $"subtitles.{name} missing");
        }

        Assert.Equal(JsonValueKind.Null, subJson.GetProperty("language").ValueKind);
        var visionJson = json.RootElement.GetProperty("meta").GetProperty("analysis").GetProperty("vision");
        foreach (var name in new[] { "confirmRan", "sweepRan", "sheetsAvailable", "framesScanned" })
        {
            Assert.True(visionJson.TryGetProperty(name, out _), $"vision.{name} missing");
        }

        Assert.Equal(JsonValueKind.Null, visionJson.GetProperty("framesScanned").ValueKind);
    }

    [Fact]
    public async Task Draft_NoTrickplaySheets_DoesNotClaimVision_AndRecordsSheetAbsence()
    {
        var store = NewLlmConfigStore();
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)));

        var doc = await RunAllStages(pipeline, store,
            ["language", "violence", "sexNudity", "substances", "misc"]);

        var method = doc.Meta!.Method!;
        Assert.False(method.Vision);
        Assert.False(method.VisionConfirm);
        Assert.False(method.VisionSweep);
        Assert.False(doc.Meta.Analysis!.Vision!.ConfirmRan);
        Assert.False(doc.Meta.Analysis.Vision.SweepRan);
        Assert.False(doc.Meta.Analysis.Vision.SheetsAvailable);
        Assert.Null(doc.Meta.Analysis.Vision.FramesScanned);
        // LLM classification really ran (subtitle pass), so visual categories are partial (not complete, not absent).
        Assert.Equal("partial", doc.Coverage!.Violence);
        Assert.Equal("partial", doc.Coverage.SexNudity);
        Assert.Equal("partial", doc.Coverage.Substances);
        Assert.Equal("partial", doc.Coverage.Misc);
    }

    [Fact]
    public async Task Draft_SweepDisabled_DoesNotClaimSweep_EvenWithTrickplay()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)));

        var doc = await RunAllStages(pipeline, store);

        var method = doc.Meta!.Method!;
        Assert.False(method.Vision);
        Assert.False(method.VisionConfirm);
        Assert.False(method.VisionSweep);
        Assert.True(doc.Meta.Analysis!.Vision!.SheetsAvailable);
        Assert.False(doc.Meta.Analysis.Vision.SweepRan);
        Assert.False(doc.Meta.Analysis.Vision.ConfirmRan);
        Assert.Null(doc.Meta.Analysis.Vision.FramesScanned);
    }

    [Fact]
    public async Task Draft_NoLlmConfigured_WithVisionToggles_RecordedVisionNotRun()
    {
        WriteTrickplay();
        var store = NewConfigStore(); // no LLM endpoint
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)));

        var doc = await RunAllStages(pipeline, store);

        Assert.False(doc.Meta!.Method!.Vision);
        Assert.False(doc.Meta.Analysis!.Vision!.ConfirmRan);
        Assert.False(doc.Meta.Analysis.Vision.SweepRan);
        Assert.True(doc.Meta.Analysis.Vision.SheetsAvailable);
        Assert.Null(doc.Meta.Analysis.Vision.FramesScanned);
        Assert.Equal("notAnalyzed", doc.Coverage!.Violence);
        Assert.Equal("notAnalyzed", doc.Coverage.SexNudity);
        Assert.Equal("notAnalyzed", doc.Coverage.Substances);
        Assert.Equal("notAnalyzed", doc.Coverage.Misc);
    }

    [Fact]
    public async Task Draft_SweepRanWithNoHits_RecordsSweepRanAndFramesScanned()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewPipeline(
            store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)), new SweepEmptyHitsHandler());

        var doc = await RunAllStages(pipeline, store);

        var vision = doc.Meta!.Analysis!.Vision!;
        Assert.True(vision.SweepRan);
        Assert.False(vision.ConfirmRan);
        Assert.True(vision.SheetsAvailable);
        Assert.Equal(64, vision.FramesScanned); // 1 sheet × 8x8 tiles
        Assert.True(doc.Meta.Method!.Vision);
        Assert.True(doc.Meta.Method.VisionSweep);
        Assert.False(doc.Meta.Method.VisionConfirm);
    }

    [Fact]
    public async Task AcquireStageDetail_StatesSourceTrackCueCountAndRejections()
    {
        const long runtimeMs = 600_000;
        var full = FullMovieSrt(runtimeMs);
        var provider = new CandidateProvider(
            new EmbeddedSubtitleExtraction("1\n00:00:01,000 --> 00:00:02,000\nThe end\n\n", 1, "en", "English Forced", IsForced: true),
            new EmbeddedSubtitleExtraction(full, 2, "en", "English"));
        var service = new SubtitleAcquisitionService(provider, null);
        var store = NewConfigStore();
        var pipeline = NewPipeline(store, service, runtimeMs: runtimeMs);
        var job = new GenerationJob(
            "job-detail", "item1", null, ["language"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-detail");
        Directory.CreateDirectory(workDir);

        var stage = pipeline.Stages.Single(s => s.StageId == "acquire-subtitles");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage,
                new Dictionary<string, GenerationStageState>(), workDir),
            CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Detail);
        var detail = outcome.Detail!;
        Assert.Contains("embedded", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("track 2", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("12 cue(s)", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("forced", detail, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(workDir, "subtitle-analysis.json")));
    }

    [Fact]
    public async Task AcquireStage_NoSubtitles_KeepsClearFailureMessage()
    {
        var service = new SubtitleAcquisitionService(
            new CandidateProvider(), null,
            new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });
        var store = NewConfigStore();
        var pipeline = NewPipeline(store, service);
        var job = new GenerationJob(
            "job-none", "item1", null, ["language"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-none");
        Directory.CreateDirectory(workDir);

        var stage = pipeline.Stages.Single(s => s.StageId == "acquire-subtitles");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage,
                new Dictionary<string, GenerationStageState>(), workDir),
            CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.StartsWith(
            "No subtitles available (embedded extraction and fallback both failed); cannot generate.",
            outcome.Detail);
        Assert.Contains("Rejected tracks:", outcome.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResumedOldArtifacts_MissingAnalysis_DoNotClaimChecksPassed()
    {
        var store = NewConfigStore();
        var pipeline = NewPipeline(store, new FakeSubtitleAcquisition(FullMovieSrt(600_000)));
        var workDir = Path.Combine(Dir, "job-legacy");
        Directory.CreateDirectory(workDir);

        // Legacy artifacts: cues.json without subtitle-analysis.json, merged entries,
        // legacy vision-confirm.json (no windowsAnalyzed counter, no trickplay/sweep stats).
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
        File.WriteAllText(Path.Combine(workDir, "vision-confirm.json"),
            "{\"entries\":[],\"confirmed\":1,\"dropped\":1,\"unverified\":0}");

        var job = new GenerationJob(
            "job-legacy", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal)
        {
            ["acquire-subtitles"] = new GenerationStageState(
                "acquire-subtitles", GenerationStageStatus.Completed,
                "Acquired 2 cue(s) via Embedded.", DateTimeOffset.UnixEpoch)
        };
        var stage = pipeline.Stages.Single(s => s.StageId == "assemble-draft");
        var outcome = await pipeline.ExecuteStageAsync(
            new GenerationStageContext(job, store.Get(), stage, completed, workDir),
            CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Detail);
        Assert.DoesNotContain("checks passed", outcome.Detail!, StringComparison.OrdinalIgnoreCase);
        var doc = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(outcome.DraftPath!))!;
        var analysis = doc.Meta!.Analysis!;
        Assert.False(analysis.Subtitles!.ChecksPassed);
        Assert.Equal("embedded", analysis.Subtitles.Source);
        Assert.Equal(2, analysis.Subtitles.CueCount);
        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.Equal("notAnalyzed", doc.Coverage.Violence);
        Assert.False(doc.Meta.Method!.Vision);
    }

    [Fact]
    public void Loader_CarriesAnalysisBlock_MovieAndEpisode()
    {
        const string movieJson = """
            {"schemaVersion":1,"filterId":"flt_new_2020","revision":1,
             "work":{"tmdbId":550,"title":"New","year":2020,"mediaType":"movie"},
             "edition":{"name":"theatrical","runtimeMs":600000},
             "coverage":{"language":"partial","sexNudity":"partial","violence":"partial","substances":"notAnalyzed","misc":"notAnalyzed"},
             "entries":[],
             "meta":{"method":{"vision":true,"subtitles":true,"llm":false,"visionConfirm":false,"visionSweep":true},
               "analysis":{"subtitles":{"source":"embedded","language":"eng","cueCount":12,"dialogueWordCount":84,
                 "firstCueMs":1000,"lastCueMs":527000,"runtimeRatio":0.878,"checksPassed":true},
                 "vision":{"confirmRan":false,"sweepRan":true,"sheetsAvailable":true,"framesScanned":64}}}}
            """;
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());

        var movie = loader.TryParseJson(movieJson, "new.json");

        Assert.NotNull(movie);
        Assert.Empty(loader.Validate(movie!));
        var sub = movie!.Meta!.Analysis!.Subtitles!;
        Assert.Equal("embedded", sub.Source);
        Assert.Equal("eng", sub.Language);
        Assert.Equal(12, sub.CueCount);
        Assert.Equal(84, sub.DialogueWordCount);
        Assert.Equal(1000, sub.FirstCueMs);
        Assert.Equal(527000, sub.LastCueMs);
        Assert.True(sub.RuntimeRatio is > 0.87);
        Assert.True(sub.ChecksPassed);
        Assert.True(movie.Meta.Analysis.Vision!.SweepRan);
        Assert.False(movie.Meta.Analysis.Vision.ConfirmRan);
        Assert.Equal(64, movie.Meta.Analysis.Vision.FramesScanned);

        const string seriesJson = """
            {"schemaVersion":3,"filterId":"flt_new_series_2020",
             "work":{"tmdbId":1396,"title":"New Show","year":2020,"mediaType":"series"},
             "episodes":[{"seasonNumber":1,"episodeNumber":1,"edition":{"name":"theatrical","runtimeMs":600000},
               "coverage":{"language":"partial"},
               "analysis":{"subtitles":{"source":"subtitlecat","language":"en","cueCount":3,"dialogueWordCount":15,
                 "firstCueMs":1000,"lastCueMs":500000,"runtimeRatio":0.83,"checksPassed":false},
                 "vision":{"confirmRan":false,"sweepRan":false,"sheetsAvailable":false,"framesScanned":null}},
               "entries":[]}],
             "meta":{"method":{"vision":false,"subtitles":true,"llm":false}}}
            """;

        var series = loader.TryParseJson(seriesJson, "new-series.json");

        Assert.NotNull(series);
        Assert.Empty(loader.Validate(series!));
        var epSub = series!.Episodes![0].Analysis!.Subtitles!;
        Assert.Equal("subtitlecat", epSub.Source);
        Assert.False(epSub.ChecksPassed);
        Assert.Null(series.Episodes[0].Analysis!.Vision!.FramesScanned);
    }

    [Fact]
    public void LegacyDocument_WithoutAnalysis_LoadsAndEnforcesUnchanged()
    {
        const string legacyJson = """
            {"schemaVersion":1,"filterId":"flt_legacy_1999","revision":1,
             "work":{"tmdbId":550,"title":"Legacy","year":1999,"mediaType":"movie"},
             "edition":{"name":"theatrical","runtimeMs":600000},
             "coverage":{"language":"complete","sexNudity":"notAnalyzed","violence":"partial","substances":"notAnalyzed","misc":"notAnalyzed"},
             "entries":[{"startMs":1000,"endMs":2000,"recommendedAction":"mute","category":"language","subcategory":"profanity","severity":2,"label":"x","provenance":{"source":"wordlist","reviewed":false}}],
             "meta":{"method":{"vision":true,"subtitles":true,"llm":false,"visionConfirm":false,"visionSweep":true}}}
            """;
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());

        var doc = loader.TryParseJson(legacyJson, "legacy.json");

        Assert.NotNull(doc);
        Assert.Empty(loader.Validate(doc!));
        Assert.Null(doc!.Meta!.Analysis);
        Assert.Equal("flt_legacy_1999", doc.FilterId);
        var report = new CoverageStatusService().Evaluate(doc, "enforce");
        Assert.Equal(CoverageStatusService.CoverageState.Complete, report.Categories.Single(c => c.Category == "language").State);
        Assert.Equal(CoverageStatusService.CoverageState.Partial, report.Categories.Single(c => c.Category == "violence").State);
    }

    [Fact]
    public void LegacySeriesDocument_WithoutEpisodeAnalysis_LoadsAndKeepsCoverage()
    {
        const string legacySeries = """
            {"schemaVersion":3,"filterId":"flt_show_2008",
             "work":{"tmdbId":1396,"title":"Show","year":2008,"mediaType":"series"},
             "episodes":[{"seasonNumber":1,"episodeNumber":1,"edition":{"name":"theatrical","runtimeMs":600000},
               "coverage":{"language":"complete","sexNudity":"notAnalyzed","violence":"notAnalyzed","substances":"notAnalyzed","misc":"notAnalyzed"},
               "entries":[]}],
             "meta":{"method":{"vision":false,"subtitles":true,"llm":false}}}
            """;
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());

        var doc = loader.TryParseJson(legacySeries, "legacy-series.json");

        Assert.NotNull(doc);
        Assert.Empty(loader.Validate(doc!));
        Assert.Null(doc!.Episodes![0].Analysis);
        Assert.Equal("complete", doc.Episodes[0].Coverage!.Language);
    }

    [Fact]
    public void CommunityIngestMapper_PreservesAnalysisBlock_MovieAndSeries()
    {
        const string movieDraft = """
            {"schemaVersion":1,"filterId":"","work":{"title":"Mapped","year":2020,"mediaType":"Video"},
             "edition":{"runtimeMs":600000},"coverage":{"language":"partial"},
             "entries":[],
             "meta":{"method":{"vision":false,"subtitles":true,"llm":false},
               "analysis":{
                 "subtitles":{"source":"embedded","language":"eng","cueCount":42,"dialogueWordCount":310,
                   "firstCueMs":1000,"lastCueMs":576000,"runtimeRatio":0.96,"checksPassed":true},
                 "vision":{"confirmRan":false,"sweepRan":false,"sheetsAvailable":false,"framesScanned":null}}}}
            """;
        var item = new GenerationItemInfo(
            "item-map", "Mapped", 2020, "Video", 600000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "12345" });

        var ok = CommunityIngestMapper.TryBuildIngestDocument(movieDraft, item, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        var sub = doc.RootElement.GetProperty("meta").GetProperty("analysis").GetProperty("subtitles");
        Assert.Equal("embedded", sub.GetProperty("source").GetString());
        Assert.Equal("eng", sub.GetProperty("language").GetString());
        Assert.Equal(42, sub.GetProperty("cueCount").GetInt32());
        Assert.Equal(310, sub.GetProperty("dialogueWordCount").GetInt32());
        Assert.Equal(1000, sub.GetProperty("firstCueMs").GetInt64());
        Assert.Equal(576000, sub.GetProperty("lastCueMs").GetInt64());
        Assert.Equal(0.96, sub.GetProperty("runtimeRatio").GetDouble(), 3);
        Assert.True(sub.GetProperty("checksPassed").GetBoolean());
        var vision = doc.RootElement.GetProperty("meta").GetProperty("analysis").GetProperty("vision");
        Assert.False(vision.GetProperty("confirmRan").GetBoolean());
        Assert.False(vision.GetProperty("sheetsAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, vision.GetProperty("framesScanned").ValueKind);

        const string seriesDraft = """
            {"schemaVersion":3,"filterId":"pending-ingest",
             "work":{"tmdbId":1396,"title":"Show","year":2008,"mediaType":"series"},
             "episodes":[{"seasonNumber":1,"episodeNumber":1,"edition":{"name":"theatrical","runtimeMs":600000},
               "coverage":{"language":"partial"},
               "analysis":{"subtitles":{"source":"subtitlecat","language":"en","cueCount":5,"dialogueWordCount":40,
                 "firstCueMs":1000,"lastCueMs":500000,"runtimeRatio":0.83,"checksPassed":false},
                 "vision":{"confirmRan":false,"sweepRan":false,"sheetsAvailable":false,"framesScanned":null}},
               "entries":[]}],
             "meta":{"method":{"vision":false,"subtitles":true,"llm":false}}}
            """;
        var seriesItem = new GenerationItemInfo("series-1", "Show", 2008, "Series", null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "1396" });

        var okSeries = CommunityIngestMapper.TryBuildSeriesIngestDocument(seriesDraft, seriesItem, out var seriesJson, out var seriesError);

        Assert.True(okSeries, seriesError);
        using var seriesDoc = JsonDocument.Parse(seriesJson);
        var epAnalysis = seriesDoc.RootElement.GetProperty("episodes")[0].GetProperty("analysis");
        Assert.Equal("subtitlecat", epAnalysis.GetProperty("subtitles").GetProperty("source").GetString());
        Assert.False(epAnalysis.GetProperty("subtitles").GetProperty("checksPassed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, epAnalysis.GetProperty("vision").GetProperty("framesScanned").ValueKind);
    }

    private string WriteDraft(string jobId, string json)
    {
        var dir = Path.Combine(Dir, "jobs", jobId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "draft.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string EpisodeDraftJson(
        string title, long runtimeMs, string languageCoverage,
        bool checksPassed, bool llm, bool visionConfirm, bool visionSweep, bool includeAnalysis = true)
    {
        var hasVision = visionConfirm || visionSweep;
        var meta = new Dictionary<string, object?>
        {
            ["method"] = new Dictionary<string, object?>
            {
                ["vision"] = hasVision,
                ["subtitles"] = true,
                ["llm"] = llm,
                ["visionConfirm"] = visionConfirm,
                ["visionSweep"] = visionSweep,
                ["model"] = "m"
            }
        };
        if (includeAnalysis)
        {
            meta["analysis"] = new Dictionary<string, object?>
            {
                ["subtitles"] = new Dictionary<string, object?>
                {
                    ["source"] = "embedded",
                    ["language"] = "en",
                    ["cueCount"] = 10,
                    ["dialogueWordCount"] = 90,
                    ["firstCueMs"] = 1000,
                    ["lastCueMs"] = (long)(runtimeMs * 0.95),
                    ["runtimeRatio"] = 0.95,
                    ["checksPassed"] = checksPassed
                },
                ["vision"] = new Dictionary<string, object?>
                {
                    ["confirmRan"] = visionConfirm,
                    ["sweepRan"] = visionSweep,
                    ["sheetsAvailable"] = hasVision,
                    ["framesScanned"] = hasVision ? 64 : null
                }
            };
        }

        var doc = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["work"] = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["year"] = 2008,
                ["mediaType"] = "Episode"
            },
            ["edition"] = new Dictionary<string, object?>
            {
                ["runtimeMs"] = runtimeMs,
                ["name"] = "theatrical"
            },
            ["coverage"] = new Dictionary<string, object?>
            {
                ["language"] = languageCoverage,
                ["sexNudity"] = "notAnalyzed",
                ["violence"] = "partial",
                ["substances"] = "notAnalyzed",
                ["misc"] = "notAnalyzed"
            },
            ["entries"] = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["startMs"] = 1000,
                    ["endMs"] = 2000,
                    ["recommendedAction"] = "mute",
                    ["category"] = "language",
                    ["severity"] = 2,
                    ["label"] = "x",
                    ["provenance"] = new Dictionary<string, object?>
                    {
                        ["source"] = "wordlist",
                        ["reviewed"] = false
                    }
                }
            },
            ["meta"] = meta
        };

        return JsonSerializer.Serialize(doc);
    }

    [Fact]
    public void SeriesDraftAssembler_MixedEpisodes_CarriesPerEpisodeAnalysisAndCoverage()
    {
        var now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        var ep1 = WriteDraft("job-ep1", EpisodeDraftJson("Pilot", 600_000, "complete", true, true, false, true));
        var ep2 = WriteDraft("job-ep2", EpisodeDraftJson("Second", 600_000, "partial", false, true, false, false));
        var ep3 = WriteDraft("job-ep3", EpisodeDraftJson("Legacy", 600_000, "partial", false, false, false, false, includeAnalysis: false));
        var batch = new SeriesGenerationBatch(
            "sgb-test", "series-1", "Show", 1396, 2008, null, SeriesBatchStatus.Completed,
            now, null,
            [
                new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-ep1", Reused: false),
                new SeriesBatchEpisode("item-ep2", 1, 2, "Second", "job-ep2", Reused: false),
                new SeriesBatchEpisode("item-ep3", 1, 3, "Legacy", "job-ep3", Reused: false)
            ]);
        var jobs = new List<GenerationJob>
        {
            new("job-ep1", "item-ep1", null, ["language"], "d", GenerationJobStatus.Completed, now.AddMinutes(-3), now.AddMinutes(-3), [], ep1),
            new("job-ep2", "item-ep2", null, ["language"], "d", GenerationJobStatus.Completed, now.AddMinutes(-2), now.AddMinutes(-2), [], ep2),
            new("job-ep3", "item-ep3", null, ["language"], "d", GenerationJobStatus.Completed, now.AddMinutes(-1), now.AddMinutes(-1), [], ep3)
        };
        var seriesItem = new GenerationItemInfo("series-1", "Show", 2008, "Series", null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "1396" });
        var provisioner = new FakeItemProvisioner(seriesItem);

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, provisioner, now);

        Assert.True(result.Ok, result.Error);
        var doc = result.Document!;
        Assert.Equal(3, doc.Episodes!.Count);
        Assert.Equal("complete", doc.Episodes[0].Coverage!.Language);
        Assert.Equal("partial", doc.Episodes[1].Coverage!.Language);
        Assert.True(doc.Episodes[0].Analysis!.Subtitles!.ChecksPassed);
        Assert.False(doc.Episodes[1].Analysis!.Subtitles!.ChecksPassed);
        Assert.Null(doc.Episodes[2].Analysis);
        var ep1Analysis = doc.Episodes[0].Analysis!;
        var ep2Analysis = doc.Episodes[1].Analysis!;
        Assert.True(ep1Analysis.Vision!.SweepRan);
        Assert.Equal(64, ep1Analysis.Vision.FramesScanned);
        Assert.False(ep2Analysis.Vision!.ConfirmRan);

        // Raw serialized series JSON carries the same analysis shape per episode.
        using var json = JsonDocument.Parse(result.DraftJson!);
        var ep1Json = json.RootElement.GetProperty("episodes")[0].GetProperty("analysis");
        Assert.True(ep1Json.GetProperty("subtitles").GetProperty("checksPassed").GetBoolean());
        Assert.Equal(10, ep1Json.GetProperty("subtitles").GetProperty("cueCount").GetInt32());
        Assert.Equal(64, ep1Json.GetProperty("vision").GetProperty("framesScanned").GetInt32());
        Assert.False(json.RootElement.GetProperty("episodes")[2].TryGetProperty("analysis", out _));
    }
}
