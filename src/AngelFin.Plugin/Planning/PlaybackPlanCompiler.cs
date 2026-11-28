using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Planning;

/// <summary>
/// Compiles atomic filter entries into a normalized, preference-filtered
/// playback plan (PLG-015, spec §3.1 / §4 / §7). Pure and side-effect free:
/// no Jellyfin calls, safe to unit test.
///
/// Pipeline:
/// 1. drop disabled categories, entries below the severity floor, and
///    unreviewed entries when onlyReviewed is set;
/// 2. apply actionOverrides (category or category/subcategory key);
/// 3. normalize overlaps: merge overlapping/touching same-action intervals,
///    then split mutes around skip spans (skip precedence, §3.1);
/// 4. compute padding metadata clamped to the edition runtime;
/// 5. enforce §7 sanity limits: max single interval, 15% cumulative skip
///    warning, 30% skip hard cap (entries beyond the cap are dropped),
///    30% cumulative mute cap (configurable).
/// </summary>
public sealed class PlaybackPlanCompiler
{
    /// <summary>Spec §3.2: maximum single interval (default 600,000 ms).</summary>
    public const long MaxSingleIntervalMs = 600_000;

    /// <summary>Spec §7: cumulative skip fraction that triggers a warning.</summary>
    public const double SkipWarningFraction = 0.15;

    /// <summary>Spec §7: cumulative skip fraction hard cap (entries beyond dropped).</summary>
    public const double SkipHardCapFraction = 0.30;

    /// <summary>Spec §7: cumulative mute fraction cap (configurable).</summary>
    public const double MuteCapFraction = 0.30;

    private static readonly HashSet<string> KnownActions = new(StringComparer.Ordinal)
    {
        "mute", "skip", "none"
    };

    public PlaybackPlan Compile(FilterDocument document, FilterPreferences? preferences = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var prefs = preferences ?? new FilterPreferences();
        var runtimeMs = Math.Max(0, document.Edition.RuntimeMs);
        var warnings = new List<string>();

        // ---- 1. preference filtering ------------------------------------
        var selected = new List<(FilterEntry Entry, string Action)>();
        foreach (var entry in document.Entries)
        {
            if (entry.EndMs <= entry.StartMs)
            {
                warnings.Add($"Dropped invalid entry [{entry.StartMs}–{entry.EndMs}] (end must be after start).");
                continue;
            }

            if (entry.EndMs - entry.StartMs > MaxSingleIntervalMs)
            {
                warnings.Add(
                    $"Entry [{entry.StartMs}–{entry.EndMs}] ({entry.Category}) exceeds the " +
                    $"{MaxSingleIntervalMs} ms single-interval limit and was trimmed.");
            }

            if (!prefs.Categories.IsEnabled(entry.Category))
            {
                continue;
            }

            if (entry.Severity < prefs.MinSeverity)
            {
                continue;
            }

            if (prefs.OnlyReviewed && entry.Provenance?.Reviewed != true)
            {
                continue;
            }

            var action = ApplyOverride(entry, prefs, warnings);
            if (action == "none")
            {
                continue;
            }

            selected.Add((entry, action));
        }

        // ---- 2. split by action, trim over-limit entries -----------------
        var muteRanges = new List<(long Start, long End)>();
        var skipRanges = new List<(long Start, long End)>();
        foreach (var (entry, action) in selected)
        {
            var end = Math.Min(entry.EndMs, entry.StartMs + MaxSingleIntervalMs);
            if (action == "skip")
            {
                skipRanges.Add((entry.StartMs, end));
            }
            else
            {
                muteRanges.Add((entry.StartMs, end));
            }
        }

        // ---- 3. normalize overlaps: merge, then skip precedence ----------
        var mergedSkips = MergeRanges(skipRanges);
        var mutes = SplitMutesAroundSkips(MergeRanges(muteRanges), mergedSkips);

        // ---- 4. caps (§7) -------------------------------------------------
        if (runtimeMs > 0)
        {
            var skipFraction = UnionDurationMs(mergedSkips) / (double)runtimeMs;
            if (skipFraction > SkipWarningFraction && skipFraction <= SkipHardCapFraction)
            {
                warnings.Add(
                    $"Cumulative skip duration is {skipFraction:P1} of the runtime " +
                    $"(warning threshold {SkipWarningFraction:P0}).");
            }

            if (skipFraction > SkipHardCapFraction)
            {
                mergedSkips = DropBeyondCap(mergedSkips, runtimeMs, SkipHardCapFraction);
                mutes = SplitMutesAroundSkips(
                    MergeRanges(muteRanges).ToList(), mergedSkips);
                warnings.Add(
                    $"Cumulative skip duration exceeded the {SkipHardCapFraction:P0} hard cap; " +
                    "skips beyond the cap were dropped.");
            }

            var muteFraction = UnionDurationMs(mutes) / (double)runtimeMs;
            if (muteFraction > MuteCapFraction)
            {
                mutes = DropBeyondCap(mutes, runtimeMs, MuteCapFraction);
                warnings.Add(
                    $"Cumulative mute duration exceeded the {MuteCapFraction:P0} cap; " +
                    "mutes beyond the cap were dropped.");
            }
        }

        // ---- 5. padding metadata clamped to runtime (§4) ------------------
        var muteIntervals = mutes
            .Select(r => new PlanInterval
            {
                StartMs = r.Start,
                EndMs = r.End,
                PaddedStartMs = Math.Max(0, r.Start - prefs.MuteLeadMs),
                PaddedEndMs = runtimeMs > 0
                    ? Math.Min(runtimeMs, r.End + prefs.MuteTailMs)
                    : r.End + prefs.MuteTailMs
            })
            .OrderBy(i => i.StartMs)
            .ToList();

        var skipIntervals = mergedSkips
            .Select(r => new PlanInterval
            {
                StartMs = r.Start,
                EndMs = r.End,
                // Skip padding: seek just before start, land after end (§3.1).
                PaddedStartMs = Math.Max(0, r.Start - prefs.SkipLeadMs),
                PaddedEndMs = runtimeMs > 0
                    ? Math.Min(runtimeMs, r.End + prefs.SkipLandingMs)
                    : r.End + prefs.SkipLandingMs
            })
            .OrderBy(i => i.StartMs)
            .ToList();

        return new PlaybackPlan
        {
            MuteIntervals = muteIntervals,
            SkipIntervals = skipIntervals,
            Warnings = warnings
        };
    }

    private static string ApplyOverride(FilterEntry entry, FilterPreferences prefs, List<string> warnings)
    {
        var sub = entry.Subcategory;
        if (!string.IsNullOrEmpty(sub)
            && prefs.ActionOverrides.TryGetValue($"{entry.Category}/{sub}", out var subAction))
        {
            return NormalizeAction(subAction, $"{entry.Category}/{sub}", warnings);
        }

        if (prefs.ActionOverrides.TryGetValue(entry.Category, out var action))
        {
            return NormalizeAction(action, entry.Category, warnings);
        }

        return NormalizeAction(entry.RecommendedAction, entry.Category, warnings);
    }

    private static string NormalizeAction(string action, string key, List<string> warnings)
    {
        var normalized = action.Trim().ToLowerInvariant();
        if (!KnownActions.Contains(normalized))
        {
            warnings.Add($"Unknown action '{action}' for '{key}' treated as 'none'.");
            return "none";
        }

        return normalized;
    }

    /// <summary>Merge overlapping or touching (adjacent) same-action ranges.</summary>
    private static IReadOnlyList<(long Start, long End)> MergeRanges(IEnumerable<(long Start, long End)> ranges)
    {
        var merged = new List<(long Start, long End)>();
        foreach (var (start, end) in ranges.OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        return merged;
    }

    /// <summary>
    /// Skip precedence (§3.1): remove every skip span from every mute span,
    /// splitting mutes into the pieces before and after each skip.
    /// </summary>
    private static List<(long Start, long End)> SplitMutesAroundSkips(
        IReadOnlyList<(long Start, long End)> mutes,
        IReadOnlyList<(long Start, long End)> skips)
    {
        var result = new List<(long Start, long End)>();
        foreach (var (start, end) in mutes)
        {
            var cursor = start;
            foreach (var (skipStart, skipEnd) in skips.OrderBy(s => s.Start))
            {
                if (skipEnd <= cursor || skipStart >= end)
                {
                    continue;
                }

                if (skipStart > cursor)
                {
                    result.Add((cursor, Math.Min(skipStart, end)));
                }

                cursor = Math.Max(cursor, skipEnd);
                if (cursor >= end)
                {
                    break;
                }
            }

            if (cursor < end)
            {
                result.Add((cursor, end));
            }
        }

        return result;
    }

    private static long UnionDurationMs(IReadOnlyList<(long Start, long End)> ranges)
    {
        long total = 0;
        long? cursor = null;
        foreach (var (start, end) in ranges.OrderBy(r => r.Start))
        {
            if (cursor is long c && start <= c)
            {
                if (end > c)
                {
                    total += end - c;
                    cursor = end;
                }
            }
            else
            {
                total += end - start;
                cursor = end;
            }
        }

        return total;
    }

    /// <summary>
    /// Greedily keep earliest ranges until the union of kept ranges reaches
    /// capFraction of the runtime; the rest are dropped.
    /// </summary>
    private static List<(long Start, long End)> DropBeyondCap(
        IReadOnlyList<(long Start, long End)> ranges,
        long runtimeMs,
        double capFraction)
    {
        var budget = (long)(runtimeMs * capFraction);
        var kept = new List<(long Start, long End)>();
        foreach (var range in ranges.OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            if (budget <= 0)
            {
                break;
            }

            var overlap = OverlapWithKept(kept, range);
            if (overlap >= budget)
            {
                continue;
            }

            kept.Add(range);
            budget -= overlap;
        }

        return kept;
    }

    private static long OverlapWithKept(List<(long Start, long End)> kept, (long Start, long End) range)
    {
        long overlap = range.End - range.Start;
        long cursor = range.Start;
        foreach (var (start, end) in kept.OrderBy(r => r.Start))
        {
            if (end <= cursor)
            {
                continue;
            }

            if (start > cursor)
            {
                // uncovered gap before this kept range is NOT already counted
                cursor = start;
            }

            if (end > cursor)
            {
                overlap -= end - cursor;
                cursor = end;
            }

            if (overlap <= 0)
            {
                return 0;
            }
        }

        return Math.Max(0, overlap);
    }
}
