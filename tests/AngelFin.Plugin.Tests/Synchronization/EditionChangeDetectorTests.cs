using System;
using System.Collections.Generic;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class EditionChangeDetectorTests
{
    private static SynchronizationSettings Settings() => new SynchronizationSettings().Clamp();

    private static List<DriftAnchor> TwoSegment(
        IReadOnlyList<long> leftRefs,
        long leftOffset,
        IReadOnlyList<long> rightRefs,
        long rightOffset)
    {
        var anchors = new List<DriftAnchor>();
        foreach (var r in leftRefs)
        {
            anchors.Add(new DriftAnchor(r, r + leftOffset, 1.0));
        }

        foreach (var r in rightRefs)
        {
            anchors.Add(new DriftAnchor(r, r + rightOffset, 1.0));
        }

        return anchors;
    }

    private static (long ReferenceMs, long OffsetMs)[] ToPairs(IReadOnlyList<DriftAnchor> anchors)
    {
        var pairs = new (long, long)[anchors.Count];
        for (var i = 0; i < anchors.Count; i++)
        {
            pairs[i] = (anchors[i].ReferenceAnchorMs, anchors[i].LocalMs - anchors[i].ReferenceAnchorMs);
        }

        return pairs;
    }

    [Fact]
    public void SpecSection8Example_AbruptJump_DetectedAsPossibleDifferentEdition()
    {
        // 10/30/50 min at +2400 ms; 70/90 min at +47800 ms — expanded to 5
        // anchors per segment (4-anchor minimum per segment).
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 4_200_000, 4_800_000, 5_400_000, 6_000_000, 6_600_000 };
        var anchors = TwoSegment(left, 2400, right, 47_800);

        var detected = EditionChangeDetector.Detect(
            anchors, 7_200_000, Settings());

        Assert.True(detected.DiscontinuityFound);
        Assert.True(detected.SegmentCount >= 2);
        Assert.NotNull(detected.DeltaMs);
        Assert.InRange(Math.Abs(detected.DeltaMs!.Value), 44_000, 47_000);
        Assert.NotNull(detected.ReferenceMs);
        Assert.InRange(detected.ReferenceMs!.Value, 3_600_000, 4_200_000);
        Assert.NotNull(detected.LocalMs);
        Assert.Equal(
            detected.ReferenceMs.Value + detected.DeltaMs.Value,
            detected.LocalMs!.Value);

        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(ToPairs(anchors));
        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.PossibleDifferentEdition, outcome.Result.Status);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Equal(2, outcome.Result.DiscontinuitySegmentCount);
        Assert.NotNull(outcome.Result.DiscontinuityReferenceMs);
        Assert.InRange(outcome.Result.DiscontinuityReferenceMs!.Value, 3_600_000, 4_200_000);
        Assert.NotNull(outcome.Result.DiscontinuityDeltaMs);
        Assert.InRange(Math.Abs(outcome.Result.DiscontinuityDeltaMs!.Value), 44_000, 47_000);
        Assert.Contains("possible different edition", outcome.Result.ReviewReason);
        Assert.Contains("near 01:", outcome.Result.ReviewReason);
        Assert.Contains("\"editionChange\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"segmentOffsetsMs\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"segmentAnchorCounts\"", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void InsertedScene_Plus12SecondsAtMidpoint_Detected()
    {
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 3_600_000, 4_200_000, 4_800_000, 5_400_000, 6_000_000 };
        var anchors = TwoSegment(left, 0, right, 12_000);

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.True(detected.DiscontinuityFound);
        Assert.InRange(Math.Abs(detected.DeltaMs!.Value), 11_000, 13_000);
        Assert.InRange(detected.ReferenceMs!.Value, 3_000_000, 3_600_000);

        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(ToPairs(anchors));
        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);
        Assert.Equal(SynchronizationState.PossibleDifferentEdition, outcome.Result.Status);
    }

    [Fact]
    public void DeletedScene_NegativeJump_Detected()
    {
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 3_600_000, 4_200_000, 4_800_000, 5_400_000, 6_000_000 };
        var anchors = TwoSegment(left, 0, right, -8_000);

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.True(detected.DiscontinuityFound);
        Assert.InRange(detected.DeltaMs!.Value, -9_000, -7_000);

        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(ToPairs(anchors));
        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);
        Assert.Equal(SynchronizationState.PossibleDifferentEdition, outcome.Result.Status);
        Assert.True(Math.Abs(outcome.Result.DiscontinuityDeltaMs!.Value) >= 7000);
    }

    [Fact]
    public void DiscontinuityNearEnd_LastTwelvePercent_DetectedWithNote()
    {
        // Left segment over the first ~86 %; right segment entirely inside the
        // final 12 % of a 120-minute runtime (last 8.64 min).
        var runtime = 7_200_000L;
        var left = SynchronizationWave3Fixtures.Spread(9, 360_000, 6_000_000);
        var right = new long[] { 6_624_000, 6_768_000, 6_912_000, 7_056_000 }; // 92–98 %
        var leftRefs = new List<long>(left);
        var anchors = TwoSegment(leftRefs, 0, right, 5_000);

        var detected = EditionChangeDetector.Detect(anchors, runtime, Settings());

        Assert.True(detected.DiscontinuityFound);
        Assert.True(detected.NearEnd);
        Assert.Contains(detected.Notes, n => n.Contains("final 12%", StringComparison.Ordinal));
        Assert.InRange(detected.ReferenceMs!.Value, 6_000_000, 6_624_000);

        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(ToPairs(anchors));
        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);
        Assert.Equal(SynchronizationState.PossibleDifferentEdition, outcome.Result.Status);
        Assert.Contains("final 12%", outcome.Result.ReviewReason);
    }

    [Fact]
    public void SmallShifts_UnderMinJump_NotFlagged()
    {
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 3_600_000, 4_200_000, 4_800_000, 5_400_000, 6_000_000 };
        var anchors = TwoSegment(left, 0, right, 800);

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.False(detected.DiscontinuityFound);
    }

    [Fact]
    public void PureNoise_Jitter80ms_NotFlagged()
    {
        var random = new Random(17);
        var anchors = new List<DriftAnchor>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(23);
        foreach (var start in starts)
        {
            var jitter = random.Next(-80, 81);
            anchors.Add(new DriftAnchor(start, start + 2400 + jitter, 1.0));
        }

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.False(detected.DiscontinuityFound);

        var outcome = SyntheticFilterAndSubs.Analyze(
            SyntheticFilterAndSubs.Timeline(),
            SyntheticFilterAndSubs.Cues(2400, jitterMs: 80, seed: 11));
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
    }

    [Fact]
    public void TooFewAnchorsPerSegment_NotFlagged()
    {
        var right = new long[] { 1_800_000, 2_400_000, 3_000_000, 3_600_000, 4_200_000, 4_800_000, 5_400_000, 6_000_000 };
        var anchors = TwoSegment(new long[] { 600_000, 1_200_000 }, 0, right, 47_800);

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.False(detected.DiscontinuityFound);
    }

    [Fact]
    public void ThreeSegmentCase_TwoJumps_Detected()
    {
        var anchors = new List<DriftAnchor>();
        foreach (var r in new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000 })
        {
            anchors.Add(new DriftAnchor(r, r, 1.0));
        }

        foreach (var r in new long[] { 3_000_000, 3_600_000, 4_200_000, 4_800_000 })
        {
            anchors.Add(new DriftAnchor(r, r + 5_000, 1.0));
        }

        foreach (var r in new long[] { 5_400_000, 6_000_000, 6_600_000, 6_900_000 })
        {
            anchors.Add(new DriftAnchor(r, r + 12_000, 1.0));
        }

        var detected = EditionChangeDetector.Detect(anchors, 7_200_000, Settings());

        Assert.True(detected.DiscontinuityFound);
        Assert.True(detected.SegmentCount >= 3);
    }

    [Fact]
    public void SmoothLinearDrift_NotClassifiedAsDifferentEdition()
    {
        var anchors = SynchronizationWave3Fixtures.AnchorsForScale(24000.0 / 1001.0 / 24.0, 0);
        var anchorsPairs = ToPairs(anchors);
        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(anchorsPairs);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.LinearDrift, outcome.Result.Status);
        Assert.Null(outcome.Result.DiscontinuityReferenceMs);
        Assert.Null(outcome.Result.DiscontinuityDeltaMs);
        Assert.False(outcome.Result.RequiresReview);
    }
}
