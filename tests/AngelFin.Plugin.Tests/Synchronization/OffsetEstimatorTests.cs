using System.Linq;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class OffsetEstimatorTests
{
    private static OffsetEstimationOptions Defaults() => new();

    [Fact]
    public void ContractCase_RejectsOutlierAndKeepsMedianInRange()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (2350, 1.0), (2400, 1.0), (2410, 1.0), (2380, 1.0), (-8200, 1.0)
        };

        var result = OffsetEstimator.Estimate(points, points, Defaults());

        Assert.True(result.Sufficient);
        Assert.Contains(4, result.Outliers);
        Assert.Equal(1, result.OutlierCount);
        Assert.InRange(result.OffsetMs, 2380, 2410);
        Assert.Equal(0.8, result.InlierRatio, 3);
        Assert.Equal(4, result.InlierCount);
    }

    [Fact]
    public void EmptyInput_ReturnsInsufficient_WithoutThrowing()
    {
        var result = OffsetEstimator.Estimate(null, null, Defaults());
        Assert.False(result.Sufficient);
        Assert.Equal(0, result.OffsetMs);
    }

    [Fact]
    public void WeightedMedian_IsDeterministicCumulativeHalf()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (3000, 1.0), (1000, 1.0), (2000, 1.0)
        };

        Assert.Equal(2000, OffsetEstimator.WeightedMedian(points));
        Assert.Null(OffsetEstimator.WeightedMedian(System.Array.Empty<(long, double)>()));
    }

    [Fact]
    public void WeightedMedian_RespectsHeavierWeights()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (1000, 1.0), (5000, 9.0)
        };

        Assert.Equal(5000, OffsetEstimator.WeightedMedian(points));
    }

    [Fact]
    public void CleanOffset_ZeroResidualsAndInlierRatioOne()
    {
        var points = Enumerable.Repeat((2400L, 1.0), 23).ToArray();

        var result = OffsetEstimator.Estimate(points, points, Defaults());

        Assert.True(result.Sufficient);
        Assert.Equal(2400, result.OffsetMs);
        Assert.Equal(0, result.MedianResidualMs);
        Assert.Equal(0, result.P95ResidualMs);
        Assert.Equal(1.0, result.InlierRatio, 3);
        Assert.Empty(result.Outliers);
    }

    [Fact]
    public void Holdout_FlagsInsufficientWhenFewerThanThreeHeldOutAnchors()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0)
        };

        var result = OffsetEstimator.Estimate(points, points, Defaults());

        // Indices 4 only → one held-out anchor → gate vacuous.
        Assert.Equal(1, result.HoldoutCount);
        Assert.True(result.HoldoutInsufficient);
    }

    [Fact]
    public void Holdout_FailsCoverageWhenHeldOutAnchorsDisagree()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0),
            (900_000, 1.0), // held out, disagrees wildly
            (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0),
            (900_000, 1.0), // held out
            (2400, 1.0), (2400, 1.0), (2400, 1.0), (2400, 1.0),
            (2400, 1.0)
        };

        var result = OffsetEstimator.Estimate(points, points, Defaults());

        Assert.False(result.HoldoutInsufficient);
        Assert.Equal(3, result.HoldoutCount);
        Assert.InRange(result.HoldoutCoverage, 0.0, 0.4);
    }

    [Fact]
    public void Residuals_MedianAndP95AreNearestRank()
    {
        var points = new (long OffsetMs, double Weight)[]
        {
            (2300, 1.0), (2380, 1.0), (2400, 1.0), (2420, 1.0), (2500, 1.0)
        };

        var result = OffsetEstimator.Estimate(points, points, Defaults());

        Assert.True(result.Sufficient);
        Assert.InRange(result.MedianResidualMs, 0, 100);
        Assert.InRange(result.P95ResidualMs, result.MedianResidualMs, 200);
    }
}
