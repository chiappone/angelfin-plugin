using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Draft-normalization guard tests: the assembled draft must be schema-valid
/// for both the local loader and the Community registry — every entry has
/// 0 &lt;= startMs &lt; endMs, nothing extends past the edition runtime, no
/// interval exceeds the 600 s cap. (Live 2026-12-16: a plugin draft with 27
/// zero-width LLM entries was rejected by the registry 400 at publish time.)
/// </summary>
public sealed class DraftNormalizationTests
{
    private static FilterEntry Entry(long startMs, long endMs) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = "skip",
        Category = "sexNudity",
        Label = "test",
        Provenance = new ProvenanceInfo { Source = "llm", Reviewed = false }
    };

    [Fact]
    public void Normalize_DropsZeroLengthAndReversedSpans()
    {
        var result = GenerationPipeline.NormalizeForDraft(
        [
            Entry(60_000, 60_000),          // zero-width → dropped
            Entry(70_000, 69_000),          // reversed → dropped
            Entry(80_000, 81_000),          // valid
        ], runtimeMs: 600_000);

        var kept = Assert.Single(result);
        Assert.Equal(80_000, kept.StartMs);
        Assert.Equal(81_000, kept.EndMs);
    }

    [Fact]
    public void Normalize_ClampsToRuntime_AndDropsEntriesBeyondIt()
    {
        var result = GenerationPipeline.NormalizeForDraft(
        [
            Entry(590_000, 610_000),        // clamped to runtime end
            Entry(700_000, 710_000),        // beyond runtime → dropped
        ], runtimeMs: 600_000);

        var kept = Assert.Single(result);
        Assert.Equal(590_000, kept.StartMs);
        Assert.Equal(600_000, kept.EndMs);
    }

    [Fact]
    public void Normalize_ClampsNegativeStart_ToZero()
    {
        var result = GenerationPipeline.NormalizeForDraft([Entry(-500, 1_000)], runtimeMs: 600_000);

        var kept = Assert.Single(result);
        Assert.Equal(0, kept.StartMs);
        Assert.Equal(1_000, kept.EndMs);
    }

    [Fact]
    public void Normalize_SplitsIntervalsOver600s_AndSortsByStart()
    {
        var result = GenerationPipeline.NormalizeForDraft(
        [
            Entry(1_400_000, 1_450_000),    // valid, starts later
            Entry(0, 1_000_000),            // > 600 s → split into 2 chunks
        ], runtimeMs: 2_000_000);

        Assert.Equal(3, result.Count);
        Assert.Equal(0, result[0].StartMs);
        Assert.Equal(600_000, result[0].EndMs);
        Assert.Equal(600_000, result[1].StartMs);
        Assert.Equal(1_000_000, result[1].EndMs);
        Assert.Equal(1_400_000, result[2].StartMs);
        Assert.True(result.All(e => e.EndMs > e.StartMs));
        Assert.True(result.Zip(result.Skip(1), (a, b) => a.StartMs <= b.StartMs).All(ok => ok));
    }

    [Fact]
    public void Normalize_NoRuntimeGiven_KeepsSpansUnclamped()
    {
        var result = GenerationPipeline.NormalizeForDraft([Entry(0, 10_000)], runtimeMs: 0);

        var kept = Assert.Single(result);
        Assert.Equal(0, kept.StartMs);
        Assert.Equal(10_000, kept.EndMs);
    }

    [Fact]
    public void Normalize_EmptyInput_ReturnsEmpty()
    {
        Assert.Empty(GenerationPipeline.NormalizeForDraft(new List<FilterEntry>(), runtimeMs: 600_000));
    }
}
