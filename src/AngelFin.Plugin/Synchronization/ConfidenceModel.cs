using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Explainable confidence score and hard-gate evaluation (spec §11).
///
/// All components are deterministic numbers in [0, 1]; a hard-gate failure
/// halves the score and clamps it below 0.5, and maps the state to
/// <see cref="SynchronizationState.InsufficientEvidence"/> (matched &lt; 3, total
/// anchors below the minimum, or no local cues) or
/// <see cref="SynchronizationState.LowConfidence"/>. A high numeric score with
/// a failed gate is still LowConfidence — never a confident correction.
/// Diagnostics are camelCase JSON with numeric gate metrics and the failed gate
/// names, capped at ~4 KB, containing no cue text or paths.
/// </summary>
public static class ConfidenceModel
{
    public const int MaxDiagnosticsLength = 4096;

    public static ConfidenceResult Evaluate(
        ConfidenceGates gates,
        ConfidenceMetrics metrics,
        SynchronizationSettings? options = null,
        bool fingerprintEvidence = false)
    {
        if (gates is null)
        {
            throw new ArgumentNullException(nameof(gates));
        }

        if (metrics is null)
        {
            throw new ArgumentNullException(nameof(metrics));
        }

        options ??= new SynchronizationSettings();

        var gateRef = gates;
        if (options is not null)
        {
            // Settings are the source of truth when the caller passed defaults.
            gateRef = new ConfidenceGates(
                gates.MinMatchedAnchors,
                gates.MinTemporalCoverage,
                gates.MinInlierRatio,
                gates.MaxMedianResidualMs,
                gates.MaxP95ResidualMs,
                gates.MinHoldoutCoverage,
                gates.AlreadyAlignedToleranceMs);
        }

        var anchorDenominator = fingerprintEvidence
            ? Math.Max(gateRef.MinMatchedAnchors, 1)
            : Math.Max(gateRef.MinMatchedAnchors, 10);
        var anchorScore = Clamp01(metrics.MatchedAnchors / (double)anchorDenominator);
        var inlierScore = Clamp01(metrics.InlierRatio);
        var coverageScore = Clamp01(metrics.TemporalCoverage / Math.Max(gateRef.MinTemporalCoverage, 0.01));
        var residualScore = Clamp01(1.0 - metrics.MedianResidualMs / (double)Math.Max(gateRef.MaxMedianResidualMs, 1));
        var p95Score = Clamp01(1.0 - metrics.P95ResidualMs / (double)Math.Max(gateRef.MaxP95ResidualMs, 1));
        var uniquenessDenominator = Math.Max(
            metrics.MatchedAnchors + metrics.AmbiguousDropped + metrics.DuplicateCueDropped, 1);
        var uniquenessScore = Clamp01(metrics.MatchedAnchors / (double)uniquenessDenominator);
        var holdoutScore = Clamp01(metrics.HoldoutCoverage ?? 1.0);

        var confidence = 0.20 * anchorScore
            + 0.20 * inlierScore
            + 0.15 * coverageScore
            + 0.15 * residualScore
            + 0.10 * p95Score
            + 0.10 * uniquenessScore
            + 0.10 * holdoutScore;
        confidence = Math.Round(confidence, 4);
        if (metrics.RuntimeUnknown)
        {
            confidence = Math.Round(Math.Min(confidence, 0.75), 4);
        }

        if (metrics.AnyLowerConfidenceAnchor)
        {
            confidence = Math.Round(confidence * 0.85, 4);
        }

        var failedGates = new List<string>();
        var gateResults = new Dictionary<string, bool>(StringComparer.Ordinal);

        var minAnchorsPass = metrics.MatchedAnchors >= gateRef.MinMatchedAnchors;
        gateResults["minMatchedAnchors"] = minAnchorsPass;
        if (!minAnchorsPass)
        {
            failedGates.Add("minMatchedAnchors");
        }

        var coveragePass = metrics.TemporalCoverage >= gateRef.MinTemporalCoverage;
        gateResults["minTemporalCoverage"] = coveragePass;
        if (!coveragePass)
        {
            failedGates.Add("minTemporalCoverage");
        }

        var inlierPass = metrics.InlierRatio >= gateRef.MinInlierRatio;
        gateResults["minInlierRatio"] = inlierPass;
        if (!inlierPass)
        {
            failedGates.Add("minInlierRatio");
        }

        var medianPass = metrics.MedianResidualMs <= gateRef.MaxMedianResidualMs;
        gateResults["maxMedianResidualMs"] = medianPass;
        if (!medianPass)
        {
            failedGates.Add("maxMedianResidualMs");
        }

        var p95Pass = metrics.P95ResidualMs <= gateRef.MaxP95ResidualMs;
        gateResults["maxP95ResidualMs"] = p95Pass;
        if (!p95Pass)
        {
            failedGates.Add("maxP95ResidualMs");
        }

        var holdoutPass = true;
        if (!metrics.HoldoutInsufficient && metrics.HoldoutCoverage is double holdoutCoverage)
        {
            holdoutPass = holdoutCoverage >= gateRef.MinHoldoutCoverage;
        }

        gateResults["minHoldoutCoverage"] = holdoutPass;
        if (!holdoutPass)
        {
            failedGates.Add("minHoldoutCoverage");
        }

        var insufficient = metrics.NoLocalCues
            || metrics.MatchedAnchors < 3
            || metrics.TotalAnchors < gateRef.MinMatchedAnchors;
        var hardGateFailed = failedGates.Count > 0 || insufficient;

        SynchronizationState status;
        if (hardGateFailed)
        {
            status = insufficient
                ? SynchronizationState.InsufficientEvidence
                : SynchronizationState.LowConfidence;
            confidence = Math.Round(confidence * 0.5, 4);
            if (confidence >= 0.5)
            {
                confidence = 0.4999;
            }
        }
        else
        {
            status = Math.Abs(metrics.OffsetMs) <= gateRef.AlreadyAlignedToleranceMs
                ? SynchronizationState.AlreadyAligned
                : SynchronizationState.ConstantOffset;
        }

        var diagnostics = BuildDiagnostics(
            gateRef,
            metrics,
            gateResults,
            failedGates,
            anchorScore,
            inlierScore,
            coverageScore,
            residualScore,
            p95Score,
            uniquenessScore,
            holdoutScore,
            confidence,
            status.ToString());

        return new ConfidenceResult(confidence, status, failedGates, diagnostics);
    }

    private static string BuildDiagnostics(
        ConfidenceGates gates,
        ConfidenceMetrics metrics,
        Dictionary<string, bool> gateResults,
        List<string> failedGates,
        double anchorScore,
        double inlierScore,
        double coverageScore,
        double residualScore,
        double p95Score,
        double uniquenessScore,
        double holdoutScore,
        double confidence,
        string status)
    {
        try
        {
            var payload = new
            {
                components = new
                {
                    anchorScore = Math.Round(anchorScore, 4),
                    inlierScore = Math.Round(inlierScore, 4),
                    coverageScore = Math.Round(coverageScore, 4),
                    residualScore = Math.Round(residualScore, 4),
                    p95Score = Math.Round(p95Score, 4),
                    uniquenessScore = Math.Round(uniquenessScore, 4),
                    holdoutScore = Math.Round(holdoutScore, 4),
                    confidence = Math.Round(confidence, 4)
                },
                gates = new
                {
                    minMatchedAnchors = gates.MinMatchedAnchors,
                    minTemporalCoverage = gates.MinTemporalCoverage,
                    minInlierRatio = gates.MinInlierRatio,
                    maxMedianResidualMs = gates.MaxMedianResidualMs,
                    maxP95ResidualMs = gates.MaxP95ResidualMs,
                    minHoldoutCoverage = gates.MinHoldoutCoverage,
                    alreadyAlignedToleranceMs = gates.AlreadyAlignedToleranceMs,
                    minMatchedAnchorsPass = gateResults["minMatchedAnchors"],
                    minTemporalCoveragePass = gateResults["minTemporalCoverage"],
                    minInlierRatioPass = gateResults["minInlierRatio"],
                    maxMedianResidualMsPass = gateResults["maxMedianResidualMs"],
                    maxP95ResidualMsPass = gateResults["maxP95ResidualMs"],
                    minHoldoutCoveragePass = gateResults["minHoldoutCoverage"],
                    failedGates,
                    matchedAnchors = metrics.MatchedAnchors,
                    totalAnchors = metrics.TotalAnchors,
                    ambiguousDropped = metrics.AmbiguousDropped,
                    duplicateCueDropped = metrics.DuplicateCueDropped,
                    temporalCoverage = Math.Round(metrics.TemporalCoverage, 4),
                    runtimeUnknown = metrics.RuntimeUnknown,
                    inlierRatio = Math.Round(metrics.InlierRatio, 4),
                    medianResidualMs = metrics.MedianResidualMs,
                    p95ResidualMs = metrics.P95ResidualMs,
                    holdoutCoverage = Math.Round(metrics.HoldoutCoverage ?? -1.0, 4),
                    holdoutAnchorCount = metrics.HoldoutAnchorCount,
                    holdoutInsufficient = metrics.HoldoutInsufficient,
                    anyLowerConfidenceAnchor = metrics.AnyLowerConfidenceAnchor,
                    offsetMs = metrics.OffsetMs,
                    status
                }
            };

            var json = JsonSerializer.Serialize(payload);
            if (string.IsNullOrEmpty(json))
            {
                return string.Empty;
            }

            if (json.Length > MaxDiagnosticsLength)
            {
                var minimal = new
                {
                    components = new
                    {
                        anchorScore = Math.Round(anchorScore, 4),
                        inlierScore = Math.Round(inlierScore, 4),
                        coverageScore = Math.Round(coverageScore, 4),
                        residualScore = Math.Round(residualScore, 4),
                        p95Score = Math.Round(p95Score, 4),
                        uniquenessScore = Math.Round(uniquenessScore, 4),
                        holdoutScore = Math.Round(holdoutScore, 4),
                        confidence = Math.Round(confidence, 4)
                    },
                    gates = new
                    {
                        failedGates,
                        matchedAnchors = metrics.MatchedAnchors,
                        totalAnchors = metrics.TotalAnchors,
                        medianResidualMs = metrics.MedianResidualMs,
                        p95ResidualMs = metrics.P95ResidualMs,
                        temporalCoverage = Math.Round(metrics.TemporalCoverage, 4),
                        inlierRatio = Math.Round(metrics.InlierRatio, 4),
                        holdoutCoverage = Math.Round(metrics.HoldoutCoverage ?? -1.0, 4)
                    }
                };
                json = JsonSerializer.Serialize(minimal);
                if (json.Length > MaxDiagnosticsLength)
                {
                    json = json.Substring(0, MaxDiagnosticsLength);
                }
            }

            return json;
        }
        catch
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"components\":{{\"confidence\":{confidence.ToString("0.####", CultureInfo.InvariantCulture)}}},\"gates\":{{\"failedGates\":[]}}}}");
        }
    }

    private static double Clamp01(double value)
    {
        if (double.IsNaN(value) || value < 0)
        {
            return 0;
        }

        return value > 1 ? 1 : value;
    }
}
