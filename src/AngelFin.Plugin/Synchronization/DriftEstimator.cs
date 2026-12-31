using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Synchronization;

/// <summary>One matched anchor pair used for drift / edition-change analysis.</summary>
public sealed record DriftAnchor(long ReferenceAnchorMs, long LocalMs, double Weight);

/// <summary>Result of one drift-model fit (constant or linear) with holdout diagnostics.</summary>
public sealed record DriftModelFit(
    bool Valid,
    double Scale,
    long OffsetMs,
    double InlierRatio,
    long MedianResidualMs,
    long P95ResidualMs,
    long HoldoutMedianResidualMs,
    double HoldoutCoverage,
    bool HoldoutInsufficient,
    int HoldoutCount,
    double TemporalCoverage,
    string? SnappedRatioName,
    IReadOnlyList<string> FailedGates)
{
    public static readonly DriftModelFit Invalid = new(
        Valid: false,
        Scale: 1.0,
        OffsetMs: 0,
        InlierRatio: 0,
        MedianResidualMs: 0,
        P95ResidualMs: 0,
        HoldoutMedianResidualMs: long.MaxValue,
        HoldoutCoverage: 0,
        HoldoutInsufficient: true,
        HoldoutCount: 0,
        TemporalCoverage: 0,
        SnappedRatioName: null,
        FailedGates: Array.Empty<string>());
}

/// <summary>Combined constant-vs-linear drift study.</summary>
public sealed record DriftStudyResult(
    DriftModelFit Constant,
    DriftModelFit Linear,
    bool LinearWins,
    int AnchorsFirstThird,
    int AnchorsMiddleThird,
    int AnchorsLastThird,
    double? FrameRateHint,
    IReadOnlyList<string> FailedGates)
{
    public long ConstantOffsetMs => Constant.OffsetMs;
}

/// <summary>
/// Wave 3 linear-drift estimation and model selection (spec §7).
///
/// Model: <c>localMs = referenceMs * scaleFactor + offsetMs</c>; the drift
/// candidate is a weighted least-squares line through the matched anchor pairs
/// with <c>x = ReferenceAnchorMs</c> and <c>y = LocalMs - ReferenceAnchorMs =
/// (scale - 1) * x + offset</c>. Known frame-rate ratios are snapping hints
/// only: a fitted scale within <c>driftSnapTolerance</c> of a rational ratio is
/// replaced by the exact ratio and the offset is recomputed as the weighted
/// median of <c>LocalMs - round(ReferenceAnchorMs * scale)</c>.
///
/// Linear correction is selected only when it materially improves the held-out
/// fit over the constant model: deterministic every-5th holdout split,
/// infinite-weight linear residuals on training data, holdout median residual
/// ≤ 0.7 × the constant model's and at least 40 ms smaller, anchors present in
/// all three thirds of the runtime (<c>driftMinAnchorsPerThird</c> each), the
/// inlier ratio ≥ <c>minInlierRatio</c> and <c>|scale - 1| ≤
/// maxAutomaticScaleDelta</c>. Otherwise the constant model wins (or the
/// analyzer falls back to the W2 confidence gates).
/// </summary>
public static class DriftEstimator
{
    private const double MadScale = 1.4826;
    private const long HoldoutMinToleranceMs = 300;
    private const double MaterialImprovementRatio = 0.7;
    private const long MaterialImprovementMinMs = 40;

    public sealed record KnownRatio(string Name, double Ratio);

    // 23.976 = 24000/1001, 29.97 = 30000/1001. Hints only — anchor evidence wins.
    public static readonly IReadOnlyList<KnownRatio> KnownRatios = new[]
    {
        new KnownRatio("24 / (24000/1001)", 24.0 / (24000.0 / 1001.0)),
        new KnownRatio("(24000/1001) / 24", (24000.0 / 1001.0) / 24.0),
        new KnownRatio("25 / (24000/1001)", 25.0 / (24000.0 / 1001.0)),
        new KnownRatio("(24000/1001) / 25", (24000.0 / 1001.0) / 25.0),
        new KnownRatio("25 / 24", 25.0 / 24.0),
        new KnownRatio("24 / 25", 24.0 / 25.0),
        new KnownRatio("30 / (24000/1001)", 30.0 / (24000.0 / 1001.0)),
        new KnownRatio("(24000/1001) / 30", (24000.0 / 1001.0) / 30.0),
        new KnownRatio("30 / (30000/1001)", 30.0 / (30000.0 / 1001.0)),
        new KnownRatio("(30000/1001) / 30", (30000.0 / 1001.0) / 30.0),
        new KnownRatio("25 / (30000/1001)", 25.0 / (30000.0 / 1001.0)),
        new KnownRatio("(30000/1001) / 25", (30000.0 / 1001.0) / 25.0)
    };

    /// <summary>
    /// Evaluates the constant and linear drift hypotheses. Never throws for
    /// valid inputs; empty/short input returns invalid/constant fits.
    /// </summary>
    public static DriftStudyResult Evaluate(
        IReadOnlyList<DriftAnchor>? anchors,
        long? runtimeMs,
        SynchronizationSettings? settings,
        double? frameRateHint = null)
    {
        settings ??= new SynchronizationSettings().Clamp();
        var ordered = Order(anchors);
        var failed = new List<string>();

        if (ordered.Count == 0)
        {
            return new DriftStudyResult(
                DriftModelFit.Invalid,
                DriftModelFit.Invalid,
                LinearWins: false,
                AnchorsFirstThird: 0,
                AnchorsMiddleThird: 0,
                AnchorsLastThird: 0,
                FrameRateHint: frameRateHint,
                FailedGates: new[] { "emptyAnchors" });
        }

        // ---- constant model (W2 estimator on the training split) ----
        var training = new List<DriftAnchor>(ordered.Count);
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

        var constants = OffsetList(ordered);
        var constantEstimate = OffsetEstimator.Estimate(constants, constants, OffsetEstimationOptions.From(settings));
        var trainingConstants = OffsetList(training);
        var trainingEstimate = trainingConstants.Count > 0
            ? OffsetEstimator.Estimate(trainingConstants, trainingConstants, OffsetEstimationOptions.From(settings))
            : EstimateResult.Insufficient;

        var constantOffset = constantEstimate.Sufficient ? constantEstimate.OffsetMs : 0;
        var constantHoldoutResidual = 0L;
        var constantHoldoutCoverage = 0.0;
        var constantHoldoutInsufficient = holdout.Count < 3;
        if (trainingEstimate.Sufficient && holdout.Count > 0)
        {
            var residuals = new List<long>(holdout.Count);
            var tol = Math.Max(HoldoutMinToleranceMs, 2 * trainingEstimate.ToleranceMs);
            var within = 0;
            foreach (var point in holdout)
            {
                var residual = Math.Abs((point.LocalMs - point.ReferenceAnchorMs) - trainingEstimate.OffsetMs);
                residuals.Add(residual);
                if (residual <= tol)
                {
                    within++;
                }
            }

            constantHoldoutResidual = Median(residuals);
            constantHoldoutCoverage = within / (double)holdout.Count;
        }
        else if (holdout.Count == 0)
        {
            constantHoldoutInsufficient = true;
        }

        var constantFailed = new List<string>();
        if (!constantEstimate.Sufficient)
        {
            constantFailed.Add("noConstantConsensus");
        }

        var constantFit = new DriftModelFit(
            Valid: constantEstimate.Sufficient,
            Scale: 1.0,
            OffsetMs: constantOffset,
            InlierRatio: constantEstimate.InlierRatio,
            MedianResidualMs: constantEstimate.MedianResidualMs,
            P95ResidualMs: constantEstimate.P95ResidualMs,
            HoldoutMedianResidualMs: constantHoldoutResidual,
            HoldoutCoverage: Math.Round(constantHoldoutCoverage, 4),
            HoldoutInsufficient: constantHoldoutInsufficient,
            HoldoutCount: holdout.Count,
            TemporalCoverage: TemporalCoverageOf(ordered, i => true, runtimeMs),
            SnappedRatioName: null,
            FailedGates: constantFailed);

        // ---- linear model (training fit drives holdout gates) ----
        var linearFailed = new List<string>();
        var trainingFit = FitLinear(training, settings, linearFailed, out var trainingTolerance);
        var linearFit = FitLinear(ordered, settings, linearFailed, out var fullTolerance);

        var thirds = ThirdCounts(ordered, runtimeMs);
        var minPerThird = Math.Max(0, settings.DriftMinAnchorsPerThird);
        if (thirds.First < minPerThird || thirds.Middle < minPerThird || thirds.Last < minPerThird)
        {
            AddUnique(linearFailed, "driftMinAnchorsPerThird");
        }

        var linearHoldoutResidual = long.MaxValue;
        var linearHoldoutCoverage = 0.0;
        var linearHoldoutInsufficient = holdout.Count < 3;
        if (trainingFit is not null && holdout.Count > 0)
        {
            var residuals = new List<long>(holdout.Count);
            var tol = Math.Max(HoldoutMinToleranceMs, 2 * trainingTolerance);
            var within = 0;
            foreach (var point in holdout)
            {
                var predicted = (long)Math.Round(
                    point.ReferenceAnchorMs * trainingFit.Scale + trainingFit.Offset,
                    MidpointRounding.AwayFromZero);
                var residual = Math.Abs(point.LocalMs - predicted);
                residuals.Add(residual);
                if (residual <= tol)
                {
                    within++;
                }
            }

            linearHoldoutResidual = Median(residuals);
            linearHoldoutCoverage = within / (double)holdout.Count;
        }
        else if (holdout.Count == 0)
        {
            linearHoldoutInsufficient = true;
        }

        var trainingCount = Math.Max(training.Count, 1);
        var trainingInlierRatio = trainingFit is null ? 0 : trainingFit.InlierCount / (double)trainingCount;
        if (trainingFit is null)
        {
            AddUnique(linearFailed, "noLinearFit");
        }
        else
        {
            if (trainingInlierRatio < settings.MinInlierRatio)
            {
                AddUnique(linearFailed, "minInlierRatio");
            }

            if (trainingFit.Scale < TimelineTransformer.MinScaleFactor
                || trainingFit.Scale > TimelineTransformer.MaxScaleFactor)
            {
                AddUnique(linearFailed, "scaleOutOfBounds");
            }

            if (Math.Abs(trainingFit.Scale - 1.0) > settings.MaxAutomaticScaleDelta)
            {
                AddUnique(linearFailed, "maxAutomaticScaleDelta");
            }

            // Material holdout improvement over the constant model.
            if (trainingEstimate.Sufficient)
            {
                var constantResidual = Math.Max(0, constantHoldoutResidual);
                var improvesByRatio = linearHoldoutResidual <= MaterialImprovementRatio * constantResidual;
                var improvesByMs = constantResidual - linearHoldoutResidual >= MaterialImprovementMinMs;
                if (!(improvesByRatio && improvesByMs))
                {
                    AddUnique(linearFailed, "holdoutNotMateriallyBetter");
                }
            }
            else
            {
                AddUnique(linearFailed, "noConstantBaseline");
            }

            if (!linearHoldoutInsufficient && linearHoldoutCoverage < settings.MinHoldoutCoverage)
            {
                AddUnique(linearFailed, "minHoldoutCoverage");
            }
        }

        var linearValid = linearFit is not null;
        var linearFitScale = linearFit?.Scale ?? 1.0;
        var linearFitOffset = linearFit?.Offset ?? 0;
        var linearFitInlierRatio = linearFit is null ? 0 : linearFit.InlierCount / (double)Math.Max(ordered.Count, 1);
        var linearFitMedianResidual = linearFit?.MedianResidualMs ?? 0;
        var linearFitP95Residual = linearFit?.P95ResidualMs ?? 0;
        var linearTemporalCoverage = TemporalCoverageOf(
            ordered,
            linearFit is null ? _ => false : linearFit.IsInlier,
            runtimeMs);

        var linearFitRecord = new DriftModelFit(
            Valid: linearValid,
            Scale: linearFitScale,
            OffsetMs: linearFitOffset,
            InlierRatio: Math.Round(linearFitInlierRatio, 4),
            MedianResidualMs: linearFitMedianResidual,
            P95ResidualMs: linearFitP95Residual,
            HoldoutMedianResidualMs: linearHoldoutResidual,
            HoldoutCoverage: Math.Round(linearHoldoutCoverage, 4),
            HoldoutInsufficient: linearHoldoutInsufficient,
            HoldoutCount: holdout.Count,
            TemporalCoverage: linearTemporalCoverage,
            SnappedRatioName: linearFit?.SnappedRatioName ?? trainingFit?.SnappedRatioName,
            FailedGates: linearFailed);

        var linearWins = linearValid && linearFailed.Count == 0;

        return new DriftStudyResult(
            Constant: constantFit,
            Linear: linearFitRecord,
            LinearWins: linearWins,
            AnchorsFirstThird: thirds.First,
            AnchorsMiddleThird: thirds.Middle,
            AnchorsLastThird: thirds.Last,
            FrameRateHint: orderFrameRate(frameRateHint),
            FailedGates: linearFailed);
    }

    /// <summary>
    /// Fits a robust weighted line on the supplied anchors. Returns null when
    /// the fit is structurally unusable (constant variance too small, scale
    /// out of bounds, ill-conditioned). Known-ratio snapping is applied here.
    /// </summary>
    private sealed record LinearFit(
        double Scale,
        long Offset,
        double Tolerance,
        long MedianResidualMs,
        long P95ResidualMs,
        int InlierCount,
        string? SnappedRatioName,
        Func<int, bool> IsInlier);

    private static LinearFit? FitLinear(
        IReadOnlyList<DriftAnchor> points,
        SynchronizationSettings settings,
        List<string> failedGates,
        out long toleranceMs)
    {
        toleranceMs = 0;
        if (points is null || points.Count < 3)
        {
            return null;
        }

        var current = new List<int>(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            current.Add(i);
        }

        double finalScale = 1.0;
        double finalOffset = 0;
        double finalTolerance = 0;
        HashSet<int>? finalKept = null;
        string? snappedName = null;

        for (var iteration = 0; iteration < 3; iteration++)
        {
            if (!TryWeightedLine(points, current, out var scale, out var offset))
            {
                AddUnique(failedGates, "illConditionedLinearFit");
                return null;
            }

            if (Math.Abs(scale - 1.0) < 1e-9)
            {
                AddUnique(failedGates, "illConditionedLinearFit");
                return null;
            }

            // Bounds on the raw fitted scale before any snapping hint.
            if (!double.IsFinite(scale)
                || scale < TimelineTransformer.MinScaleFactor
                || scale > TimelineTransformer.MaxScaleFactor)
            {
                AddUnique(failedGates, "scaleOutOfBounds");
                return null;
            }

            var snapped = TrySnapToKnownRatio(scale, settings.DriftSnapTolerance, out var exactRatio, out var exactName);
            if (snapped)
            {
                snappedName = exactName;
                scale = exactRatio;
                if (!TrySnappedOffset(points, current, scale, out offset))
                {
                    return null;
                }
            }

            var residuals = new List<(long OffsetMs, double Weight)>(current.Count);
            foreach (var index in current)
            {
                var point = points[index];
                var predicted = (long)Math.Round(
                    point.ReferenceAnchorMs * scale + offset, MidpointRounding.AwayFromZero);
                residuals.Add((point.LocalMs - predicted, 1.0));
            }

            var medianResidual = OffsetEstimator.WeightedMedian(residuals) ?? 0;
            var mad = OffsetEstimator.WeightedMad(residuals, medianResidual);
            var tolerance = (long)Math.Round(
                Math.Clamp(
                    Math.Max(settings.MinInlierToleranceMs, 3 * MadScale * mad),
                    settings.MinInlierToleranceMs,
                    Math.Max(settings.MinInlierToleranceMs, settings.MaxInlierToleranceMs)),
                MidpointRounding.AwayFromZero);

            var kept = new List<int>(points.Count);
            foreach (var index in current)
            {
                var point = points[index];
                var predicted = (long)Math.Round(
                    point.ReferenceAnchorMs * scale + offset, MidpointRounding.AwayFromZero);
                if (Math.Abs(point.LocalMs - predicted) <= tolerance)
                {
                    kept.Add(index);
                }
            }

            if (kept.Count < 3)
            {
                AddUnique(failedGates, "tooFewLinearInliers");
                return null;
            }

            finalScale = scale;
            finalOffset = offset;
            finalTolerance = tolerance;
            finalKept = new HashSet<int>(kept);
            toleranceMs = tolerance;
            if (kept.Count == current.Count)
            {
                break;
            }

            current = kept;
        }

        if (finalKept is null)
        {
            return null;
        }

        if (snappedName is not null)
        {
            snappedName = TrySnapName(settings.DriftSnapTolerance, finalScale);
        }

        var residualsFinal = new List<long>(finalKept.Count);
        foreach (var index in finalKept)
        {
            var point = points[index];
            var predicted = (long)Math.Round(
                point.ReferenceAnchorMs * finalScale + finalOffset, MidpointRounding.AwayFromZero);
            residualsFinal.Add(Math.Abs(point.LocalMs - predicted));
        }

        var keptSet = finalKept;
        return new LinearFit(
            Scale: finalScale,
            Offset: (long)Math.Round(finalOffset, MidpointRounding.AwayFromZero),
            Tolerance: finalTolerance,
            MedianResidualMs: NearestRank(residualsFinal, 0.50),
            P95ResidualMs: NearestRank(residualsFinal, 0.95),
            InlierCount: keptSet.Count,
            SnappedRatioName: snappedName,
            IsInlier: index => keptSet.Contains(index));
    }

    private static bool TryWeightedLine(
        IReadOnlyList<DriftAnchor> points,
        List<int> indices,
        out double scale,
        out double offset)
    {
        scale = 1.0;
        offset = 0;
        double wSum = 0;
        double xMean = 0;
        double yMean = 0;
        for (var i = 0; i < indices.Count; i++)
        {
            var point = points[indices[i]];
            var w = EffectiveWeight(point.Weight);
            wSum += w;
            xMean += w * point.ReferenceAnchorMs;
            yMean += w * (point.LocalMs - point.ReferenceAnchorMs);
        }

        if (wSum <= 0)
        {
            return false;
        }

        xMean /= wSum;
        yMean /= wSum;

        double varX = 0;
        double cov = 0;
        for (var i = 0; i < indices.Count; i++)
        {
            var point = points[indices[i]];
            var w = EffectiveWeight(point.Weight);
            var dx = point.ReferenceAnchorMs - xMean;
            var dy = (point.LocalMs - point.ReferenceAnchorMs) - yMean;
            varX += w * dx * dx;
            cov += w * dx * dy;
        }

        var varW = varX / wSum;
        if (varW < 1.0 || varX <= 0)
        {
            return false;
        }

        var slope = cov / varX;
        var intercept = yMean - slope * xMean;
        scale = 1.0 + slope;
        offset = intercept;
        return double.IsFinite(scale) && double.IsFinite(offset);
    }

    private static bool TrySnappedOffset(
        IReadOnlyList<DriftAnchor> points,
        List<int> indices,
        double scale,
        out double offset)
    {
        var terms = new List<(long OffsetMs, double Weight)>(indices.Count);
        foreach (var index in indices)
        {
            var point = points[index];
            var scaled = (long)Math.Round(
                point.ReferenceAnchorMs * scale, MidpointRounding.AwayFromZero);
            terms.Add((point.LocalMs - scaled, EffectiveWeight(point.Weight)));
        }

        var median = OffsetEstimator.WeightedMedian(terms);
        offset = median ?? 0;
        return median is not null;
    }

    private static bool TrySnapToKnownRatio(
        double scale,
        double tolerance,
        out double exactRatio,
        out string name)
    {
        exactRatio = scale;
        name = string.Empty;
        if (tolerance <= 0 || !double.IsFinite(scale))
        {
            return false;
        }

        foreach (var pair in KnownRatios)
        {
            if (Math.Abs(scale - pair.Ratio) <= tolerance)
            {
                exactRatio = pair.Ratio;
                name = pair.Name;
                return true;
            }
        }

        return false;
    }

    private static string? TrySnapName(double tolerance, double scale)
    {
        if (TrySnapToKnownRatio(scale, tolerance, out _, out var name))
        {
            return name;
        }

        return null;
    }

    private static List<(long OffsetMs, double Weight)> OffsetList(IReadOnlyList<DriftAnchor> anchors)
    {
        var list = new List<(long OffsetMs, double Weight)>(anchors.Count);
        foreach (var anchor in anchors)
        {
            list.Add((anchor.LocalMs - anchor.ReferenceAnchorMs, EffectiveWeight(anchor.Weight)));
        }

        return list;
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

    private static double EffectiveWeight(double weight) =>
        weight > 0 && !double.IsNaN(weight) ? weight : 1.0;

    private static (int First, int Middle, int Last) ThirdCounts(
        IReadOnlyList<DriftAnchor> anchors,
        long? runtimeMs)
    {
        var denominator = runtimeMs is > 0 ? runtimeMs.Value : 0L;
        if (denominator <= 0)
        {
            foreach (var anchor in anchors)
            {
                if (anchor.ReferenceAnchorMs > denominator)
                {
                    denominator = anchor.ReferenceAnchorMs;
                }
            }
        }

        if (denominator <= 0)
        {
            denominator = 1;
        }

        int first = 0, middle = 0, last = 0;
        foreach (var anchor in anchors)
        {
            var scaled = anchor.ReferenceAnchorMs * 3.0 / denominator;
            var third = scaled < 1.0 ? 0 : scaled < 2.0 ? 1 : 2;
            if (third == 0)
            {
                first++;
            }
            else if (third == 1)
            {
                middle++;
            }
            else
            {
                last++;
            }
        }

        return (first, middle, last);
    }

    private static double TemporalCoverageOf(
        IReadOnlyList<DriftAnchor> anchors,
        Func<int, bool> include,
        long? runtimeMs)
    {
        long minLocal = long.MaxValue;
        long maxLocal = long.MinValue;
        long maxAny = 0;
        for (var i = 0; i < anchors.Count; i++)
        {
            var local = anchors[i].LocalMs;
            if (local > maxAny)
            {
                maxAny = local;
            }

            if (!include(i))
            {
                continue;
            }

            if (local < minLocal)
            {
                minLocal = local;
            }

            if (local > maxLocal)
            {
                maxLocal = local;
            }
        }

        if (minLocal > maxLocal)
        {
            return 0;
        }

        var denominator = runtimeMs is > 0 ? runtimeMs.Value : Math.Max(maxAny, 1);
        return Math.Round(Math.Clamp((maxLocal - minLocal) / (double)denominator, 0.0, 1.0), 4);
    }

    /// <summary>Order-statistic median (average of the two middle values when even).</summary>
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

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
        {
            list.Add(value);
        }
    }

    private static double? orderFrameRate(double? hint) =>
        hint is > 0 && double.IsFinite(hint.Value) ? hint : null;
}
