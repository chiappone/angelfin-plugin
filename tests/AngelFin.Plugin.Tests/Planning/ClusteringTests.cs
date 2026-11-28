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
}
