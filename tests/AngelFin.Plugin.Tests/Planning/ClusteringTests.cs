using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Tests.Planning;

/// <summary>Tests for PLG-016 scene clustering (same-category skip merge).</summary>
public class ClusteringTests
{
    private static SkipInterval Skip(long startMs, long endMs, string category = "sexNudity") =>
        new(startMs, endMs, category);

    [Fact]
    public void GapExactlyAtTolerance_Merges()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 10_000),
            Skip(10_000 + 60_000, 20_000 + 60_000)
        ], gapMs: 60_000);

        var block = Assert.Single(result);
        Assert.Equal(0, block.StartMs);
        Assert.Equal(80_000, block.EndMs);
    }

    [Fact]
    public void GapOneOverTolerance_DoesNotMerge()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 10_000),
            Skip(10_000 + 60_001, 20_000 + 60_001)
        ], gapMs: 60_000);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void SameCategory_Chain_MergesIntoSingleBlock()
    {
        // A - gap - B - gap - C: all one contiguous block.
        var result = Clustering.Cluster(
        [
            Skip(0, 5_000),
            Skip(30_000, 40_000),
            Skip(70_000, 75_000)
        ], gapMs: 60_000);

        var block = Assert.Single(result);
        Assert.Equal(0, block.StartMs);
        Assert.Equal(75_000, block.EndMs);
        Assert.Equal("sexNudity", block.Category);
    }

    [Fact]
    public void DifferentCategories_NeverMerge()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 10_000, "sexNudity"),
            Skip(15_000, 25_000, "violence"),
            Skip(30_000, 35_000, "sexNudity")
        ], gapMs: 60_000);

        Assert.Equal(3, result.Count);
        Assert.Equal("sexNudity", result[0].Category);
        Assert.Equal("violence", result[1].Category);
        Assert.Equal("sexNudity", result[2].Category);
    }

    [Fact]
    public void LanguageEntries_AreUntouchedBySceneClustering()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 2_000, "language"),
            Skip(3_000, 5_000, "language"),
            Skip(6_000, 8_000, "language")
        ], gapMs: 60_000);

        Assert.Equal(3, result.Count);
        Assert.All(result, s => Assert.Equal("language", s.Category));
    }

    [Fact]
    public void ZeroGapTolerance_DisablesClustering_Entirely()
    {
        var skips = new[]
        {
            Skip(0, 10_000),
            Skip(10_000, 20_000), // touching
            Skip(40_000, 50_000)
        };

        var result = Clustering.Cluster(skips, gapMs: 0);

        Assert.Equal(3, result.Count);
        Assert.Equal(skips, result);
    }

    [Fact]
    public void NegativeGapTolerance_AlsoDisablesClustering()
    {
        var skips = new[]
        {
            Skip(0, 10_000),
            Skip(12_000, 20_000)
        };

        Assert.Equal(2, Clustering.Cluster(skips, gapMs: -1).Count);
    }

    [Fact]
    public void AlreadyTouchingIntervals_Merge()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 10_000),
            Skip(10_000, 25_000)
        ], gapMs: 60_000);

        var block = Assert.Single(result);
        Assert.Equal(0, block.StartMs);
        Assert.Equal(25_000, block.EndMs);
    }

    [Fact]
    public void SingleInterval_PassesThrough()
    {
        var skips = new[] { Skip(5_000, 9_000, "violence") };
        var result = Clustering.Cluster(skips);

        Assert.Equal(skips, result);
    }

    [Fact]
    public void InputUnsorted_OutputSortedByStart()
    {
        var result = Clustering.Cluster(
        [
            Skip(200_000, 210_000),
            Skip(0, 10_000)
        ], gapMs: 60_000);

        Assert.Equal(2, result.Count);
        Assert.True(result[0].StartMs <= result[1].StartMs);
    }

    [Fact]
    public void MergedBlock_KeepsEarliestStart_AndLatestEnd()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 30_000),
            Skip(10_000, 45_000),
            Skip(70_000, 100_000)
        ], gapMs: 60_000);

        var block = Assert.Single(result);
        Assert.Equal(0, block.StartMs);
        Assert.Equal(100_000, block.EndMs);
    }

    // ---- max block span (120 s) ----

    [Fact]
    public void SpanClamp_SplitsChainAtCueBoundary()
    {
        // 0–30k + 60–90k = 0–90k (span 90k, ok); extending to 150k would be
        // 150k span > 120k, so the third cue starts a NEW block at 120k.
        var result = Clustering.Cluster(
        [
            Skip(0, 30_000),
            Skip(60_000, 90_000),
            Skip(120_000, 150_000)
        ], gapMs: 60_000);

        Assert.Equal(2, result.Count);
        Assert.Equal((0L, 90_000L), (result[0].StartMs, result[0].EndMs));
        Assert.Equal((120_000L, 150_000L), (result[1].StartMs, result[1].EndMs));
        Assert.All(result, b => Assert.True(b.EndMs - b.StartMs <= Clustering.MaxBlockSpanMs));
    }

    [Fact]
    public void SpanClamp_LargestBlockCanBeExactly120Seconds()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 50_000),
            Skip(100_000, 120_000),
            Skip(130_000, 140_000)
        ], gapMs: 60_000);

        Assert.Equal(2, result.Count);
        Assert.Equal((0L, 120_000L), (result[0].StartMs, result[0].EndMs));
        Assert.Equal(120_000, result[0].EndMs - result[0].StartMs);
        Assert.Equal((130_000L, 140_000L), (result[1].StartMs, result[1].EndMs));
    }

    [Fact]
    public void SpanClamp_PreservesGapToleranceRule()
    {
        // Gap rule still applies inside the span: exact tolerance merges,
        // one ms over starts a new block.
        var atTolerance = Clustering.Cluster(
        [
            Skip(0, 10_000),
            Skip(70_000, 80_000)
        ], gapMs: 60_000);
        Assert.Single(atTolerance);
        Assert.Equal(80_000, atTolerance[0].EndMs);

        var overTolerance = Clustering.Cluster(
        [
            Skip(0, 10_000),
            Skip(70_001, 80_001)
        ], gapMs: 60_000);
        Assert.Equal(2, overTolerance.Count);
    }

    [Fact]
    public void SpanClamp_LanguageNeverMerges()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 2_000, "language"),
            Skip(3_000, 5_000, "language"),
            Skip(6_000, 8_000, "language")
        ], gapMs: 60_000);

        Assert.Equal(3, result.Count);
        Assert.All(result, s => Assert.Equal("language", s.Category));
    }

    [Fact]
    public void SpanClamp_SingleCueLongerThanMaxSpan_PassesThrough()
    {
        var skips = new[] { Skip(0, 150_000) };
        var result = Clustering.Cluster(skips, gapMs: 60_000);

        var block = Assert.Single(result);
        Assert.Equal((0L, 150_000L), (block.StartMs, block.EndMs));
    }

    [Fact]
    public void SpanClamp_NonPositiveDisablesSpanLimit()
    {
        var result = Clustering.Cluster(
        [
            Skip(0, 30_000),
            Skip(60_000, 90_000),
            Skip(120_000, 150_000)
        ], gapMs: 60_000, maxBlockSpanMs: 0);

        var block = Assert.Single(result);
        Assert.Equal((0L, 150_000L), (block.StartMs, block.EndMs));
    }

    [Fact]
    public void SpanClamp_OverlappingSameCategoryCues_SplitWithoutOverlap()
    {
        // A 0–110k + B 100k–150k would span 150k > 120k → split at B's start:
        // first block closes at 100k, B starts at 100k (no overlap) and
        // extends past A's old end, preserving the union.
        var result = Clustering.Cluster(
        [
            Skip(0, 110_000),
            Skip(100_000, 150_000)
        ], gapMs: 60_000);

        Assert.Equal(2, result.Count);
        Assert.Equal((0L, 100_000L), (result[0].StartMs, result[0].EndMs));
        Assert.Equal((100_000L, 150_000L), (result[1].StartMs, result[1].EndMs));
        Assert.True(result[0].EndMs <= result[1].StartMs);
        Assert.All(result, b => Assert.True(b.EndMs - b.StartMs <= Clustering.MaxBlockSpanMs));
    }
}
