using System;
using System.Globalization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Pure UI-facing formatting helpers for synchronization state (friendly status
/// label, timing/speed adjustment text, edition-difference text). No Jellyfin
/// dependencies so the controller/dashboard can reuse it directly.
/// </summary>
public static class SynchronizationStatusFormatter
{
    /// <summary>
    /// Friendly status label: <c>High confidence</c> for ConstantOffset/LinearDrift
    /// with confidence ≥ min and review-free (and applied, i.e. not report-only),
    /// <c>Already aligned</c>, <c>Report-only</c>, etc.
    /// </summary>
    public static string FriendlyStatus(
        SynchronizationState state,
        double confidence,
        double minConfidence,
        bool requiresReview,
        bool reportOnly,
        bool enabled = true,
        bool disabledForRecord = false)
    {
        if (!enabled)
        {
            return "Disabled";
        }

        if (disabledForRecord)
        {
            return "Disabled for this record";
        }

        return state switch
        {
            SynchronizationState.NotAnalyzed => "Not analyzed yet",
            SynchronizationState.Analyzing => "Analyzing",
            SynchronizationState.AlreadyAligned => "Already aligned",
            SynchronizationState.ConstantOffset or SynchronizationState.LinearDrift =>
                requiresReview ? "Low confidence — review"
                : confidence < minConfidence ? "Low confidence"
                : reportOnly ? "Report-only"
                : "High confidence",
            SynchronizationState.PossibleDifferentEdition => "Possible different edition — review",
            SynchronizationState.InsufficientEvidence => "Insufficient evidence",
            SynchronizationState.LowConfidence => requiresReview ? "Low confidence — review" : "Low confidence",
            SynchronizationState.ManualOverride => requiresReview ? "Manual override — review" : "Manual override",
            SynchronizationState.Failed => "Analysis failed",
            _ => state.ToString()
        };
    }

    /// <summary>Friendly status for a cached result (null = NotAnalyzed).</summary>
    public static string FriendlyStatus(SynchronizationResult? result, SynchronizationSettings settings)
    {
        if (result is null)
        {
            return "Not analyzed yet";
        }

        return FriendlyStatus(
            result.Status,
            result.Confidence,
            settings.MinConfidence,
            result.RequiresReview,
            settings.ReportOnly || !settings.AutoApplyHighConfidence,
            settings.Enabled,
            disabledForRecord: false);
    }

    /// <summary>Formats the timing adjustment as <c>+2.400 seconds</c> / <c>0.000 seconds</c>.</summary>
    public static string TimingAdjustment(long offsetMs) =>
        (offsetMs / 1000.0).ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture) + " seconds";

    /// <summary>Formats the speed adjustment as <c>1.000000x</c>.</summary>
    public static string SpeedAdjustment(double scaleFactor) =>
        scaleFactor.ToString("0.000000", CultureInfo.InvariantCulture) + "x";

    /// <summary>Formats matched anchors as <c>47 of 49</c>.</summary>
    public static string MatchedAnchors(int matched, int total) =>
        string.Create(CultureInfo.InvariantCulture, $"{matched} of {total}");

    /// <summary>Formats a residual metric as <c>84 ms</c>.</summary>
    public static string Milliseconds(long value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value} ms");

    /// <summary>Edition-difference label for the summary row.</summary>
    public static string EditionDifferences(SynchronizationResult? result)
    {
        if (result is null)
        {
            return "None detected";
        }

        if (result.Status == SynchronizationState.PossibleDifferentEdition
            || (result.RequiresReview
                && !string.IsNullOrWhiteSpace(result.ReviewReason)
                && result.ReviewReason.Contains("edition", StringComparison.OrdinalIgnoreCase)))
        {
            if (result.DiscontinuityDeltaMs is long delta
                && result.DiscontinuityReferenceMs is long referenceMs)
            {
                var deltaSeconds = (Math.Abs(delta) / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                return $"Possible different edition (Δ {deltaSeconds} s near {FormatClock(referenceMs)})";
            }

            return "Possible different edition — review";
        }

        return "None detected";
    }

    /// <summary>Formats a millisecond offset as <c>HH:MM:SS</c> (approximate location text).</summary>
    public static string FormatClock(long milliseconds)
    {
        var totalSeconds = Math.Max(0, milliseconds) / 1000;
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00}");
    }

    /// <summary>Warning line for the dashboard when a different edition was detected.</summary>
    public static string? EditionWarning(SynchronizationResult? result)
    {
        if (result is null)
        {
            return null;
        }

        var differentEdition = result.Status == SynchronizationState.PossibleDifferentEdition
            || (result.RequiresReview
                && !string.IsNullOrWhiteSpace(result.ReviewReason)
                && result.ReviewReason.Contains("different edition", StringComparison.OrdinalIgnoreCase));
        if (!differentEdition)
        {
            return null;
        }

        if (result.DiscontinuityDeltaMs is long delta && result.DiscontinuityReferenceMs is long referenceMs)
        {
            var deltaSeconds = (Math.Abs(delta) / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            return $"warning: possible different edition — automatic correction withheld; detected a {deltaSeconds} s timing change near {FormatClock(referenceMs)}";
        }

        return "warning: possible different edition — automatic correction withheld";
    }
}
