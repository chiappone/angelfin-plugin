using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

/// <summary>
/// Whole-movie sweep tests (PLG-100a): lenient per-hit regex parsing
/// (unescaped quotes, trailing prose, clamps, empty vs garbage), absolute
/// timestamp math on a NON-default 8x8/4000 ms grid, prompt adaptation to the
/// actual geometry, sheet-failure resilience, and the hits→entries
/// merge/dup/pad/label rules. Geometry facts used throughout: 8x8 grid → 64
/// tiles per sheet; 4000 ms interval → tile t covers [t*4000, (t+1)*4000).
/// </summary>
public sealed class VisionSweepServiceTests : IDisposable
{
    private const string Endpoint = "http://llm.local/v1";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "angelfin-vision-sweep-" + Guid.NewGuid().ToString("N"));

    public VisionSweepServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static VisionSweepService CreateService(FakeVisionHandler handler)
    {
        var chat = new LlmChatClient(new HttpClient(handler));
        return new VisionSweepService(new TrickplaySheetReader(), chat);
    }

    private static VisionSweepHit Hit(long startMs, string type, double confidence, string desc) =>
        new(startMs, startMs + 4000, type, confidence, desc);

    // ------------------------------------------------------------------ //
    // SweepAsync: absolute timestamps, parsing, clamps, resilience       //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Sweep_ComputesAbsoluteTimestamps_FromActualGeometry()
    {
        // 8x8 grid / 4000 ms — a 10x10/5000 ms assumption would place every
        // hit at a different (wrong) time.
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var handler = new FakeVisionHandler();
        handler.Reply("""
            Some intro prose. Hits: {"hits": [
              {"row": 1, "col": 3, "type": "sexual", "confidence": 0.7, "desc": "intimate scene"},
              {"row": 8, "col": 8, "type": "nudity", "confidence": 0.8, "desc": "bare chest"}
            ]} trailing prose.
            """);
        handler.Reply("""{"hits": [{"row": 1, "col": 1, "type": "violence", "confidence": 0.9, "desc": "punch to face"}]}""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(3, hits.Count);
        // Sheet 0, row 1 col 3 → tile 0*64 + 0*8 + 2 = 2 → 8000..12000 ms.
        Assert.Equal(8000, hits[0].StartMs);
        Assert.Equal(12000, hits[0].EndMs);
        Assert.Equal("sexual", hits[0].Type);
        Assert.Equal(0.7, hits[0].Confidence);
        Assert.Equal("intimate scene", hits[0].Description);
        // Sheet 0, row 8 col 8 → tile 63 → 252000..256000 ms (a 10x10 grid
        // would put row 8 col 8 at tile 88 → 440000).
        Assert.Equal(252000, hits[1].StartMs);
        Assert.Equal(256000, hits[1].EndMs);
        // Sheet 1, row 1 col 1 → tile 1*64 + 0 = 64 → 256000..260000 ms.
        Assert.Equal(256000, hits[2].StartMs);
        Assert.Equal(260000, hits[2].EndMs);
        Assert.Equal("violence", hits[2].Type);
    }

    [Fact]
    public async Task Sweep_ClampsRowCol_Confidence_AndTruncatesDesc()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        var longDesc = new string('x', 80);
        handler.Reply("""{"hits": [{"row": 99, "col": 0, "type": "nudity", "confidence": 2.5, "desc": "LONG"}, {"row": 2, "col": 99, "type": "sexual", "confidence": 0.55, "desc": "SHORT"}]}"""
            .Replace("LONG", longDesc, StringComparison.Ordinal));
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(2, hits.Count);
        // row 99 → clamped to rows=8; col 0 → clamped to 1: tile = 7*8 + 0 = 56.
        Assert.Equal(56 * 4000, hits[0].StartMs);
        Assert.Equal(1.0, hits[0].Confidence); // 2.5 clamped to 1
        Assert.Equal(60, hits[0].Description.Length); // desc truncated to 60 chars
        // col 99 → clamped to cols=8: tile = 1*8 + 7 = 15.
        Assert.Equal(15 * 4000, hits[1].StartMs);
        Assert.Equal(0.55, hits[1].Confidence);
    }

    [Fact]
    public async Task SweepWithStats_CountsUnparseableRepliesAsFailed()
    {
        // A reasoning model that exhausts max_tokens returns empty content:
        // the sheet never really got analyzed and must NOT read as "0 hits".
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var handler = new FakeVisionHandler();
        handler.Reply(string.Empty); // empty content → unparseable → failed
        handler.Reply("""{"hits": []}"""); // genuine "none" → analyzed
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(result.Hits);
        Assert.Equal(2, result.SheetsTotal);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(1, result.SheetsFailed);
        Assert.Equal(1, result.SummaryEvidenceSheets);
    }

    [Theory]
    [InlineData("{\"hits\":null,\"errors\":[]}")]
    [InlineData("{\"error\":{\"message\":\"image unavailable\",\"hits\":[]}}")]
    [InlineData("{hits: null, errors: []}")]
    public async Task SweepWithStats_UnrelatedOrNestedEmptyArray_KeepsLegacyStatsButIsNotSummaryEvidence(string reply)
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply(reply);
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(result.Hits);
        Assert.Equal(1, result.SheetsTotal);
        // Legacy status accounting stays on the pre-feature path: the lenient
        // parser sees a hits key plus an empty array and counts the sheet as
        // parsed/analyzed (same as main). Summary disclosure is separate.
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Theory]
    [InlineData("{\"error\":\"image unavailable\",\"hits\":[]}")]
    [InlineData("{\"hits\":[],\"error\":\"image unavailable\"}")]
    [InlineData("{hits: [], error: \"image unavailable\"}")]
    [InlineData("{error: \"image unavailable\", hits: []}")]
    [InlineData("{errors: [\"image unavailable\"], hits: []}")]
    [InlineData("{hits: [], errors: [\"image unavailable\"]}")]
    [InlineData("{\"errors\":[\"image unavailable\"],\"hits\":[]}")]
    public async Task SweepWithStats_ErrorReplyWithEmptyHitsArray_KeepsLegacyStatsButIsNotSummaryEvidence(string reply)
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply(reply);
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(result.Hits);
        Assert.Equal(1, result.SheetsTotal);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_SiblingExampleOutsideHitsArray_KeepsLegacyHitButIsNotSummaryEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("{\"hits\":[null],\"example\":{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}}");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        // Base lenient parser behaviour (unchanged): the example object matches
        // the per-hit regex and remains a candidate.
        var hit = Assert.Single(result.Hits);
        Assert.Equal(0, hit.StartMs);
        Assert.Equal(4000, hit.EndMs);
        Assert.Equal("violence", hit.Type);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_NestedArrayHit_KeepsLegacyCandidateButIsNotSummaryEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("{hits: [[null, {\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]]}");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        // Base lenient parser behaviour (unchanged): the nested hit object
        // matches the per-hit regex and remains a candidate.
        var hit = Assert.Single(result.Hits);
        Assert.Equal(0, hit.StartMs);
        Assert.Equal(4000, hit.EndMs);
        Assert.Equal("violence", hit.Type);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_WrappedHit_PreservesCandidateTimestampsAndLegacyStatsWithoutSummaryEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("{\"result\":{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}}");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(0, hit.StartMs);
        Assert.Equal(4000, hit.EndMs);
        Assert.Equal("violence", hit.Type);
        Assert.Equal(0.9, hit.Confidence);
        Assert.Equal("test", hit.Description);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);

        var entry = Assert.Single(service.HitsToEntries(set, result.Hits, Array.Empty<FilterEntry>()));
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(7000, entry.EndMs);
        Assert.Equal("[VISION v0.90] test", entry.Label);
    }

    [Theory]
    [InlineData("{\"hits\":[]}")]
    [InlineData("{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    [InlineData("{hits: [{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    public async Task SweepWithStats_ValidSweepResult_CountsAsSummaryEvidence(string reply)
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply(reply);
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(1, result.SummaryEvidenceSheets);
    }

    [Theory]
    [InlineData("{\"hits\":[]}", true)]
    [InlineData("{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}", true)]
    [InlineData("{hits: [{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}", true)]
    [InlineData("{hits: [], notes: \"none\"}", true)]
    [InlineData("{\"error\":\"image unavailable\",\"hits\":[]}", false)]
    [InlineData("{\"hits\":[],\"error\":\"image unavailable\"}", false)]
    [InlineData("{hits: [], error: \"image unavailable\"}", false)]
    [InlineData("{error: \"image unavailable\", hits: []}", false)]
    [InlineData("{\"errors\":[\"image unavailable\"],\"hits\":[]}", false)]
    [InlineData("{\"hits\":[null],\"example\":{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}}", false)]
    [InlineData("{hits: [[null, {\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]]}", false)]
    [InlineData("{\"hits\":[null,{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}", true)]
    [InlineData("{\"hits\":[\"{\\\"row\\\":1,\\\"col\\\":1,\\\"type\\\":\\\"violence\\\",\\\"confidence\\\":0.9,\\\"desc\\\":\\\"test\\\"}\"]}", false)]
    [InlineData("{\"error\":\"image unavailable\",\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}", false)]
    [InlineData("{\"hits\":null,\"errors\":[]}", false)]
    [InlineData("{\"error\":{\"message\":\"image unavailable\",\"hits\":[]}}", false)]
    [InlineData("""{hits: [], "\u0065rrors": ["image unavailable"]}""", false)]
    [InlineData("""{hits: [{"row":1,"col":1,"type":"violence","confidence":0.9,"desc":"test"}], "\u0065rror": "image unavailable"}""", false)]
    [InlineData("""{hits: [], "\u0065rrors": []}""", true)]
    [InlineData("""{hits: [], error: null}""", true)]
    [InlineData("""{hits: [], "\uD800": 1}""", false)]
    public void HasRecognizableSweepResult_ValidatesRootErrorsAndDirectResultElements(
        string reply, bool expected)
    {
        Assert.Equal(expected, VisionSweepService.HasRecognizableSweepResult(reply));
    }

    [Theory]
    [InlineData("{\"error\":\"\\uD800\",\"hits\":[]}")]
    [InlineData("{\"error\":\"\\uD800\",\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    [InlineData("{\"note\":\"\\uD800\",\"hits\":[]}")]
    [InlineData("{\"note\":\"\\uD800\",\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    [InlineData("{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"\\uD800\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    [InlineData("{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\",\"\\uD800\":1}]}")]
    [InlineData("{\"\\uD800\":1,\"hits\":[]}")]
    [InlineData("{hits: [{\"row\":1,\"col\":1,\"type\":\"\\uD800\",\"confidence\":0.9,\"desc\":\"test\"}, {\"row\":2,\"col\":2,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"fight\"}]}")]
    [InlineData("{hits: [{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"\\uD800\"}]}")]
    [InlineData("{hits: [{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\",\"\\uD800\":1}]}")]
    public void HasRecognizableSweepResult_MalformedUnicode_FailsClosedWithoutThrowing(string reply)
    {
        Assert.False(VisionSweepService.HasRecognizableSweepResult(reply));
    }

    [Theory]
    [InlineData("{\"caf\\u00e9 \\uD83D\\uDE00\":1,\"hits\":[]}")]
    [InlineData("{\"note\":\"caf\\u00e9 \\uD83D\\uDE00\",\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"test\"}]}")]
    [InlineData("{\"hits\":[{\"row\":1,\"col\":1,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"caf\\u00e9 \\uD83D\\uDE00\"}]}")]
    public void HasRecognizableSweepResult_ValidUnicode_CountsAsEvidence(string reply)
    {
        Assert.True(VisionSweepService.HasRecognizableSweepResult(reply));
    }

    [Fact]
    public async Task SweepWithStats_LoneSurrogateInIgnoredErrorField_CompletesWithLegacyCandidateAndZeroEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"error":"\uD800","hits":[{"row":1,"col":1,"type":"violence","confidence":0.9,"desc":"test"}]}""");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(0, hit.StartMs);
        Assert.Equal(4000, hit.EndMs);
        Assert.Equal("violence", hit.Type);
        Assert.Equal("test", hit.Description);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_LoneSurrogateInIsolatedArrayFallback_CompletesWithLegacyCandidateAndZeroEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("{hits: [{\"row\":1,\"col\":1,\"type\":\"\\uD800\",\"confidence\":0.9,\"desc\":\"test\"}, {\"row\":2,\"col\":2,\"type\":\"violence\",\"confidence\":0.9,\"desc\":\"fight\"}]}");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(36000, hit.StartMs);
        Assert.Equal(40000, hit.EndMs);
        Assert.Equal("violence", hit.Type);
        Assert.Equal("fight", hit.Description);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_LoneSurrogateInDirectHitType_CompletesWithLegacyFailureStatusAndZeroEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"hits":[{"row":1,"col":1,"type":"\uD800","confidence":0.9,"desc":"test"}]}""");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(result.Hits);
        Assert.Equal(1, result.SheetsTotal);
        Assert.Equal(0, result.SheetsAnalyzed);
        Assert.Equal(1, result.SheetsFailed);
        Assert.Equal(0, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_MalformedUnicodeReply_DoesNotEraseEvidenceFromOtherReplies()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"error":"\uD800","hits":[{"row":1,"col":1,"type":"violence","confidence":0.9,"desc":"sheet zero"}]}""");
        handler.Reply("""{"hits":[{"row":1,"col":1,"type":"violence","confidence":0.9,"desc":"sheet one"}]}""");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(2, result.Hits.Count);
        Assert.Equal(0, result.Hits[0].StartMs);
        Assert.Equal(64 * 4000, result.Hits[1].StartMs);
        Assert.Equal(2, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(1, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task SweepWithStats_ValidUnicodeInIgnoredField_CountsAsSummaryEvidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"caf\u00e9 \uD83D\uDE00":1,"hits":[]}""");
        var service = CreateService(handler);

        var result = await service.SweepWithStatsAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(result.Hits);
        Assert.Equal(1, result.SheetsAnalyzed);
        Assert.Equal(0, result.SheetsFailed);
        Assert.Equal(1, result.SummaryEvidenceSheets);
    }

    [Fact]
    public async Task Sweep_GarbageReplyWithoutHitsKey_SkipsSheet_Continues()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var handler = new FakeVisionHandler();
        handler.Reply("Nothing objectionable in this grid at all."); // no "hits:" key → garbage
        handler.Reply("""{"hits": [{"row": 3, "col": 4, "type": "violence", "confidence": 0.9, "desc": "stabbing"}]}""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(2, handler.CallCount); // garbage sheet didn't abort the sweep
        var hit = Assert.Single(hits);
        // Sheet 1, row 3 col 4 → tile 64 + 2*8 + 3 = 83 → 332000 ms.
        Assert.Equal(83 * 4000, hit.StartMs);
        Assert.Equal("violence", hit.Type);
    }

    [Fact]
    public async Task Sweep_EmptyHitsArray_IsGenuineEmpty_NotGarbage()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"hits": []}""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(hits); // parsed fine, zero hits — no exception, no skip
    }

    [Fact]
    public async Task Sweep_HitsKeyWithNoValidObjects_AndNoEmptyArray_IsGarbage()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""The hits: were many. But I cannot format JSON, sorry. row col type""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(hits); // garbage → sheet skipped, no throw
    }

    [Fact]
    public async Task Sweep_UnescapedQuotesAndTrailingProse_ParseLeniently()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        // Unescaped quotes inside desc and prose after the array — the TS
        // per-object regex still matches each hit object.
        handler.Reply("""
            Sure! Here is what I found:
            {"hits": [{"row": 1, "col": 1, "type": "nudity", "confidence": 0.8, "desc": "a "naked" person"},
                      {"row": 5, "col": 2, "type": "violence", "confidence": 0.91, "desc": "bloody fight"}]}
            Hope that helps! Let me know if you need more.
            """);
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(2, hits.Count);
        Assert.Equal(0, hits[0].StartMs); // tile 0
        // Legacy quirk: the per-object regex cuts desc at the first
        // unescaped quote — "a " is all that survives from "a "naked" person".
        Assert.Equal("a ", hits[0].Description);
        Assert.Equal(33 * 4000, hits[1].StartMs); // row 5 col 2 → tile 4*8+1 = 33 → 132000
        Assert.Equal("bloody fight", hits[1].Description);
    }

    [Fact]
    public async Task Sweep_ThinkBlockStripped_BeforeParsing()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        // The think block contains a decoy hits object; without stripping it
        // would produce a phantom hit at tile 0.
        handler.Reply("""
            <think>{"hits": [{"row": 1, "col": 1, "type": "violence", "confidence": 0.99, "desc": "decoy"}]} scanning...</think>
            {"hits": []}
            """);
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Empty(hits);
    }

    [Fact]
    public async Task Sweep_SheetHttpFailure_SkipsAndContinues()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 2);
        var handler = new FakeVisionHandler();
        handler.ReplyError(System.Net.HttpStatusCode.InternalServerError, "boom");
        handler.Reply("""{"hits": [{"row": 1, "col": 1, "type": "sexual", "confidence": 0.7, "desc": "kiss"}]}""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(2, handler.CallCount);
        var hit = Assert.Single(hits);
        Assert.Equal(64 * 4000, hit.StartMs); // sheet 1, tile 64
    }

    [Fact]
    public async Task Sweep_MissingSheetFile_SkipsThatSheet()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 128, sheetsOnDisk: 1); // 1.jpg absent
        var handler = new FakeVisionHandler();
        handler.Reply("""{"hits": []}""");
        var service = CreateService(handler);

        var hits = await service.SweepAsync(set, "m", Endpoint, "k", default);

        Assert.Equal(1, handler.CallCount); // sheet 1 never requested
        Assert.Empty(hits);
    }

    [Fact]
    public async Task Sweep_DegenerateOrMissingSet_ReturnsEmptyWithoutCalls()
    {
        var handler = new FakeVisionHandler();
        var service = CreateService(handler);

        Assert.Empty(await service.SweepAsync(null, "m", Endpoint, "k", default));
        Assert.Empty(await service.SweepAsync(
            new TrickplaySheetSet("x", "x", 10, 10, 5000, 100, Array.Empty<string>()), "m", Endpoint, "k", default));
        Assert.Empty(await service.SweepAsync(
            new TrickplaySheetSet("x", "x", 0, 10, 5000, 100, new[] { "0.jpg" }), "m", Endpoint, "k", default));

        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Sweep_PromptAdaptedToActualGeometry()
    {
        var set = VisionSheetFixture.CreateSet(_root, 8, 8, 4000, 64, sheetsOnDisk: 1);
        var handler = new FakeVisionHandler();
        handler.Reply("""{"hits": []}""");
        var service = CreateService(handler);

        await service.SweepAsync(set, "m", Endpoint, "k", default);

        var body = handler.LastBody;
        Assert.Contains("8 columns x 8 rows", body);      // not "10 columns x 10 rows"
        Assert.Contains("Each tile is 4 seconds", body);  // not "5 seconds"
        Assert.Contains("the grid covers 256 consecutive seconds", body); // 64 * 4 s, not 500
        Assert.Contains("\\u003C1-8\\u003E", body);        // row/col bounds follow the real grid
        Assert.Contains("Scan EVERY tile.", body);
        Assert.Contains("Answer ONLY JSON", body);
        // Prompt-internal quotes and angle brackets arrive JSON-escaped inside
        // the request body: System.Text.Json's default encoder writes content
        // quotes as \u0022 and HTML-sensitive chars (<, >) as \u003C / \u003E.
        Assert.Contains("\\u0022type\\u0022: \\u0022sexual\\u0022|\\u0022nudity\\u0022|\\u0022violence\\u0022", body);
        Assert.Contains("\"max_tokens\":2000", body);
        Assert.Contains("\"type\":\"image_url\"", body);
        Assert.DoesNotContain("10 columns x 10 rows", body);
        Assert.DoesNotContain("500 consecutive seconds", body);
    }

    // ------------------------------------------------------------------ //
    // HitsToEntries: merge / dup / pad / labels                          //
    // ------------------------------------------------------------------ //

    [Fact]
    public void HitsToEntries_MergesAdjacentTiles_IntoOneWindow()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());
        var hits = new[]
        {
            Hit(8000, "sexual", 0.7, "kissing"),
            Hit(12000, "nudity", 0.8, "bare skin"),
        };

        var entries = service.HitsToEntries(set, hits, Array.Empty<FilterEntry>());

        var entry = Assert.Single(entries);
        Assert.Equal(6000, entry.StartMs);           // 8000 - 2000 pad
        Assert.Equal(16000 + 3000, entry.EndMs);     // merged end + 3000 pad
        Assert.Equal("sexNudity", entry.Category);   // sexual+nudity both non-violence → merge
    }

    [Fact]
    public void HitsToEntries_MergesAcrossGapOfUpToTwoIntervals_Only()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());

        // Gap = 20000 - 12000 = 8000 = 2 * interval → mergeable.
        var merge = service.HitsToEntries(
            set, new[] { Hit(8000, "sexual", 0.7, "a"), Hit(20000, "sexual", 0.7, "b") }, Array.Empty<FilterEntry>());
        var merged = Assert.Single(merge);
        Assert.Equal(24000 + 3000, merged.EndMs);

        // Gap = 24000 - 12000 = 12000 > 8000 → two windows.
        var split = service.HitsToEntries(
            set, new[] { Hit(8000, "sexual", 0.7, "a"), Hit(24000, "sexual", 0.7, "b") }, Array.Empty<FilterEntry>());
        Assert.Equal(2, split.Count);
    }

    [Fact]
    public void HitsToEntries_ViolenceNeverMerges_WithNonViolence()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());
        var hits = new[]
        {
            Hit(8000, "sexual", 0.7, "kiss"),
            Hit(12000, "violence", 0.9, "fight"),
        };

        var entries = service.HitsToEntries(set, hits, Array.Empty<FilterEntry>());

        Assert.Equal(2, entries.Count);
        Assert.Equal("sexNudity", entries[0].Category);
        Assert.Equal("violence", entries[1].Category);
    }

    [Fact]
    public void HitsToEntries_LowConfidenceViolence_Ignored_SexualStillEmitted()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());

        Assert.Empty(service.HitsToEntries(
            set, new[] { Hit(8000, "violence", 0.59, "shove") }, Array.Empty<FilterEntry>()));

        var entries = service.HitsToEntries(
            set, new[] { Hit(8000, "sexual", 0.1, "dance"), Hit(12000, "violence", 0.6, "punch") }, Array.Empty<FilterEntry>());

        Assert.Equal(2, entries.Count); // sexual any confidence; violence at exactly 0.6 passes
        Assert.Equal("violence", entries[1].Category);
    }

    [Fact]
    public void HitsToEntries_DupCheckAgainstExisting_OverlappingSameCategory()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());
        var hits = new[] { Hit(8000, "sexual", 0.7, "kiss") }; // window [8000, 12000)

        // Same category overlapping within ±5000 → duplicate, skipped.
        var dup = VisionSheetFixture.Entry(0, 16000, "sexNudity", "llm entry");
        Assert.Empty(service.HitsToEntries(set, hits, new[] { dup }));

        // Different category (language) overlapping → NOT a duplicate.
        var language = VisionSheetFixture.Entry(0, 16000, "language", "swearing", "mute");
        var fromLanguage = service.HitsToEntries(set, hits, new[] { language });
        Assert.Single(fromLanguage);

        // Same category but too far away (existing ends 2000; window starts
        // 8000; 8000 > 2000 + 5000) → NOT a duplicate.
        var far = VisionSheetFixture.Entry(0, 2000, "sexNudity", "early scene");
        Assert.Single(service.HitsToEntries(set, hits, new[] { far }));
    }

    [Fact]
    public void HitsToEntries_PadsStartAndEnd_ClampingStartAtZero()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());

        var atZero = Assert.Single(service.HitsToEntries(
            set, new[] { Hit(0, "violence", 0.9, "opening fight") }, Array.Empty<FilterEntry>()));
        Assert.Equal(0, atZero.StartMs); // max(0, 0 - 2000)
        Assert.Equal(4000 + 3000, atZero.EndMs);

        var later = Assert.Single(service.HitsToEntries(
            set, new[] { Hit(8000, "violence", 0.9, "fight") }, Array.Empty<FilterEntry>()));
        Assert.Equal(6000, later.StartMs); // 8000 - 2000
        Assert.Equal(12000 + 3000, later.EndMs); // 12000 + 3000
    }

    [Fact]
    public void HitsToEntries_LabelsSeverityCategoriesAndProvenance()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());
        var hits = new[]
        {
            Hit(8000, "violence", 0.87, "bloodied fight"),
            Hit(40000, "sexual", 0.7, "passionate kiss"),
        };

        var entries = service.HitsToEntries(set, hits, Array.Empty<FilterEntry>());

        Assert.Equal(2, entries.Count);
        var violence = entries[0];
        Assert.Equal("violence", violence.Category);
        Assert.Equal("violence", violence.Subcategory);
        Assert.Equal(4, violence.Severity);
        Assert.Equal("skip", violence.RecommendedAction);
        Assert.Equal("[VISION v0.87] bloodied fight", violence.Label);
        Assert.Equal("vision-sweep", violence.Provenance!.Source);
        Assert.False(violence.Provenance.Reviewed);

        var sexual = entries[1];
        Assert.Equal("sexNudity", sexual.Category);
        Assert.Equal("sexual", sexual.Subcategory);
        Assert.Equal(3, sexual.Severity);
        Assert.Equal("warn", sexual.RecommendedAction); // unreviewed visual hits default to warn
        Assert.Equal("[REVIEW] passionate kiss (v0.70)", sexual.Label);
        Assert.Equal("vision-sweep", sexual.Provenance!.Source);
        Assert.False(sexual.Provenance.Reviewed);

        var autoSkip = service.HitsToEntries(set, hits, Array.Empty<FilterEntry>(), autoSkipConfirmed: true);
        Assert.Equal("skip", autoSkip[1].RecommendedAction);
    }

    [Fact]
    public void HitsToEntries_MergedWindowDesc_FirstNonEmptyWins()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());

        // First hit's desc empty → next non-empty desc fills the window.
        var filled = Assert.Single(service.HitsToEntries(
            set, new[] { Hit(8000, "sexual", 0.7, ""), Hit(12000, "sexual", 0.7, "pool scene") }, Array.Empty<FilterEntry>()));
        Assert.Equal("[REVIEW] pool scene (v0.70)", filled.Label);

        // First non-empty desc sticks even when later hits have their own.
        var stuck = Assert.Single(service.HitsToEntries(
            set, new[] { Hit(8000, "sexual", 0.7, "first"), Hit(12000, "sexual", 0.7, "second") }, Array.Empty<FilterEntry>()));
        Assert.Equal("[REVIEW] first (v0.70)", stuck.Label);
    }

    [Fact]
    public void HitsToEntries_MergedWindowTracksMaxConfidence()
    {
        var set = VisionSheetFixture.CreateSet(_root, sheetsOnDisk: 1);
        var service = CreateService(new FakeVisionHandler());

        var entry = Assert.Single(service.HitsToEntries(
            set, new[] { Hit(8000, "violence", 0.61, "a"), Hit(12000, "violence", 0.95, "b") }, Array.Empty<FilterEntry>()));

        Assert.Equal("[VISION v0.95] a", entry.Label); // max conf, first desc
        // Whole merged window passes the 0.6 floor even though one hit was low.
    }

    [Fact]
    public void HitsToEntries_DegenerateSet_ReturnsEmpty()
    {
        var service = CreateService(new FakeVisionHandler());

        Assert.Empty(service.HitsToEntries(
            null, new[] { Hit(0, "violence", 0.9, "x") }, Array.Empty<FilterEntry>()));
        Assert.Empty(service.HitsToEntries(
            new TrickplaySheetSet("x", "x", 0, 10, 5000, 100, new[] { "0.jpg" }),
            new[] { Hit(0, "violence", 0.9, "x") }, Array.Empty<FilterEntry>()));
    }
}
