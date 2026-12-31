using System;
using System.Globalization;
using System.Text.Json;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Wave 9: compact Filters-table timing status pill states. One state per
/// filterId, derived from the stored automatic results / manual records.
/// </summary>
public enum SyncRowPillState
{
    /// <summary>No pill (synchronization service unavailable).</summary>
    None,

    /// <summary>Result AlreadyAligned — green pill.</summary>
    Aligned,

    /// <summary>Applicable ConstantOffset/LinearDrift result or a manual record — green pill.</summary>
    Corrected,

    /// <summary>LowConfidence / InsufficientEvidence / PossibleDifferentEdition / RequiresReview — amber pill.</summary>
    Review,

    /// <summary>Queued/in-progress or never analyzed — muted pill.</summary>
    Pending
}

/// <summary>
/// Pure UI-facing formatting helpers for synchronization state (friendly status
/// label, timing/speed adjustment text, edition-difference text). No Jellyfin
/// dependencies so the controller/dashboard can reuse it directly.
/// </summary>
public static class SynchronizationStatusFormatter
{
    /// <summary>
    /// Wave 9: classifies one stored automatic result into a row-pill state.
    /// Corrective statuses (ConstantOffset/LinearDrift) always read corrected —
    /// the offset/drift is what the user needs to see even when the advisory
    /// RequiresReview flag is set; review-only statuses read review unless the
    /// result has been approved/applied.
    /// </summary>
    public static SyncRowPillState ClassifyResult(SynchronizationResult? result)
    {
        if (result is null)
        {
            return SyncRowPillState.Pending;
        }

        switch (result.Status)
        {
            case SynchronizationState.AlreadyAligned:
                return SyncRowPillState.Aligned;

            case SynchronizationState.ConstantOffset:
            case SynchronizationState.LinearDrift:
                return SyncRowPillState.Corrected;

            case SynchronizationState.LowConfidence:
            case SynchronizationState.InsufficientEvidence:
            case SynchronizationState.PossibleDifferentEdition:
            case SynchronizationState.ManualOverride:
                return result.ApprovedForEnforcement ? SyncRowPillState.Corrected : SyncRowPillState.Review;

            case SynchronizationState.Failed:
                return SyncRowPillState.Pending;

            default:
                return result.RequiresReview ? SyncRowPillState.Review : SyncRowPillState.Pending;
        }
    }

    /// <summary>Wave 9: concise signed offset for the row pill, e.g. <c>+1.958 s</c>.</summary>
    public static string CompactOffset(long offsetMs) =>
        (offsetMs >= 0 ? "+" : string.Empty)
        + (offsetMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)
        + " s";

    /// <summary>
    /// Wave 9: coarse-snap summary for a result that carries snapped entries —
    /// <c>snapped 59/71</c> (language-entry denominator from the analyzer
    /// diagnostics when present, else just the snapped count). Null when no
    /// entry adjustments exist.
    /// </summary>
    public static string? SnappedSummary(SynchronizationResult? result)
    {
        var snapped = result?.EntryAdjustments?.Count ?? 0;
        if (snapped <= 0)
        {
            return null;
        }

        var languageEntries = SnappedLanguageEntries(result?.DiagnosticsJson);
        return languageEntries > 0
            ? string.Create(CultureInfo.InvariantCulture, $"snapped {snapped}/{languageEntries}")
            : string.Create(CultureInfo.InvariantCulture, $"snapped {snapped}");
    }

    /// <summary>Wave 9: pill text for a row state.</summary>
    public static string PillLabel(
        SyncRowPillState state,
        SynchronizationResult? result,
        ManualTimingAdjustment? manual,
        bool queued = false)
    {
        switch (state)
        {
            case SyncRowPillState.Aligned:
                return "aligned";

            case SyncRowPillState.Corrected:
            {
                var offset = manual?.OffsetMs ?? result?.OffsetMs ?? 0;
                var label = $"corrected {CompactOffset(offset)}";
                var snapped = SnappedSummary(result);
                return snapped is null ? label : label + " · " + snapped;
            }

            case SyncRowPillState.Review:
                return "review";

            default:
                if (result is null)
                {
                    return queued ? "pending" : "not analyzed";
                }

                return result.Status == SynchronizationState.Failed
                    ? "failed"
                    : queued ? "pending" : "not analyzed";
        }
    }

    /// <summary>Wave 9: hover tooltip for the row pill.</summary>
    public static string PillTitle(SyncRowPillState state, SynchronizationResult? result, bool queued = false)
    {
        switch (state)
        {
            case SyncRowPillState.Aligned:
                return "Already aligned — click to open timing panel";
            case SyncRowPillState.Corrected:
                return "Timing correction available — click to open timing panel";
            case SyncRowPillState.Review:
                return string.IsNullOrWhiteSpace(result?.ReviewReason)
                    ? "Needs review — click to open timing panel"
                    : result!.ReviewReason!;
            default:
                if (result is null)
                {
                    return queued
                        ? "Queued for analysis — click to open timing panel"
                        : "Not analyzed yet — click to open timing panel";
                }

                return result.Status == SynchronizationState.Failed
                    ? (string.IsNullOrWhiteSpace(result.ReviewReason)
                        ? "Analysis failed — click to open timing panel"
                        : result.ReviewReason!)
                    : queued ? "Queued for analysis — click to open timing panel" : "Not analyzed yet — click to open timing panel";
        }
    }

    private static int SnappedLanguageEntries(string? diagnosticsJson)
    {
        if (string.IsNullOrWhiteSpace(diagnosticsJson))
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(diagnosticsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("coarseSnap", out var coarseSnap)
                && coarseSnap.ValueKind == JsonValueKind.Object
                && coarseSnap.TryGetProperty("languageEntries", out var languageEntries)
                && languageEntries.ValueKind == JsonValueKind.Number
                && languageEntries.TryGetInt32(out var total))
            {
                return total;
            }
        }
        catch (JsonException)
        {
            // Malformed/legacy diagnostics: fall back to the snapped count alone.
        }

        return 0;
    }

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
