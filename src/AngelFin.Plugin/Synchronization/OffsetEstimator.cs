using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Robust constant-offset estimator (spec §6): weighted median, MAD, iterative
/// inlier consensus, residual percentiles and held-out anchor validation.
///
/// All arithmetic is deterministic and order-independent for the median; the
/// holdout split assumes the input is ordered by anchor reference time (the
/// analyzer passes matched anchors in reference order).
/// </summary>
public static class OffsetEstimator
{
    private const double MadScale = 1.4826;
    private const long HoldoutMinToleranceMs = 300;

    /// <summary>Weighted median: first offset whose cumulative weight reaches half the total.</summary>
    public static double? WeightedMedian(IReadOnlyList<(long OffsetMs, double Weight)> points)
    {
        if (points is null || points.Count == 0)
        {
            return null;
        }

        var sorted = new List<(long OffsetMs, double Weight)>(points.Count);
        double total = 0;
        foreach (var point in points)
        {
            if (point.Weight <= 0 || double.IsNaN(point.Weight))
            {
                continue;
            }

            sorted.Add(point);
            total += point.Weight;
        }

        if (sorted.Count == 0 || total <= 0)
        {
            return null;
        }

        sorted.Sort(static (a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
        var half = total / 2.0;
        double cumulative = 0;
        foreach (var point in sorted)
        {
            cumulative += point.Weight;
            if (cumulative >= half)
            {
                return point.OffsetMs;
            }
        }

        return sorted[^1].OffsetMs;
    }

    /// <summary>Weighted median of the absolute deviations from <paramref name="median"/>.</summary>
    public static double WeightedMad(IReadOnlyList<(long OffsetMs, double Weight)> points, double median)
    {
        if (points is null || points.Count == 0)
        {
            return 0;
        }

        var deviations = new List<(long OffsetMs, double Weight)>(points.Count);
        foreach (var point in points)
        {
            var deviation = (long)Math.Round(Math.Abs(point.OffsetMs - median), MidpointRounding.AwayFromZero);
            deviations.Add((deviation, point.Weight));
        }

        return WeightedMedian(deviations) ?? 0;
    }

    /// <summary>
    /// Estimates a constant offset from matched anchor offsets. <paramref name="matches"/>
    /// is the fit set in anchor reference order (used for the deterministic
    /// every-5th holdout split); <paramref name="all"/> is the same set of offsets
    /// used for the inlier ratio / outlier indices (defaults to matches when empty).
    /// Empty input returns <see cref="EstimateResult.Insufficient"/> (never throws).
    /// </summary>
    public static EstimateResult Estimate(
        IReadOnlyList<(long OffsetMs, double Weight)>? matches,
        IReadOnlyList<(long OffsetMs, double Weight)>? all,
        OffsetEstimationOptions options)
    {
        options ??= new OffsetEstimationOptions();
        var fit = matches ?? Array.Empty<(long, double)>();
        var universe = all is { Count: > 0 } ? all : fit;
        if (fit.Count == 0 || universe.Count == 0)
        {
            return EstimateResult.Insufficient;
        }

        var minTol = Math.Max(0, options.MinInlierToleranceMs);
        var maxTol = Math.Max(minTol, options.MaxInlierToleranceMs);
        var iterations = Math.Max(1, Math.Min(5, options.MaxIterations));

        var consensus = RunConsensus(fit, minTol, maxTol, iterations);
        if (consensus is null)
        {
            return EstimateResult.Insufficient;
        }

        var finalOffset = consensus.Value.Offset;
        var tolerance = consensus.Value.Tolerance;

        // Residuals over the final inliers.
        var residuals = new List<long>(consensus.Value.InlierCount);
        foreach (var point in fit)
        {
            if (Math.Abs(point.OffsetMs - finalOffset) <= tolerance)
            {
                residuals.Add(Math.Abs(point.OffsetMs - finalOffset));
            }
        }

        var medianResidual = NearestRank(residuals, 0.50);
        var p95Residual = NearestRank(residuals, 0.95);

        // Inlier ratio / outlier indices over the universe.
        var outliers = new List<int>();
        for (var i = 0; i < universe.Count; i++)
        {
            if (Math.Abs(universe[i].OffsetMs - finalOffset) > tolerance)
            {
                outliers.Add(i);
            }
        }

        var inlierCount = universe.Count - outliers.Count;
        var inlierRatio = universe.Count == 0 ? 0 : inlierCount / (double)universe.Count;

        // Holdout validation: every 5th anchor (indices 4, 9, 14, ...) in fit order.
        var holdoutPoints = new List<(long OffsetMs, double Weight)>();
        var fitPoints = new List<(long OffsetMs, double Weight)>();
        for (var i = 0; i < fit.Count; i++)
        {
            if (i % 5 == 4)
            {
                holdoutPoints.Add(fit[i]);
            }
            else
            {
                fitPoints.Add(fit[i]);
            }
        }

        double holdoutCoverage = 0;
        long holdoutMedianResidual = 0;
        var holdoutInsufficient = holdoutPoints.Count < 3;
        if (!holdoutInsufficient && fitPoints.Count > 0)
        {
            var fitResult = RunConsensus(fitPoints, minTol, maxTol, iterations);
            if (fitResult is not null)
            {
                var fitOffset = fitResult.Value.Offset;
                var holdoutTolerance = Math.Max(HoldoutMinToleranceMs, 2 * fitResult.Value.Tolerance);
                var within = 0;
                var holdoutResiduals = new List<long>(holdoutPoints.Count);
                foreach (var point in holdoutPoints)
                {
                    var residual = Math.Abs(point.OffsetMs - fitOffset);
                    holdoutResiduals.Add(residual);
                    if (residual <= holdoutTolerance)
                    {
                        within++;
                    }
                }

                holdoutCoverage = within / (double)holdoutPoints.Count;
                holdoutMedianResidual = NearestRank(holdoutResiduals, 0.50);
            }
            else
            {
                holdoutInsufficient = true;
            }
        }

        return new EstimateResult(
            Sufficient: true,
            OffsetMs: (long)Math.Round((double)finalOffset, MidpointRounding.AwayFromZero),
            MedianResidualMs: medianResidual,
            P95ResidualMs: p95Residual,
            InlierRatio: Math.Round(inlierRatio, 4),
            ScaledMad: Math.Round(consensus.Value.ScaledMad, 4),
            ToleranceMs: tolerance,
            InlierCount: consensus.Value.InlierCount,
            OutlierCount: outliers.Count,
            Outliers: outliers,
            HoldoutCoverage: Math.Round(holdoutCoverage, 4),
            HoldoutMedianResidualMs: holdoutMedianResidual,
            HoldoutCount: holdoutPoints.Count,
            HoldoutInsufficient: holdoutInsufficient);
    }

    private static (long Offset, long Tolerance, double ScaledMad, int InlierCount)? RunConsensus(
        IReadOnlyList<(long OffsetMs, double Weight)> points,
        long minToleranceMs,
        long maxToleranceMs,
        int maxIterations)
    {
        if (points.Count == 0)
        {
            return null;
        }

        var median = WeightedMedian(points);
        if (median is null)
        {
            return null;
        }

        var inliers = new List<(long OffsetMs, double Weight)>(points);
        var tolerance = minToleranceMs;
        double scaledMad = 0;

        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            var mad = WeightedMad(inliers, median.Value);
            scaledMad = MadScale * mad;
            tolerance = (long)Math.Round(
                Math.Clamp(Math.Max(minToleranceMs, 3 * scaledMad), minToleranceMs, maxToleranceMs),
                MidpointRounding.AwayFromZero);

            var nextInliers = new List<(long OffsetMs, double Weight)>(points.Count);
            foreach (var point in points)
            {
                if (Math.Abs(point.OffsetMs - median.Value) <= tolerance)
                {
                    nextInliers.Add(point);
                }
            }

            if (nextInliers.Count == 0)
            {
                return null;
            }

            var nextMedian = WeightedMedian(nextInliers) ?? median.Value;
            var stable = nextInliers.Count == inliers.Count && Math.Abs(nextMedian - median.Value) < 0.5;
            inliers = nextInliers;
            median = nextMedian;
            if (stable)
            {
                break;
            }
        }

        return (
            (long)Math.Round(median.Value, MidpointRounding.AwayFromZero),
            tolerance,
            scaledMad,
            inliers.Count);
    }

    /// <summary>Nearest-rank percentile on residuals (0 = empty).</summary>
    private static long NearestRank(IReadOnlyList<long> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = new List<long>(values);
        sorted.Sort();
        var rank = (int)Math.Ceiling(percentile * sorted.Count);
        if (rank < 1)
        {
            rank = 1;
        }

        if (rank > sorted.Count)
        {
            rank = sorted.Count;
        }

        return sorted[rank - 1];
    }
}
