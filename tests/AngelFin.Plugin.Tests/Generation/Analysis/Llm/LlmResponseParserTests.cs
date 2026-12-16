using System.Linq;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Llm;

/// <summary>
/// Lenient-parse fixtures ported from AngelFinApp/src/lib/classifiers/llm.ts
/// (and vision-classifier.ts think-stripping). Expected values are
/// hand-derived from the TS logic; see individual remarks for derivations.
/// </summary>
public sealed class LlmResponseParserTests
{
    // — StripThinkBlocks ———————————————————————————————————————————

    [Fact]
    public void StripThinkBlocks_RemovesClosedThinkBlocks()
    {
        const string reply = "<think>I should consider the cue timing.</think>" +
                             "[{\"startMs\":100,\"endMs\":200}]";
        Assert.Equal("[{\"startMs\":100,\"endMs\":200}]", LlmResponseParser.StripThinkBlocks(reply));
    }

    [Fact]
    public void StripThinkBlocks_RemovesMultipleBlocks()
    {
        const string reply = "<think>a</think>middle<think>b { nested } braces</think>tail";
        Assert.Equal("middletail", LlmResponseParser.StripThinkBlocks(reply));
    }

    [Fact]
    public void StripThinkBlocks_LeavesUnclosedBlockUntouched()
    {
        // TS regex requires the closing tag; an unclosed block is preserved.
        const string reply = "<think>never closed";
        Assert.Equal(reply, LlmResponseParser.StripThinkBlocks(reply));
    }

    [Fact]
    public void StripThinkBlocks_EmptyAndNullAreSafe()
    {
        Assert.Equal(string.Empty, LlmResponseParser.StripThinkBlocks(string.Empty));
        Assert.Equal(string.Empty, LlmResponseParser.StripThinkBlocks(null!));
    }

    // — ExtractEntryCandidates: clean shapes ————————————————————————

    [Fact]
    public void Extract_ParsesCleanArray()
    {
        const string reply = """
            [{"startMs":1000,"endMs":4000,"category":"violence","subcategory":"gunfire",
              "severity":4,"label":"gunshots heard","action":"skip","review":true}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(new LlmEntryCandidate(1000, 4000, "violence", 4, "gunfire",
            "[REVIEW] gunshots heard", "skip"), entry);
    }

    [Fact]
    public void Extract_ParsesSingleBareObjectWithTrailingProse()
    {
        // Legacy TS matched /\[[\s\S]*\]/ then JSON.parse; the C# contract is
        // per-object extraction, so a bare object surrounded by prose works.
        const string reply = """
            Sure! Here is the classification:
            {"startMs":2000,"endMs":3000,"category":"substances","severity":2}
            Let me know if you need anything else.
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        // severity 2 passes the 1-5 clamp; review defaults to true (TS `?? true`)
        // and label is empty → "[REVIEW] " WITH trailing space (TS folds
        // `[REVIEW] ${label}` over `label = f.label || ''`).
        Assert.Equal(new LlmEntryCandidate(2000, 3000, "substances", 2, null,
            "[REVIEW] ", null), entry);
    }

    [Fact]
    public void Extract_ToleratesUnescapedInnerQuotes()
    {
        // TS: JSON.parse would throw and the caller returned []. The C#
        // lenient contract (§6.3) extracts what it can; the label regex
        // matches up to the first unescaped inner quote.
        const string reply = """
            [{"startMs":500,"endMs":900,"category":"language",
              "label":"said "damn" loudly","severity":3}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(500, entry.StartMs);
        Assert.Equal(900, entry.EndMs);
        Assert.Equal("language", entry.Category);
        Assert.Equal("[REVIEW] said ", entry.Label);
    }

    [Fact]
    public void Extract_ToleratesTrailingProseAfterArray()
    {
        const string reply = """
            [{"startMs":0,"endMs":1500,"category":"sexNudity","subcategory":"moaning",
              "severity":3,"label":"moaning sounds","action":"skip","review":false}]
            Some models add this sentence after the JSON.
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        // review explicitly false → no [REVIEW] prefix (TS: label used as-is).
        Assert.Equal(new LlmEntryCandidate(0, 1500, "sexNudity", 3, "moaning",
            "moaning sounds", "skip"), entry);
    }

    [Fact]
    public void Extract_ReviewDefaultsToTrueWhenAbsent()
    {
        // TS: const review = f.review ?? true → prefix applied when absent.
        const string reply = """
            [{"startMs":100,"endMs":200,"category":"violence","label":"fight",
              "severity":3,"action":"skip"}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal("[REVIEW] fight", entry.Label);
    }

    [Fact]
    public void Extract_MissingOptionalFieldsYieldNulls()
    {
        const string reply = """
            [{"startMs":700,"endMs":1200,"category":"misc","severity":5}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Null(entry.Subcategory);
        Assert.Null(entry.Action);
        Assert.Equal("[REVIEW] ", entry.Label);
    }

    // — ExtractEntryCandidates: TS clamping/default behaviors ————————

    [Fact]
    public void Extract_ClampsNegativeStartMsToZero()
    {
        // TS: startMs: Math.max(0, cue.start).
        const string reply = """[{"startMs":-500,"endMs":800,"category":"misc","severity":3}]""";

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(0, entry.StartMs);
    }

    [Fact]
    public void Extract_ClampsSeverityIntoOneToFive()
    {
        const string reply = """
            [{"startMs":1,"endMs":2,"category":"violence","severity":9},
             {"startMs":3,"endMs":4,"category":"violence","severity":-2}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        Assert.Equal(5, candidates[0].Severity);
        Assert.Equal(1, candidates[1].Severity);
    }

    [Fact]
    public void Extract_MissingOrZeroSeverityDefaultsToThree()
    {
        // TS: Math.round(f.severity || 3) — 0 is falsy → 3, absent → 3.
        const string reply = """
            [{"startMs":1,"endMs":2,"category":"misc","severity":0},
             {"startMs":3,"endMs":4,"category":"misc"}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        Assert.Equal(3, candidates[0].Severity);
        Assert.Equal(3, candidates[1].Severity);
    }

    [Fact]
    public void Extract_MissingCategoryFallsBackToMisc()
    {
        // TS: f.category || 'misc'.
        const string reply = """[{"startMs":1,"endMs":2,"severity":3}]""";

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal("misc", entry.Category);
    }

    // — ExtractEntryCandidates: junk rejection ——————————————————————

    [Fact]
    public void Extract_IgnoresObjectsWithoutUsableTiming()
    {
        const string reply = """
            {"category":"violence","severity":4}
            [{"endMs":500,"category":"misc","severity":2}]
            {"startMs":10,"endMs":20,"category":"violence","severity":2}
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(10, entry.StartMs);
    }

    [Fact]
    public void Extract_EmptyAndGarbageRepliesYieldNoCandidates()
    {
        Assert.Empty(LlmResponseParser.ExtractEntryCandidates(string.Empty));
        Assert.Empty(LlmResponseParser.ExtractEntryCandidates(null!));
        Assert.Empty(LlmResponseParser.ExtractEntryCandidates("No JSON here at all."));
        Assert.Empty(LlmResponseParser.ExtractEntryCandidates("[]"));
    }

    [Fact]
    public void Extract_ThinkBlockBracesDoNotProduceCandidates()
    {
        const string reply = """
            <think>The user asked {"startMs":1,"endMs":2,"category":"x","severity":1} hypothetically.</think>
            [{"startMs":100,"endMs":200,"category":"violence","severity":2}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(100, entry.StartMs);
    }

    [Fact]
    public void Extract_ExtractsAllObjectsFromInterleavedProse()
    {
        const string reply = """
            Entry 1: {"startMs":100,"endMs":200,"category":"violence","severity":2}
            then some prose, then
            Entry 2: {"startMs":300,"endMs":400,"category":"substances","severity":4,"action":"skip"}
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        Assert.Equal(2, candidates.Count);
        Assert.Equal(100, candidates[0].StartMs);
        Assert.Equal(300, candidates[1].StartMs);
        Assert.Equal("skip", candidates[1].Action);
    }

    [Fact]
    public void Extract_ZeroWidthSpan_ExpandsToMinSpan()
    {
        // Live 2026-12-16: the model echoed startMs == endMs and the Community
        // schema rejected the published draft 400 (27 entries). A zero-width
        // span becomes [startMs, startMs + MinSpanMs).
        const string reply = """
            [{"startMs":1463550,"endMs":1463550,"category":"misc","severity":2,"label":"ass or the crotch"},
             {"startMs":0,"endMs":0,"category":"language","severity":2,"label":"zero at origin"}]
            """;

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        Assert.Equal(2, candidates.Count);
        Assert.Equal(1463550, candidates[0].StartMs);
        Assert.Equal(1463550 + LlmResponseParser.MinSpanMs, candidates[0].EndMs);
        Assert.Equal(0, candidates[1].StartMs);
        Assert.Equal(LlmResponseParser.MinSpanMs, candidates[1].EndMs);
    }

    [Fact]
    public void Extract_ReversedSpan_ExpandsToMinSpan()
    {
        const string reply = """[{"startMs":5000,"endMs":4000,"category":"violence","severity":3}]""";

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(5000, entry.StartMs);
        Assert.Equal(5000 + LlmResponseParser.MinSpanMs, entry.EndMs);
    }

    [Fact]
    public void Extract_ValidSpan_IsUnchanged()
    {
        const string reply = """[{"startMs":5000,"endMs":5120,"category":"language","severity":2}]""";

        var candidates = LlmResponseParser.ExtractEntryCandidates(reply);

        var entry = Assert.Single(candidates);
        Assert.Equal(5000, entry.StartMs);
        Assert.Equal(5120, entry.EndMs);
    }
}
