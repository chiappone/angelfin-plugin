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
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using AngelFin.Plugin.Tests.Generation.Runner;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Pipeline-level contract tests: meta.filteredContentSummary is generated
/// once from the FINAL normalized draft entries (after gates/merges), not
/// from intermediate candidates, and keeps the existing meta fields intact.
/// </summary>
public sealed class FilteredContentSummaryDraftTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (5_000, 6_500, "Get out of my way, damn it"));

    private sealed class JsonResponseHandler : HttpMessageHandler
    {
        private readonly string _reply;

        public JsonResponseHandler(string reply)
        {
            var envelope = "{\"choices\":[{\"message\":{\"content\":"
                           + JsonSerializer.Serialize(reply) + "}}]}";
            _reply = envelope;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_reply, Encoding.UTF8, "application/json")
            });
    }

    private GenerationConfigStore NewLlmConfigStore()
    {
        var store = new GenerationConfigStore(Dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = true,
            LlmEndpointUrl = "http://llm.test/v1",
            LlmModel = "test-model",
            VisionConfirmEnabled = false,
            VisionSweepEnabled = false
        });
        return store;
    }

    private GenerationPipeline NewLlmPipeline(
        GenerationConfigStore store, ISubtitleAcquisitionService subtitles, string reply,
        GenerationItemInfo? item = null)
    {
        var llm = new LlmChatClient(new HttpClient(new JsonResponseHandler(reply)));
        var trickplay = new TrickplaySheetReader();
        return new GenerationPipeline(
            subtitles,
            new FakeItemProvisioner(item ?? MovieItem(runtimeMs: 5_000_000)),
            trickplay,
            new SceneMergeService(),
            llm,
            new VisionConfirmService(trickplay, llm),
            new VisionSweepService(trickplay, llm),
            store,
            Dir,
            NullLogger<GenerationPipeline>.Instance);
    }

    private async Task<(FilterDocument Document, string DraftJson)> RunStages(
        GenerationPipeline pipeline, GenerationConfigStore store, string[] categories)
    {
        var job = new GenerationJob(
            "job-summary", "item1", null, categories, "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-summary");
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
        var draftJson = File.ReadAllText(draftPath!);
        return (JsonSerializer.Deserialize<FilterDocument>(draftJson)!, draftJson);
    }

    [Fact]
    public async Task NoLlmDraft_IncludesSummaryFromFinalEntries_AndSubtitleOnlyLimitation()
    {
        var store = NewConfigStore();
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            store, Dir);

        var result = await RunStages(pipeline, store, ["language", "violence"]);
        var doc = result.Document;
        var meta = doc.Meta!;

        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. This summary is based on subtitles only; visual content was not analyzed.",
            meta.FilteredContentSummary);
        // Existing meta fields remain intact.
        Assert.Equal(2, meta.Counts!.Mute);
        Assert.Equal(0, meta.Counts.Skip);
        Assert.Contains("no vision analysis", meta.Description);
        Assert.False(meta.Method!.Vision);
        Assert.True(meta.Method.Subtitles);
        Assert.False(meta.Method.Llm);
    }

    [Fact]
    public async Task LlmDraft_SummaryUsesFinalNormalizedEntries_NotIntermediateCandidates()
    {
        var reply = """
            [
              {"startMs":5100000,"endMs":5200000,"category":"substances","subcategory":"smoking","severity":3,"label":"<b>cigarette spoiler</b>","action":"skip"},
              {"startMs":10000,"endMs":700000,"category":"violence","subcategory":"violence","severity":4,"label":"fight scene","action":"skip"},
              {"startMs":800000,"endMs":810000,"category":"sexNudity","subcategory":"nudity","severity":3,"label":"nude scene","action":"skip"}
            ]
            """;
        var store = NewLlmConfigStore();
        var pipeline = NewLlmPipeline(store, new FakeSubtitleAcquisition(TestSrt), reply);

        var result = await RunStages(pipeline, store, ["violence", "sexNudity", "substances"]);
        var doc = result.Document;
        var meta = doc.Meta!;

        // The substances entry starts beyond runtime → dropped by normalization.
        // The single 690s violence interval → split into two normalized entries.
        Assert.Equal(3, doc.Entries.Count);
        Assert.DoesNotContain(doc.Entries, e => e.Category == "substances");
        Assert.Equal(2, doc.Entries.Count(e => e.Category == "violence"));
        Assert.Equal(
            "The filter recommends skipping 1 segment involving nudity and 2 segments involving violence. The highest recorded severity is 4/5. This summary is based on subtitles only; visual content was not analyzed.",
            meta.FilteredContentSummary);
        Assert.DoesNotContain("smoking", meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cigarette", meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("spoiler", meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        // Existing description/counts/method unchanged.
        Assert.Contains("subtitles + LLM", meta.Description);
        Assert.Contains("no vision analysis", meta.Description);
        Assert.Equal(3, meta.Counts!.Skip);
        Assert.Equal(0, meta.Counts.Mute);
        Assert.True(meta.Method!.Llm);
        Assert.False(meta.Method.Vision);
    }

    [Fact]
    public async Task ActualAssembledDraft_MapsToPublishJson_WithSummaryAndMetaPreserved()
    {
        var reply = """
            [
              {"startMs":10000,"endMs":700000,"category":"violence","subcategory":"violence","severity":4,"label":"fight scene","action":"skip"},
              {"startMs":800000,"endMs":810000,"category":"sexNudity","subcategory":"nudity","severity":3,"label":"nude scene","action":"skip"}
            ]
            """;
        var syntheticItem = new GenerationItemInfo(
            "item1", "Synthetic Fixture Movie", 2026, "movie", 5_000_000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = "990000001",
                ["Imdb"] = "tt990000001"
            });
        var store = NewLlmConfigStore();
        var pipeline = NewLlmPipeline(store, new FakeSubtitleAcquisition(TestSrt), reply, syntheticItem);

        var result = await RunStages(pipeline, store, ["language", "violence", "sexNudity"]);
        var draft = result.Document;

        var ok = CommunityIngestMapper.TryBuildIngestDocument(
            result.DraftJson, syntheticItem, out var publishJson, out var error);

        Assert.True(ok, error);
        Assert.Null(error);
        using var parsed = JsonDocument.Parse(publishJson);
        var root = parsed.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("pending-ingest", root.GetProperty("filterId").GetString());
        var work = root.GetProperty("work");
        Assert.Equal("Synthetic Fixture Movie", work.GetProperty("title").GetString());
        Assert.Equal(990000001, work.GetProperty("tmdbId").GetInt32());
        Assert.True(work.GetProperty("tmdbId").GetInt32() >= 990000000);
        Assert.Equal("movie", work.GetProperty("mediaType").GetString());
        Assert.Equal("tt990000001", work.GetProperty("imdbId").GetString());
        Assert.Equal("theatrical", root.GetProperty("edition").GetProperty("name").GetString());

        var meta = root.GetProperty("meta");
        var summary = meta.GetProperty("filteredContentSummary").GetString();
        Assert.False(string.IsNullOrWhiteSpace(summary));
        Assert.True(summary!.Length <= 600);
        Assert.Equal(draft.Meta!.FilteredContentSummary, summary);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language, and skipping 1 segment involving nudity and 2 segments involving violence. The highest recorded severity is 4/5. This summary is based on subtitles only; visual content was not analyzed.",
            summary);
        // Existing meta fields intact through mapping.
        Assert.Equal(draft.Meta.Description, meta.GetProperty("description").GetString());
        Assert.Equal(2, meta.GetProperty("counts").GetProperty("mute").GetInt32());
        Assert.Equal(3, meta.GetProperty("counts").GetProperty("skip").GetInt32());
        Assert.False(meta.GetProperty("method").GetProperty("vision").GetBoolean());
        Assert.True(meta.GetProperty("method").GetProperty("subtitles").GetBoolean());
        Assert.True(meta.GetProperty("method").GetProperty("llm").GetBoolean());
        Assert.Equal("test-model", meta.GetProperty("method").GetProperty("model").GetString());
        Assert.Equal(draft.Entries.Count, root.GetProperty("entries").GetArrayLength());

        // Manual revision publish uses the same mapper with a filterId override
        // and keeps the summary and meta fields unchanged.
        var okRevision = CommunityIngestMapper.TryBuildIngestDocument(
            result.DraftJson, syntheticItem, out var revisionJson, out _,
            filterIdOverride: "flt_synthetic-fixture-movie_2026");
        Assert.True(okRevision);
        using var revisionParsed = JsonDocument.Parse(revisionJson);
        Assert.Equal("flt_synthetic-fixture-movie_2026",
            revisionParsed.RootElement.GetProperty("filterId").GetString());
        Assert.Equal(summary,
            revisionParsed.RootElement.GetProperty("meta").GetProperty("filteredContentSummary").GetString());
    }

    private const string LegacyConfirmEntryJson =
        "{\"startMs\":10000,\"endMs\":20000,\"recommendedAction\":\"skip\",\"category\":\"violence\"," +
        "\"subcategory\":\"violence\",\"severity\":4,\"label\":\"fight scene\"}";

    private static void WriteLegacyConfirmArtifact(
        string workDir, int confirmed, int dropped, int unverified, bool includeWindowsAnalyzed = false)
    {
        var extra = includeWindowsAnalyzed ? ",\"windowsAnalyzed\":0" : string.Empty;
        var json = "{\"entries\":[" + LegacyConfirmEntryJson + "]," +
            $"\"confirmed\":{confirmed},\"dropped\":{dropped},\"unverified\":{unverified}," +
            "\"confirmedEntries\":[]" + extra + "}";
        File.WriteAllText(Path.Combine(workDir, "vision-confirm.json"), json);
    }

    private static void WriteSweepArtifacts(
        string workDir, bool includeStats, bool includeHits = true,
        int summaryEvidenceSheets = 0, int sheetsAnalyzed = 1)
    {
        File.WriteAllText(Path.Combine(workDir, "vision-sweep.json"), "[" + LegacyConfirmEntryJson + "]");
        File.WriteAllText(Path.Combine(workDir, "sweep-hits.json"), includeHits
            ? "[{\"startMs\":12000,\"endMs\":16000,\"type\":\"violence\",\"confidence\":0.9," +
              "\"description\":\"synthetic hit\"}]"
            : "[]");
        if (includeStats)
        {
            File.WriteAllText(Path.Combine(workDir, "vision-sweep-stats.json"),
                $"{{\"sheetsTotal\":1,\"sheetsAnalyzed\":{sheetsAnalyzed},\"sheetsFailed\":0," +
                $"\"summaryEvidenceSheets\":{summaryEvidenceSheets}}}");
        }
    }

    /// <summary>
    /// Drives the REAL runner over a job whose earlier stages are persisted as
    /// completed checkpoints (the resume flow), with seeded vision artifacts,
    /// and returns the assembled draft.
    /// </summary>
    private async Task<FilterDocument> RunResumedAssembleAsync(
        string label, Action<string> seedWorkDir)
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            store, Dir);
        var job = Enqueue(queue, pipeline);
        var workDir = Path.Combine(Dir, "jobs", job.JobId);
        Directory.CreateDirectory(workDir);
        seedWorkDir(workDir);

        var completedStages = pipeline.Stages
            .Where(s => s.StageId != "assemble-draft")
            .Select(s => new GenerationStageState(
                s.StageId, GenerationStageStatus.Completed,
                "completed before upgrade (" + label + ")", DateTimeOffset.UnixEpoch))
            .ToList();
        queue.Update(job with { Stages = completedStages, UpdatedUtc = DateTimeOffset.UnixEpoch });

        await NewRunner(queue, pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);
        Assert.True(File.Exists(finished.DraftPath));
        return JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(finished.DraftPath!))!;
    }

    [Fact]
    public async Task Resume_LegacyConfirmCheckpointWithPositiveDecision_OmitsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("legacy-confirm-positive", workDir =>
            WriteLegacyConfirmArtifact(workDir, confirmed: 1, dropped: 0, unverified: 0));

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
    }

    [Fact]
    public async Task Resume_LegacyConfirmCheckpointWithoutPositiveEvidence_KeepsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("legacy-confirm-unverified", workDir =>
            WriteLegacyConfirmArtifact(workDir, confirmed: 0, dropped: 0, unverified: 1));

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_ModernConfirmCheckpointWithExplicitZeroAndPositiveDecision_UsesNeutralLimitation()
    {
        // Explicit windowsAnalyzed = 0 stays authoritative for VERIFIED
        // analysis, but persisted confirm/drop decisions prove the vision stage
        // influenced the recommendations, so neither verified-vision nor
        // subtitle-only wording is truthful.
        var doc = await RunResumedAssembleAsync("modern-confirm-zero", workDir =>
            WriteLegacyConfirmArtifact(
                workDir, confirmed: 1, dropped: 0, unverified: 0, includeWindowsAnalyzed: true));

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_ModernConfirmCheckpointWithExplicitZeroAndNoDecisionChange_KeepsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("modern-confirm-zero-no-change", workDir =>
            WriteLegacyConfirmArtifact(
                workDir, confirmed: 0, dropped: 0, unverified: 1, includeWindowsAnalyzed: true));

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_ModernConfirmCheckpointWithExplicitZeroAndDroppedDecision_UsesNeutralLimitation()
    {
        var doc = await RunResumedAssembleAsync("modern-confirm-zero-dropped", workDir =>
            WriteLegacyConfirmArtifact(
                workDir, confirmed: 0, dropped: 1, unverified: 0, includeWindowsAnalyzed: true));

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_LegacySweepCheckpointWithPersistedHits_OmitsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("legacy-sweep-hits", workDir =>
            WriteSweepArtifacts(workDir, includeStats: false));

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
    }

    [Fact]
    public async Task Resume_LegacySweepCheckpointWithEmptyHits_KeepsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("legacy-sweep-empty", workDir =>
            WriteSweepArtifacts(workDir, includeStats: false, includeHits: false));

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_ModernSweepStatsExplicitZero_DoesNotUseLegacyHitFallback()
    {
        var doc = await RunResumedAssembleAsync("modern-sweep-zero", workDir =>
            WriteSweepArtifacts(workDir, includeStats: true, summaryEvidenceSheets: 0));

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Resume_ModernSweepStatsWithSummaryEvidence_OmitsSubtitleOnlyLimitation()
    {
        var doc = await RunResumedAssembleAsync("modern-sweep-evidence", workDir =>
            WriteSweepArtifacts(workDir, includeStats: true, summaryEvidenceSheets: 1));

        Assert.Equal(
            "The filter recommends skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
    }
}
