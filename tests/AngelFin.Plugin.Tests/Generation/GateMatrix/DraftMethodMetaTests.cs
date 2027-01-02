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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>
/// §3.4 method disclosure must reflect what actually ran: configured vision
/// toggles are not the same as vision analysis. On an item without trickplay
/// sheets the vision stages short-circuit, so the draft must NOT claim vision
/// (reported live 2026-12-15: a Titanic draft with no trickplay said
/// vision/visionConfirm/visionSweep=true and the community review queue
/// showed "vision confirmed").
/// </summary>
public sealed class DraftMethodMetaTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (5_000, 6_500, "Get out of my way, damn it"));

    /// <summary>Answers every chat/vision request with an empty JSON array.</summary>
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

    /// <summary>Answers vision requests with a valid empty sweep result and text requests with [].</summary>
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

    /// <summary>Answers vision requests with a fixed reply and text requests with [].</summary>
    private sealed class SweepReplyHandler : HttpMessageHandler
    {
        private readonly string _visionReply;

        public SweepReplyHandler(string visionReply) => _visionReply = visionReply;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var reply = body.Contains("\"image_url\"", StringComparison.Ordinal)
                ? _visionReply
                : "[]";
            var envelope = "{\"choices\":[{\"message\":{\"content\":"
                + JsonSerializer.Serialize(reply) + "}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Answers text classification with one violence [REVIEW] candidate and
    /// vision requests with a caller-supplied reply.
    /// </summary>
    private sealed class ConfirmReplyHandler : HttpMessageHandler
    {
        private readonly string _visionReply;

        public ConfirmReplyHandler(string visionReply) => _visionReply = visionReply;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var reply = body.Contains("\"image_url\"", StringComparison.Ordinal)
                ? _visionReply
                : "[{\"startMs\":10000,\"endMs\":20000,\"category\":\"violence\",\"subcategory\":\"violence\",\"severity\":4,\"label\":\"fight scene\",\"action\":\"skip\"}]";
            var envelope = "{\"choices\":[{\"message\":{\"content\":"
                + JsonSerializer.Serialize(reply) + "}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Answers text classification with one violence [REVIEW] candidate and
    /// vision requests with a confident confirmation verdict.
    /// </summary>
    private sealed class ConfirmVerdictHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var reply = body.Contains("\"image_url\"", StringComparison.Ordinal)
                ? "{\"nudity\":false,\"sexual\":false,\"violence\":true,\"confidence\":0.9}"
                : "[{\"startMs\":10000,\"endMs\":20000,\"category\":\"violence\",\"subcategory\":\"violence\",\"severity\":4,\"label\":\"fight scene\",\"action\":\"skip\"}]";
            var envelope = "{\"choices\":[{\"message\":{\"content\":"
                + JsonSerializer.Serialize(reply) + "}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>Text classification returns []; every vision request fails with HTTP 500.</summary>
    private sealed class FailingVisionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            if (body.Contains("\"image_url\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("boom", Encoding.UTF8, "text/plain")
                });
            }

            const string envelope = "{\"choices\":[{\"message\":{\"content\":\"[]\"}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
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

    private static GenerationPipeline NewLlmPipeline(
        GenerationConfigStore store, string dataDir, ISubtitleAcquisitionService subtitles,
        HttpMessageHandler? handler = null)
    {
        var llm = new LlmChatClient(new HttpClient(handler ?? new EmptyArrayHandler()));
        var trickplay = new TrickplaySheetReader();
        return new GenerationPipeline(
            subtitles,
            new FakeItemProvisioner(MovieItem()),
            trickplay,
            new SceneMergeService(),
            llm,
            new VisionConfirmService(trickplay, llm),
            new VisionSweepService(trickplay, llm),
            store,
            dataDir,
            NullLogger<GenerationPipeline>.Instance);
    }

    private async Task<FilterDocument> RunAllStages(GenerationPipeline pipeline, GenerationConfigStore store)
    {
        var job = new GenerationJob(
            "job-meta", "item1", null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-meta");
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
        Assert.True(File.Exists(draftPath));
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
    public async Task Draft_WithoutTrickplay_DoesNotClaimVision()
    {
        var store = NewLlmConfigStore();
        var pipeline = NewLlmPipeline(store, Dir, new FakeSubtitleAcquisition(TestSrt));

        var doc = await RunAllStages(pipeline, store);

        var method = Assert.IsType<FilterMethod>(doc.Meta!.Method);
        Assert.False(method.Vision, "no trickplay sheets → no vision stage ran");
        Assert.False(method.VisionConfirm);
        Assert.False(method.VisionSweep);
        Assert.True(method.Llm, "LLM classification stage did run");
        Assert.True(method.Subtitles);
        Assert.Contains("no vision analysis", doc.Meta.Description);
        Assert.DoesNotContain("+ vision", doc.Meta.Description);
    }

    [Fact]
    public async Task Draft_WithTrickplay_ClaimsOnlyVisionStagesThatActuallyScanned()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore();
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepEmptyHitsHandler());

        var doc = await RunAllStages(pipeline, store);

        var method = Assert.IsType<FilterMethod>(doc.Meta!.Method);
        Assert.True(method.Vision);
        // Confirm had no [REVIEW] window to scan (LLM returned no candidates) —
        // scanned nothing means it did not run. Sweep analyzed one sheet.
        Assert.False(method.VisionConfirm);
        Assert.True(method.VisionSweep);
        Assert.False(doc.Meta.Analysis!.Vision!.ConfirmRan);
        Assert.True(doc.Meta.Analysis.Vision.SweepRan);
        Assert.True(doc.Meta.Analysis.Vision.SheetsAvailable);
        Assert.Equal(64, doc.Meta.Analysis.Vision.FramesScanned);
        Assert.DoesNotContain("no vision analysis", doc.Meta.Description);
    }

    [Fact]
    public async Task Draft_WithTrickplay_NoUsableVisionAnalysis_KeepsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore();
        // Send genuinely unparseable garbage (bare "[]" is now a valid 0-hit sweep response).
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler("unparseable garbage response"));

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. This summary is based on subtitles only; visual content was not analyzed.",
            doc.Meta!.FilteredContentSummary);
        Assert.Contains("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Draft_WithTrickplay_ValidEmptySweepReply_OmitsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepEmptyHitsHandler());

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var sweepStats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, sweepStats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Theory]
    [InlineData("{\"hits\":null,\"errors\":[]}")]
    [InlineData("{\"error\":{\"message\":\"image unavailable\",\"hits\":[]}}")]
    [InlineData("{hits: null, errors: []}")]
    [InlineData("{\"error\":\"image unavailable\",\"hits\":[]}")]
    [InlineData("{\"hits\":[],\"error\":\"image unavailable\"}")]
    [InlineData("{hits: [], error: \"image unavailable\"}")]
    [InlineData("{error: \"image unavailable\", hits: []}")]
    [InlineData("{\"errors\":[\"image unavailable\"],\"hits\":[]}")]
    [InlineData("{errors: [\"image unavailable\"], hits: []}")]
    [InlineData("{hits: [], errors: [\"image unavailable\"]}")]
    public async Task Draft_SweepOnlyNonEvidenceReply_KeepsSubtitleOnlyLimitation(string visionReply)
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(visionReply));

        var doc = await RunAllStages(pipeline, store);

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        // Legacy status accounting stays on the pre-feature path (parity with
        // main); only the separate summary evidence count stays zero.
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Theory]
    [InlineData("{\"hits\":[null],\"example\":{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}}")]
    [InlineData("{hits: [[null, {\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]]}")]
    public async Task Draft_SweepReplyWithUntrustedHit_KeepsVisionDerivedEntryAndUsesNeutralLimitation(
        string visionReply)
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(visionReply));

        var doc = await RunAllStages(pipeline, store);

        var visionEntry = Assert.Single(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal("violence", visionEntry.Category);
        Assert.Equal("skip", visionEntry.RecommendedAction);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyWrappedHit_KeepsFinalEntryAndUsesNeutralVerificationLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                "{\"result\":{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}}"));

        var doc = await RunAllStages(pipeline, store);

        var visionEntry = Assert.Single(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal("violence", visionEntry.Category);
        Assert.Equal("violence", visionEntry.Subcategory);
        Assert.Equal("skip", visionEntry.RecommendedAction);
        Assert.Equal(0, visionEntry.StartMs);
        Assert.Equal(7000, visionEntry.EndMs);
        Assert.Equal("[VISION v0.90] test", visionEntry.Label);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyValidHitsReply_OmitsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                "{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"fight\"}]}"));

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(1, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyZeroCandidates_KeepsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(store, Dir, new FakeSubtitleAcquisition(TestSrt));

        var doc = await RunAllStages(pipeline, store);

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Draft_AllVisionRequestsFail_KeepsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new FailingVisionHandler());

        var doc = await RunAllStages(pipeline, store);

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Draft_ConfirmOnlyConfirmedVerdict_OmitsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new ConfirmVerdictHandler());

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"error\":\"image unavailable\"}")]
    [InlineData("{not a verdict}")]
    [InlineData("plain prose with no braces")]
    [InlineData("{no_nudity: false}")]
    [InlineData("{error: \"Image unavailable; expected violence: false\"}")]
    [InlineData("{\"error\":\"image unavailable\",\"violence\":false}")]
    [InlineData("{\"errors\":[\"image unavailable\"],\"violence\":false}")]
    [InlineData("{errors: [\"image unavailable\"], violence: false}")]
    [InlineData("{violence: false, errors: [\"image unavailable\"]}")]
    public async Task Draft_ConfirmOnlyNonVerdictReply_KeepsSubtitleOnlyLimitation(
        string visionReply)
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new ConfirmReplyHandler(visionReply));

        var doc = await RunAllStages(pipeline, store);

        Assert.Contains("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(0, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyConfidenceOnlyReply_DropsLegacyCandidateAndUsesNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new ConfirmReplyHandler("{\"confidence\":0.9}"));

        var doc = await RunAllStages(pipeline, store);

        Assert.DoesNotContain(doc.Entries, e => e.Category == "violence");
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(0, artifact.RootElement.GetProperty("confirmed").GetInt32());
        Assert.Equal(1, artifact.RootElement.GetProperty("dropped").GetInt32());
        Assert.Equal(0, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Theory]
    [InlineData("{\"nudity\":false,\"sexual\":false,\"violence\":false,\"confidence\":0.9}")]
    [InlineData("{\"nudity\":true,\"sexual\":false,\"violence\":false,\"confidence\":0.4}")]
    public async Task Draft_ConfirmOnlyRecognizableVerdict_OmitsSubtitleOnlyLimitation(
        string visionReply)
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new ConfirmReplyHandler(visionReply));

        var doc = await RunAllStages(pipeline, store);

        Assert.DoesNotContain("subtitles only", doc.Meta!.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(1, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyLoneSurrogateReply_CompletesWithLegacyCandidateAndNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt),
            new ConfirmReplyHandler("""
                {"error":"\uD800","violence":true,"confidence":0.9}
                """));

        var doc = await RunAllStages(pipeline, store);

        var violence = Assert.Single(doc.Entries, e => e.Category == "violence");
        Assert.Equal("skip", violence.RecommendedAction);
        Assert.Equal("fight scene", violence.Label);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(1, artifact.RootElement.GetProperty("confirmed").GetInt32());
        Assert.Equal(0, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyLoneSurrogateDropReply_CompletesWithEntryDroppedAndNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt),
            new ConfirmReplyHandler("""
                {"error":"\uD800","violence":false,"confidence":0.9}
                """));

        var doc = await RunAllStages(pipeline, store);

        Assert.DoesNotContain(doc.Entries, e => e.Category == "violence");
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("visual content was not analyzed", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(0, artifact.RootElement.GetProperty("confirmed").GetInt32());
        Assert.Equal(1, artifact.RootElement.GetProperty("dropped").GetInt32());
        Assert.Equal(0, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyMalformedWrapperEscapedErrorReply_CompletesWithLegacyCandidateAndNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt),
            new ConfirmReplyHandler("""{violence: true, confidence: 0.9, "\u0065rror": "image unavailable"}"""));

        var doc = await RunAllStages(pipeline, store);

        var violence = Assert.Single(doc.Entries, e => e.Category == "violence");
        Assert.Equal("skip", violence.RecommendedAction);
        Assert.Equal("fight scene", violence.Label);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        Assert.DoesNotContain("subtitles only", doc.Meta.FilteredContentSummary!, StringComparison.OrdinalIgnoreCase);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(1, artifact.RootElement.GetProperty("confirmed").GetInt32());
        Assert.Equal(0, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyMalformedWrapperEscapedErrorReply_KeepsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt),
            new SweepReplyHandler("""{hits: [], "\u0065rrors": ["image unavailable"]}"""));

        var doc = await RunAllStages(pipeline, store);

        Assert.DoesNotContain(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. This summary is based on subtitles only; visual content was not analyzed.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_ConfirmOnlyValidUnicodeVerdict_OmitsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: true, visionSweep: false);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt),
            new ConfirmReplyHandler("""{"caf\u00e9 \uD83D\uDE00":1,"violence":true,"confidence":0.9}"""));

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5.",
            doc.Meta!.FilteredContentSummary);
        using var artifact = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-confirm.json")));
        Assert.Equal(1, artifact.RootElement.GetProperty("windowsAnalyzed").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyLoneSurrogateErrorReply_CompletesWithLegacyCandidateAndNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                """{"error":"\uD800","hits":[{"row":1,"col":1,"type":"violence","confidence":0.9,"desc":"test"}]}"""));

        var doc = await RunAllStages(pipeline, store);

        var visionEntry = Assert.Single(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal(0, visionEntry.StartMs);
        Assert.Equal(7000, visionEntry.EndMs);
        Assert.Equal("[VISION v0.90] test", visionEntry.Label);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyLoneSurrogateInIsolatedArrayFallback_CompletesWithLegacyCandidateAndNeutralLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                "{hits: [{\"row\":1,\"col\":1,\"type\":\"\\uD800\",\"confidence\":0.9,\"desc\":\"test\"}, {\"row\":2,\"col\":2,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"fight\"}]}"));

        var doc = await RunAllStages(pipeline, store);

        var visionEntry = Assert.Single(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal(34000, visionEntry.StartMs);
        Assert.Equal(43000, visionEntry.EndMs);
        Assert.Equal("[VISION v0.90] fight", visionEntry.Label);
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language and skipping 1 segment involving violence. The highest recorded severity is 4/5. Visual analysis could not be verified.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyLoneSurrogateInDirectHitType_CompletesWithSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                """{"hits":[{"row":1,"col":1,"type":"\uD800","confidence":0.9,"desc":"test"}]}"""));

        var doc = await RunAllStages(pipeline, store);

        Assert.DoesNotContain(doc.Entries, e => e.Provenance?.Source == "vision-sweep");
        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5. This summary is based on subtitles only; visual content was not analyzed.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }

    [Fact]
    public async Task Draft_SweepOnlyValidUnicodeSweepReply_OmitsSubtitleOnlyLimitation()
    {
        WriteTrickplay();
        var store = NewLlmConfigStore(visionConfirm: false, visionSweep: true);
        var pipeline = NewLlmPipeline(
            store, Dir, new FakeSubtitleAcquisition(TestSrt), new SweepReplyHandler(
                """{"caf\u00e9 \uD83D\uDE00":1,"hits":[]}"""));

        var doc = await RunAllStages(pipeline, store);

        Assert.Equal(
            "The filter recommends muting 2 instances of strong language. The highest recorded severity is 2/5.",
            doc.Meta!.FilteredContentSummary);
        using var stats = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Dir, "job-meta", "vision-sweep-stats.json")));
        Assert.Equal(1, stats.RootElement.GetProperty("sheetsAnalyzed").GetInt32());
        Assert.Equal(0, stats.RootElement.GetProperty("sheetsFailed").GetInt32());
        Assert.Equal(1, stats.RootElement.GetProperty("summaryEvidenceSheets").GetInt32());
    }
}
