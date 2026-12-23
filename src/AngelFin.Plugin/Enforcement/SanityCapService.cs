using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// PLG-034: §7 sanity FINAL pass — runs AFTER user preferences (post-compile,
/// post-padding, post-clustering). Pure and deterministic.
///
/// Steps:
/// 1. clamp all padding to runtime bounds (PaddedStartMs ≥ 0; PaddedEndMs ≤
///    runtimeMs when a runtime is known);
/// 2. forward-only guarantee: skip intervals are sorted and overlapping padded
///    spans are clipped/merged so no seek target can ever move playback backward;
/// 3. cumulative caps measured on UNION durations of the padded intervals
///    (overlapping/clustered annotations are NOT double-counted):
///    skip warning at 15%, skip hard cap at 50% (entries beyond the cap are
///    dropped with a warning), mute cap at 30% (configurable).
/// </summary>
public sealed class SanityCapService
{
    public const double SkipWarningFraction = 0.15;
    public const double SkipHardCapFraction = 0.50;
    public const double MuteCapFraction = 0.30;

    /// <summary>Cap configuration; fractions are configurable per spec §7.</summary>
    public sealed record Options
    {
        public double SkipWarning { get; init; } = SkipWarningFraction;
        public double SkipHardCap { get; init; } = SkipHardCapFraction;
        public double MuteCap { get; init; } = MuteCapFraction;
    }

    public PlaybackPlan Apply(PlaybackPlan plan, long runtimeMs, Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var opts = options ?? new Options();
        var runtime = Math.Max(0, runtimeMs);
        var warnings = new List<string>();

        // ---- 1. clamp padding to runtime bounds --------------------------
        var mutes = plan.MuteIntervals.Select(i => Clamp(i, runtime)).ToList();
        var skips = plan.SkipIntervals.Select(i => Clamp(i, runtime)).ToList();

        // ---- 2. forward-only: sort + merge overlapping padded skips ------
        skips = MergeOverlapping(skips);

        // ---- 3. caps on UNION durations (padded, merged) ------------------
        if (runtime > 0)
        {
            var skipUnion = UnionDurationMs(skips);
            var skipFraction = skipUnion / (double)runtime;

            if (skipFraction > opts.SkipHardCap)
            {
                skips = DropBeyondCap(skips, runtime, opts.SkipHardCap);
                warnings.Add(
                    $"Sanity caps: cumulative padded skip duration exceeded the {Pct(opts.SkipHardCap, "0")} hard cap " +
                    $"({Pct(skipFraction, "0.0")} of runtime); skip entries beyond the cap were dropped.");
            }
            else if (skipFraction > opts.SkipWarning)
            {
                warnings.Add(
                    $"Sanity caps: cumulative padded skip duration is {Pct(skipFraction, "0.0")} of the runtime " +
                    $"(warning threshold {Pct(opts.SkipWarning, "0")}).");
            }

            var muteFraction = UnionDurationMs(mutes) / (double)runtime;
            if (muteFraction > opts.MuteCap)
            {
                mutes = DropBeyondCap(mutes, runtime, opts.MuteCap);
                warnings.Add(
                    $"Sanity caps: cumulative padded mute duration exceeded the {Pct(opts.MuteCap, "0")} cap " +
                    $"({Pct(muteFraction, "0.0")} of runtime); mute entries beyond the cap were dropped.");
            }
        }

        return plan with
        {
            MuteIntervals = mutes.OrderBy(i => i.PaddedStartMs).ToList(),
            SkipIntervals = skips.OrderBy(i => i.PaddedStartMs).ToList(),
            Warnings = plan.Warnings.Concat(warnings).ToList()
        };
    }

    private static string Pct(double value, string format) =>
        (value * 100d).ToString(format, CultureInfo.InvariantCulture) + "%";

    private static PlanInterval Clamp(PlanInterval interval, long runtimeMs)
    {
        var start = Math.Max(0, interval.PaddedStartMs);
        var end = interval.PaddedEndMs;
        if (runtimeMs > 0)
        {
            end = Math.Min(end, runtimeMs);
        }

        return interval with { PaddedStartMs = start, PaddedEndMs = end };
    }

    /// <summary>
    /// Sort by padded start and clip/merge any overlap so the padded skip
    /// spans are disjoint — the executor's seek targets are then strictly
    /// forward-only.
    /// </summary>
    private static List<PlanInterval> MergeOverlapping(List<PlanInterval> intervals)
    {
        var result = new List<PlanInterval>();
        foreach (var interval in intervals.OrderBy(i => i.PaddedStartMs).ThenBy(i => i.PaddedEndMs))
        {
            if (result.Count > 0 && interval.PaddedStartMs < result[^1].PaddedEndMs)
            {
                var previous = result[^1];
                if (interval.PaddedEndMs <= previous.PaddedEndMs)
                {
                    // Fully contained in the previous span — drop it.
                    continue;
                }

                // Clip the start forward to the end of the previous span so the
                // spans are disjoint (union duration is preserved exactly).
                result.Add(interval with { PaddedStartMs = previous.PaddedEndMs });
                continue;
            }

            result.Add(interval);
        }

        return result;
    }

    /// <summary>Union duration of disjoint intervals (input is pre-merged).</summary>
    private static long UnionDurationMs(IEnumerable<PlanInterval> intervals) =>
        intervals.Sum(i => Math.Max(0, i.PaddedEndMs - i.PaddedStartMs));

    /// <summary>
    /// Drop the latest (in time order) intervals until the union duration fits
    /// the cap. Time-order dropping preserves early coverage deterministically.
    /// </summary>
    private static List<PlanInterval> DropBeyondCap(
        IReadOnlyList<PlanInterval> intervals, long runtimeMs, double capFraction)
    {
        var capMs = (long)(capFraction * runtimeMs);
        var kept = new List<PlanInterval>();
        long union = 0;
        foreach (var interval in intervals.OrderBy(i => i.PaddedStartMs))
        {
            var duration = Math.Max(0, interval.PaddedEndMs - interval.PaddedStartMs);
            if (union + duration > capMs)
            {
                continue;
            }

            kept.Add(interval);
            union += duration;
        }

        return kept;
    }
}
