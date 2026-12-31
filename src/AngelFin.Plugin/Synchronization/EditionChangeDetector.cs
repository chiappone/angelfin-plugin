using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Synchronization;

/// <summary>One accepted piecewise-constant segment (reference order).</summary>
public sealed record EditionChangeSegment(
    int StartIndex,
    int EndIndex,
    long FirstReferenceMs,
    long LastReferenceMs,
    long OffsetMs,
    int AnchorCount);

/// <summary>
/// Edition-change / discontinuity detection result (spec §8).
/// </summary>
public sealed record EditionChangeResult(
    bool DiscontinuityFound,
    IReadOnlyList<EditionChangeSegment> Segments,
    int SegmentCount,
    long? ReferenceMs,
    long? LocalMs,
    long? DeltaMs,
    bool NearEnd,
    long? PiecewiseHoldoutMedianResidualMs,
    bool PiecewiseHoldoutValid,
    IReadOnlyList<string> Notes);

/// <summary>
/// Wave 3 piecewise-constant discontinuity detector (spec §8).
///
/// On the ordered matched anchors with per-anchor offsets
/// <c>d_i = LocalMs - ReferenceAnchorMs</c>, the detector greedily builds a
/// piecewise-constant median-offset model: for every candidate split with at
/// least <c>editionChangeMinAnchorsPerSegment</c> anchors on each side it
/// scores the within-segment weighted median-absolute-residual sum (lower is
/// better) plus a complexity penalty of half of <c>editionChangeMinJumpMs</c>
/// per extra segment. A split is accepted only while its improvement exceeds
/// the penalty AND the two segment medians differ by at least
/// <c>editionChangeMinJumpMs</c> (the abrupt jump: deleted/extended scenes,
/// alternate cuts, inserted content). Splits recurse while more segments are
/// accepted, bounded by <c>editionChangeMinSegments + 4</c>.
///
/// A discontinuity is only reported once the analyzer confirms that the
/// piecewise model materially beats BOTH the constant and linear global models
/// on the shared every-5th holdout split; the detector itself exposes the
/// detected split, approximate location (midpoint of the boundary anchors),
/// delta and per-segment offsets/counts plus a near-end note when the final
/// segment starts after 88 % of the runtime.
/// </summary>
public static class EditionChangeDetector
{
    private const double PenaltyFraction = 0.5;
    private const double NearEndFraction = 0.88;

    public static EditionChangeResult Detect(
        IReadOnlyList<DriftAnchor>? anchors,
        long? runtimeMs,
        SynchronizationSettings? settings)
    {
        settings ??= new SynchronizationSettings().Clamp();
        var ordered = Order(anchors);
        if (ordered.Count == 0)
        {
            return new EditionChangeResult(
                DiscontinuityFound: false,
                Segments: Array.Empty<EditionChangeSegment>(),
                SegmentCount: 0,
                ReferenceMs: null,
                LocalMs: null,
                DeltaMs: null,
                NearEnd: false,
                PiecewiseHoldoutMedianResidualMs: null,
                PiecewiseHoldoutValid: false,
                Notes: Array.Empty<string>());
        }

        var minPerSegment = Math.Max(2, settings.EditionChangeMinAnchorsPerSegment);
        var minJump = Math.Max(1, settings.EditionChangeMinJumpMs);
        var maxSegments = Math.Clamp(settings.EditionChangeMinSegments + 4, 2, 10);
        var offsets = Offsets(ordered);

        var segments = Segment(ordered, offsets, minPerSegment, minJump, maxSegments);

        // Piecewise holdout validation on the same every-5th split as the
        // constant/linear models.
        var training = new List<DriftAnchor>();
        var holdout = new List<DriftAnchor>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (i % 5 == 4)
            {
                holdout.Add(ordered[i]);
            }
            else
            {
                training.Add(ordered[i]);
            }
        }

        long? piecewiseHoldout = null;
        var piecewiseValid = false;
        if (holdout.Count > 0 && training.Count > 0)
        {
            var trainingOffsets = Offsets(training);
            var trainingSegments = Segment(training, trainingOffsets, minPerSegment, minJump, maxSegments);
            if (trainingSegments.Count >= 2)
            {
                var boundaries = new List<long>();
                for (var i = 0; i < trainingSegments.Count - 1; i++)
                {
                    var last = trainingSegments[i].LastReferenceMs;
                    var first = trainingSegments[i + 1].FirstReferenceMs;
                    boundaries.Add((last + first) / 2);
                }

                var residuals = new List<long>(holdout.Count);
                foreach (var point in holdout)
                {
                    var segmentIndex = boundaries.Count;
                    for (var i = 0; i < boundaries.Count; i++)
                    {
                        if (point.ReferenceAnchorMs <= boundaries[i])
                        {
                            segmentIndex = i;
                            break;
                        }
                    }

                    if (segmentIndex >= trainingSegments.Count)
                    {
                        segmentIndex = trainingSegments.Count - 1;
                    }

                    var predicted = trainingSegments[segmentIndex].OffsetMs;
                    residuals.Add(Math.Abs((point.LocalMs - point.ReferenceAnchorMs) - predicted));
                }

                piecewiseHoldout = Median(residuals);
                piecewiseValid = true;
            }
        }

        if (segments.Count < 2)
        {
            return new EditionChangeResult(
                DiscontinuityFound: false,
                Segments: segments,
                SegmentCount: segments.Count,
                ReferenceMs: null,
                LocalMs: null,
                DeltaMs: null,
                NearEnd: false,
                PiecewiseHoldoutMedianResidualMs: piecewiseHoldout,
                PiecewiseHoldoutValid: piecewiseValid,
                Notes: Array.Empty<string>());
        }

        // Pick the largest median jump boundary as the approximate location.
        var bestIndex = 0;
        var bestJump = 0L;
        var bestAbsJump = -1L;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var jump = segments[i + 1].OffsetMs - segments[i].OffsetMs;
            var abs = Math.Abs(jump);
            if (abs > bestAbsJump)
            {
                bestAbsJump = abs;
                bestJump = jump;
                bestIndex = i;
            }
        }

        var leftSegment = segments[bestIndex];
        var rightSegment = segments[bestIndex + 1];
        var referenceMs = (leftSegment.LastReferenceMs + rightSegment.FirstReferenceMs) / 2;
        var deltaMs = bestJump;
        var localMs = referenceMs + deltaMs;

        var denominator = runtimeMs is > 0 ? runtimeMs.Value : 0L;
        if (denominator <= 0)
        {
            foreach (var anchor in ordered)
            {
                if (anchor.ReferenceAnchorMs > denominator)
                {
                    denominator = anchor.ReferenceAnchorMs;
                }
            }
        }

        var nearEnd = denominator > 0
            && segments[^1].FirstReferenceMs > NearEndFraction * denominator;
        var notes = new List<string>();
        if (nearEnd)
        {
            notes.Add("timing change in the final 12% of the runtime");
        }

        return new EditionChangeResult(
            DiscontinuityFound: true,
            Segments: segments,
            SegmentCount: segments.Count,
            ReferenceMs: referenceMs,
            LocalMs: localMs,
            DeltaMs: deltaMs,
            NearEnd: nearEnd,
            PiecewiseHoldoutMedianResidualMs: piecewiseHoldout,
            PiecewiseHoldoutValid: piecewiseValid,
            Notes: notes);
    }

    private static List<EditionChangeSegment> Segment(
        List<DriftAnchor> anchors,
        List<long> offsets,
        int minPerSegment,
        long minJump,
        int maxSegments)
    {
        var segments = new List<EditionChangeSegment>
        {
            BuildSegment(anchors, offsets, 0, anchors.Count)
        };

        if (anchors.Count < minPerSegment * 2)
        {
            return segments;
        }

        var penalty = minJump * PenaltyFraction;
        while (segments.Count < maxSegments)
        {
            var bestSplit = -1;
            var bestSegment = -1;
            var bestImprovement = double.NegativeInfinity;

            for (var s = 0; s < segments.Count; s++)
            {
                var seg = segments[s];
                if (seg.AnchorCount < minPerSegment * 2)
                {
                    continue;
                }

                var singleCost = L1Cost(offsets, seg.StartIndex, seg.EndIndex);
                for (var split = seg.StartIndex + minPerSegment; split <= seg.EndIndex - minPerSegment; split++)
                {
                    var left = BuildSegment(anchors, offsets, seg.StartIndex, split);
                    var right = BuildSegment(anchors, offsets, split, seg.EndIndex);
                    if (Math.Abs(right.OffsetMs - left.OffsetMs) < minJump)
                    {
                        continue;
                    }

                    var improvement = singleCost - (L1Cost(offsets, left.StartIndex, left.EndIndex)
                        + L1Cost(offsets, right.StartIndex, right.EndIndex));
                    if (improvement <= penalty)
                    {
                        continue;
                    }

                    if (improvement > bestImprovement)
                    {
                        bestImprovement = improvement;
                        bestSegment = s;
                        bestSplit = split;
                    }
                }
            }

            if (bestSegment < 0 || bestSplit < 0)
            {
                break;
            }

            var target = segments[bestSegment];
            segments.RemoveAt(bestSegment);
            segments.Insert(bestSegment, BuildSegment(anchors, offsets, bestSplit, target.EndIndex));
            segments.Insert(bestSegment, BuildSegment(anchors, offsets, target.StartIndex, bestSplit));
        }

        return segments;
    }

    private static EditionChangeSegment BuildSegment(
        List<DriftAnchor> anchors,
        List<long> offsets,
        int start,
        int end)
    {
        var terms = new List<(long OffsetMs, double Weight)>(end - start);
        for (var i = start; i < end; i++)
        {
            terms.Add((offsets[i], anchors[i].Weight > 0 && !double.IsNaN(anchors[i].Weight) ? anchors[i].Weight : 1.0));
        }

        var median = OffsetEstimator.WeightedMedian(terms);
        var offset = (long)Math.Round(median ?? 0, MidpointRounding.AwayFromZero);
        return new EditionChangeSegment(
            StartIndex: start,
            EndIndex: end,
            FirstReferenceMs: anchors[start].ReferenceAnchorMs,
            LastReferenceMs: anchors[end - 1].ReferenceAnchorMs,
            OffsetMs: offset,
            AnchorCount: end - start);
    }

    private static double L1Cost(List<long> offsets, int start, int end)
    {
        if (end <= start)
        {
            return 0;
        }

        var terms = new List<(long OffsetMs, double Weight)>(end - start);
        for (var i = start; i < end; i++)
        {
            terms.Add((offsets[i], 1.0));
        }

        var median = OffsetEstimator.WeightedMedian(terms) ?? 0;
        double cost = 0;
        for (var i = start; i < end; i++)
        {
            cost += Math.Abs(offsets[i] - median);
        }

        return cost;
    }

    private static List<long> Offsets(List<DriftAnchor> anchors)
    {
        var offsets = new List<long>(anchors.Count);
        foreach (var anchor in anchors)
        {
            offsets.Add(anchor.LocalMs - anchor.ReferenceAnchorMs);
        }

        return offsets;
    }

    private static List<DriftAnchor> Order(IReadOnlyList<DriftAnchor>? anchors)
    {
        var list = new List<DriftAnchor>();
        if (anchors is null)
        {
            return list;
        }

        foreach (var anchor in anchors)
        {
            if (anchor is not null && anchor.Weight > 0 && !double.IsNaN(anchor.Weight))
            {
                list.Add(anchor);
            }
        }

        list.Sort(static (a, b) =>
        {
            var byRef = a.ReferenceAnchorMs.CompareTo(b.ReferenceAnchorMs);
            return byRef != 0 ? byRef : a.LocalMs.CompareTo(b.LocalMs);
        });
        return list;
    }

    private static long Median(IReadOnlyList<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = new List<long>(values);
        sorted.Sort();
        var middle = sorted.Count / 2;
        if (sorted.Count % 2 == 1)
        {
            return sorted[middle];
        }

        return (long)Math.Round(
            (sorted[middle - 1] + (double)sorted[middle]) / 2.0,
            MidpointRounding.AwayFromZero);
    }
}
