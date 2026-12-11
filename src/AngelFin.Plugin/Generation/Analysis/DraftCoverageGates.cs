using System;
using System.Collections.Generic;
using System.Globalization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis;

/// <summary>
/// Draft-time coverage gates (spec §6.3/§7): skip coverage is the summed
/// duration of skip-action entries divided by the edition runtime; a warning
/// trips at 15% and a hard cap at 30%. Applied when the draft is assembled
/// (at draft time, not playback time).
/// </summary>
public static class DraftCoverageGates
{
    /// <summary>
    /// Evaluates skip coverage for the given entries against the runtime.
    /// Only entries whose recommended action is <c>skip</c> count; mutes are
    /// gated separately. A zero/negative runtime is treated as unknown:
    /// coverage evaluates to 0 and no threshold trips.
    /// </summary>
    public static CoverageGateDecision Evaluate(
        IReadOnlyList<FilterEntry> entries, long runtimeMs)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var skipMs = 0L;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.RecommendedAction, "skip", StringComparison.Ordinal))
            {
                continue;
            }

            // Clamp malformed (negative) intervals at zero so a bad entry can
            // only understate, never overstate, coverage.
            var duration = entry.EndMs - entry.StartMs;
            if (duration > 0)
            {
                skipMs += duration;
            }
        }

        if (runtimeMs <= 0)
        {
            return new CoverageGateDecision(
                0.0,
                ExceedsWarning: false,
                ExceedsHardCap: false,
                Messages: ["Runtime is zero or negative; skip coverage could not be evaluated."]);
        }

        var coverage = (double)skipMs / runtimeMs;
        var exceedsWarning = coverage >= CoverageGateDecision.WarningThreshold;
        var exceedsHardCap = coverage >= CoverageGateDecision.HardCapThreshold;

        var messages = new List<string>();
        if (exceedsWarning)
        {
            messages.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Skip coverage {0} of runtime exceeds the 15% warning threshold.",
                FormatPercent(coverage)));
        }

        if (exceedsHardCap)
        {
            messages.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Skip coverage {0} of runtime exceeds the 30% hard cap.",
                FormatPercent(coverage)));
        }

        return new CoverageGateDecision(coverage, exceedsWarning, exceedsHardCap, messages);
    }

    private static string FormatPercent(double coverage) =>
        (coverage * 100d).ToString("0.#", CultureInfo.InvariantCulture) + "%";
}
