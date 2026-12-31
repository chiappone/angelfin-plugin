using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;

namespace AngelFin.Plugin.Tests.Synchronization;

/// <summary>Shared deterministic fixtures for Wave 3 drift / edition-change tests.</summary>
internal static class SynchronizationWave3Fixtures
{
    public const long RuntimeMs = SyntheticFilterAndSubs.RuntimeMs;

    public static List<DriftAnchor> AnchorsForScale(double scale, double offsetMs = 0, int count = 23)
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(count);
        var anchors = new List<DriftAnchor>(count);
        for (var i = 0; i < starts.Length; i++)
        {
            var local = (long)Math.Round(starts[i] * scale + offsetMs, MidpointRounding.AwayFromZero);
            anchors.Add(new DriftAnchor(starts[i], local, 1.0));
        }

        return anchors;
    }

    public static List<DriftAnchor> AnchorsAt(IReadOnlyList<(long ReferenceMs, long OffsetMs)> pairs)
    {
        var anchors = new List<DriftAnchor>(pairs.Count);
        foreach (var pair in pairs)
        {
            anchors.Add(new DriftAnchor(pair.ReferenceMs, pair.ReferenceMs + pair.OffsetMs, 1.0));
        }

        return anchors;
    }

    /// <summary>
    /// Builds a filter timeline + local subtitle cues for explicit reference
    /// times and local offsets (local = reference + offset). Cues are sorted by
    /// local time for the matcher.
    /// </summary>
    public static (FilterDocument Timeline, List<SubtitleCue> Cues) TimelineAndCues(
        IReadOnlyList<(long ReferenceMs, long OffsetMs)> pairs)
    {
        var entries = new List<FilterEntry>(pairs.Count);
        var cues = new List<SubtitleCue>(pairs.Count);
        for (var i = 0; i < pairs.Count; i++)
        {
            var label = SyntheticFilterAndSubs.LabelFor(i);
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(pairs[i].ReferenceMs, label));
            var local = Math.Max(0, pairs[i].ReferenceMs + pairs[i].OffsetMs);
            cues.Add(new SubtitleCue(i + 1, local, local + SyntheticFilterAndSubs.CueDurationMs, label));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return (SyntheticFilterAndSubs.Filter(entries), cues);
    }

    /// <summary>Reference times evenly spread across [firstMs, lastMs].</summary>
    public static long[] Spread(int count, long firstMs, long lastMs)
    {
        var list = new long[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = count == 1
                ? firstMs
                : firstMs + (long)Math.Round((lastMs - firstMs) * (i / (double)(count - 1)));
        }

        return list;
    }
}
