using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Generation.Analysis;

/// <summary>
/// Outcome of scene merging: the (possibly merged) entries sorted by
/// <c>startMs</c>, and how many merge operations were applied.
/// </summary>
public sealed record SceneMergeResult(IReadOnlyList<FilterEntry> Entries, int MergedCount);

/// <summary>
/// Port of legacy <c>mergeSkipEntries</c> in
/// <c>AngelFinApp/src/lib/vision-classifier.ts</c> — merges nearby skip entries
/// into single scene-level segments (spec §6.3).
///
/// Rules preserved from the TS:
/// - only entries with action <c>skip</c> merge; everything else (mutes
///   included) passes through untouched;
/// - only same-category skips merge — a category never absorbs another;
/// - merge when the gap between entries is <c>&lt;= gapMs</c> (default 60000ms);
///   overlapping entries (negative gap) merge too;
/// - a merged entry spans first.startMs → max endMs, keeps the max severity;
/// - label: <c>"last + next"</c> (with a single leading <c>[REVIEW] </c> marker
///   stripped from the incoming label); if the combined label exceeds 120
///   chars the label becomes <c>"last (+N cues)"</c> with the cumulative merge
///   count;
/// - output is all non-skip entries (original order) followed by the merged
///   skips, stably sorted by startMs.
///
/// Input entries are cloned, never mutated.
/// </summary>
public sealed class SceneMergeService
{
    /// <summary>Merges same-category skip entries across gaps ≤ <paramref name="mergeGapMs"/>.</summary>
    public SceneMergeResult Merge(IReadOnlyList<FilterEntry> entries, int mergeGapMs = 60000)
    {
        ArgumentNullException.ThrowIfNull(entries);

        // TS filters (preserving order), then sorts skips by startMs with the
        // (stable) default sort. LINQ OrderBy is stable — same guarantee.
        var skips = entries
            .Where(e => string.Equals(e.RecommendedAction, "skip", StringComparison.Ordinal))
            .Select(Clone)
            .OrderBy(e => e.StartMs)
            .ToList();
        var others = entries
            .Where(e => !string.Equals(e.RecommendedAction, "skip", StringComparison.Ordinal))
            .Select(Clone)
            .ToList();

        var mergedSkips = new List<FilterEntry>();
        var mergedCount = 0;
        foreach (var e in skips)
        {
            var last = mergedSkips.Count > 0 ? mergedSkips[^1] : null;
            if (last is not null &&
                string.Equals(last.Category, e.Category, StringComparison.Ordinal) &&
                e.StartMs - last.EndMs <= mergeGapMs)
            {
                if (e.EndMs > last.EndMs)
                {
                    last.EndMs = e.EndMs;
                }

                mergedCount++;

                // TS: e.label.replace('[REVIEW] ', '') — first occurrence only.
                var stripped = ReplaceFirst(e.Label ?? string.Empty, "[REVIEW] ", string.Empty);
                var combined = $"{last.Label} + {stripped}";
                last.Label = combined.Length > 120
                    ? $"{last.Label} (+{mergedCount} cues)"
                    : combined;

                if (e.Severity > last.Severity)
                {
                    last.Severity = e.Severity;
                }
            }
            else
            {
                mergedSkips.Add(e);
            }
        }

        var result = others.Concat(mergedSkips).OrderBy(e => e.StartMs).ToList();
        return new SceneMergeResult(result, mergedCount);
    }

    private static FilterEntry Clone(FilterEntry e) => new()
    {
        StartMs = e.StartMs,
        EndMs = e.EndMs,
        RecommendedAction = e.RecommendedAction,
        Category = e.Category,
        Subcategory = e.Subcategory,
        Severity = e.Severity,
        Label = e.Label,
        Provenance = e.Provenance,
    };

    private static string ReplaceFirst(string input, string oldValue, string newValue)
    {
        var idx = input.IndexOf(oldValue, StringComparison.Ordinal);
        if (idx < 0)
        {
            return input;
        }

        return string.Concat(
            input.AsSpan(0, idx),
            newValue,
            input.AsSpan(idx + oldValue.Length));
    }
}
