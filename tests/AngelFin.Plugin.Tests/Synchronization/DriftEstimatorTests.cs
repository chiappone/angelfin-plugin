using System;
using System.Collections.Generic;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class DriftEstimatorTests
{
    private static SynchronizationSettings Settings(double maxScaleDelta = 0.06) =>
        new SynchronizationSettings { MaxAutomaticScaleDelta = maxScaleDelta }.Clamp();

    private static readonly double Ratio24Over23976 = 24000.0 / 1001.0 / 24.0;
    private static readonly double Ratio25Over23976 = 25.0 / (24000.0 / 1001.0);
    private static readonly double Ratio24Over25 = 24.0 / 25.0;
    private static readonly double Ratio23976Over25 = (24000.0 / 1001.0) / 25.0;

    [Fact]
    public void Drift_24To23976_DetectedAndSnappedToExactRatio()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio24Over23976, 0);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal(Ratio24Over23976, study.Linear.Scale, 12);
        Assert.Equal("(24000/1001) / 24", study.Linear.SnappedRatioName);
        Assert.InRange(study.Linear.OffsetMs, -5, 5);
        Assert.True(study.Linear.MedianResidualMs <= 5);
    }

    [Fact]
    public void Drift_23976To24_Detected()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(24.0 / (24000.0 / 1001.0), 0);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal("24 / (24000/1001)", study.Linear.SnappedRatioName);
        Assert.Equal(24.0 / (24000.0 / 1001.0), study.Linear.Scale, 9);
    }

    [Fact]
    public void Drift_24To25_Detected()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio24Over25, 0);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal("24 / 25", study.Linear.SnappedRatioName);
        Assert.Equal(0.96, study.Linear.Scale, 9);
    }

    [Fact]
    public void Drift_Pal25Over23976_DetectedAndSnapped()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio25Over23976, 0);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal("25 / (24000/1001)", study.Linear.SnappedRatioName);
        Assert.Equal(Ratio25Over23976, study.Linear.Scale, 10);
    }

    [Fact]
    public void Drift_InverseRatios_Detected()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio23976Over25, 0);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal("(24000/1001) / 25", study.Linear.SnappedRatioName);
        Assert.Equal(Ratio23976Over25, study.Linear.Scale, 10);
    }

    [Fact]
    public void Drift_CombinedOffsetPlusPal_RecoversScaleAndOffset()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio25Over23976, 2400);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal(Ratio25Over23976, study.Linear.Scale, 10);
        Assert.Equal("25 / (24000/1001)", study.Linear.SnappedRatioName);
        Assert.InRange(study.Linear.OffsetMs, 2340, 2460);
    }

    [Fact]
    public void ConstantOffset_WithoutDrift_LinearDoesNotWin()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(1.0, 2400);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.False(study.LinearWins);
        Assert.Equal(2400, study.Constant.OffsetMs);
        Assert.Contains("illConditionedLinearFit", study.FailedGates);
    }

    [Fact]
    public void TinyAnchorSpread_AllInFirstTenPercent_LinearRejected()
    {
        var starts = SynchronizationWave3Fixtures.Spread(23, 100_000, 600_000);
        var anchors = new List<DriftAnchor>();
        foreach (var start in starts)
        {
            anchors.Add(new DriftAnchor(start, (long)Math.Round(start * Ratio24Over23976), 1.0));
        }

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.False(study.LinearWins);
        Assert.Contains("driftMinAnchorsPerThird", study.FailedGates);
        Assert.True(study.Constant.Valid);
    }

    [Fact]
    public void AnchorsMissingInLastThird_LinearRejected()
    {
        // Anchor references stop at ~62 % of runtime → no last-third anchors.
        var starts = SynchronizationWave3Fixtures.Spread(20, 120_000, 4_500_000);
        var anchors = new List<DriftAnchor>();
        foreach (var start in starts)
        {
            anchors.Add(new DriftAnchor(start, (long)Math.Round(start * Ratio24Over23976), 1.0));
        }

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.False(study.LinearWins);
        Assert.Contains("driftMinAnchorsPerThird", study.FailedGates);
        Assert.Equal(0, study.AnchorsLastThird);
    }

    [Fact]
    public void KnownRatioSnapping_WithinTolerance_UsesExactRatio()
    {
        // 0.9990 is within 0.0008 of (24000/1001)/24 = 0.999000999...
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(0.999, 0);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal(Ratio24Over23976, study.Linear.Scale, 12);
        Assert.Equal("(24000/1001) / 24", study.Linear.SnappedRatioName);
    }

    [Fact]
    public void IllConditionedFit_AllXEqual_ConstantWins()
    {
        var anchors = new List<DriftAnchor>();
        for (var i = 0; i < 12; i++)
        {
            anchors.Add(new DriftAnchor(1_000_000, 1_002_400, 1.0));
        }

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.False(study.LinearWins);
        Assert.Equal(2400, study.Constant.OffsetMs);
        Assert.Contains("illConditionedLinearFit", study.FailedGates);
    }

    [Fact]
    public void TinyDrift_HoldoutImprovementBelow40ms_ConstantWins()
    {
        // 2e-6 over a 6.8e6 ms span ≈ 13.6 ms of drift: below the 40 ms bar.
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(1.000002, 2400);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        Assert.False(study.LinearWins);
        Assert.Contains("holdoutNotMateriallyBetter", study.FailedGates);
        Assert.InRange(study.Constant.OffsetMs, 2380, 2420);
    }

    [Fact]
    public void ScaleOutsideTimelineBounds_Rejected()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(1.5, 0);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings(0.5));

        Assert.False(study.LinearWins);
        Assert.Contains("scaleOutOfBounds", study.FailedGates);
    }

    [Fact]
    public void PalAtDefaultSetting_IsValidLinearDrift_WithSnappedRatio()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio25Over23976, 0);

        var study = DriftEstimator.Evaluate(anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings());

        // maxAutomaticScaleDelta (default 0.06) is an application limit only,
        // not an analysis-validity gate: PAL is a valid linear model.
        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.Equal("25 / (24000/1001)", study.Linear.SnappedRatioName);
        Assert.Equal(Ratio25Over23976, study.Linear.Scale, 10);
    }

    [Fact]
    public void MaxAutomaticScaleDelta_DoesNotGateLinearValidity()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(Ratio25Over23976, 0);

        var study = DriftEstimator.Evaluate(
            anchors, SynchronizationWave3Fixtures.RuntimeMs, Settings(maxScaleDelta: 0.001));

        Assert.True(study.LinearWins, string.Join(",", study.FailedGates));
        Assert.DoesNotContain("maxAutomaticScaleDelta", study.FailedGates);
    }
}
