using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>One accepted fingerprint window aligned to the local subtitle cues.</summary>
public sealed record FingerprintWindowMatch(
    int WindowIndex,
    long ReferenceAnchorMs,
    long LocalMs,
    long OffsetMs,
    double Weight,
    int AlignedCueCount);

/// <summary>Per-window offsets from <see cref="FingerprintMatcher.Match"/>.</summary>
public sealed record FingerprintMatchResult(
    IReadOnlyList<FingerprintWindowMatch> MatchedWindows,
    int TotalWindows,
    int RejectedWindows)
{
    public static readonly FingerprintMatchResult Empty = new(
        Array.Empty<FingerprintWindowMatch>(), 0, 0);

    public int AcceptedWindows => MatchedWindows?.Count ?? 0;
}

/// <summary>
/// Wave 4 fingerprint matcher (spec §9 + §3 of the W4 contract): aligns a
/// timing fingerprint's per-window cue delta patterns against local subtitle
/// cue start times. Text-free: only cue starts/durations are used.
///
/// For each window, pairwise differences <c>localCueStart - (referenceTimeMs +
/// delta)</c> within ±searchRange are binned (100 ms bins); the peak bin is
/// selected deterministically, refined with the median of aligned differences
/// (±150 ms), and accepted only when at least 50 % of the window's cue deltas
/// align within ±150 ms. Accepted windows become weighted anchors
/// (weight = aligned cue count) for the shared OffsetEstimator / drift /
/// edition-detection path. Never throws; deterministic.
/// </summary>
public static class FingerprintMatcher
{
    private const long WindowSpanMs = 90_000;
    private const long MaxSearchRangeMs = 120_000;
    private const long BinMs = 100;
    private const long AlignToleranceMs = 150;

    public static FingerprintMatchResult Match(
        FilterSynchronizationFingerprint? fingerprint,
        IReadOnlyList<SubtitleCue>? localCues,
        long? runtimeMs,
        SynchronizationSettings? settings)
    {
        try
        {
            if (fingerprint?.Windows is not { Count: > 0 } windows
                || localCues is not { Count: > 0 })
            {
                return FingerprintMatchResult.Empty;
            }

            settings ??= new SynchronizationSettings().Clamp();
            var searchRange = Math.Clamp(settings.MaxAutomaticOffsetMs, 0, MaxSearchRangeMs);

            var matched = new List<FingerprintWindowMatch>(windows.Count);
            for (var w = 0; w < windows.Count; w++)
            {
                var window = windows[w];
                if (window?.CueDeltasMs is not { Count: > 0 } deltas
                    || window.CueDurationsMs is null
                    || window.CueDurationsMs.Count != deltas.Count)
                {
                    continue;
                }

                var candidate = MatchWindow(window, deltas, localCues, searchRange);
                if (candidate is not null)
                {
                    matched.Add(candidate with { WindowIndex = w });
                }
            }

            matched.Sort(static (a, b) => a.ReferenceAnchorMs.CompareTo(b.ReferenceAnchorMs));
            return new FingerprintMatchResult(matched, windows.Count, windows.Count - matched.Count);
        }
        catch
        {
            return FingerprintMatchResult.Empty;
        }
    }

    private static FingerprintWindowMatch? MatchWindow(
        SynchronizationFingerprintWindow window,
        IReadOnlyList<long> deltas,
        IReadOnlyList<SubtitleCue> localCues,
        long searchRange)
    {
        var reference = window.ReferenceTimeMs;
        var low = reference - searchRange;
        var high = reference + searchRange + WindowSpanMs;

        var pool = new List<long>();
        foreach (var cue in localCues)
        {
            if (cue is null)
            {
                continue;
            }

            if (cue.StartMs >= low && cue.StartMs <= high)
            {
                pool.Add(cue.StartMs);
            }
        }

        if (pool.Count == 0)
        {
            return null;
        }

        pool.Sort();

        // Pairwise differences over the window's cue deltas.
        var pairs = new List<(long Diff, int DeltaIndex)>();
        for (var j = 0; j < deltas.Count; j++)
        {
            var expected = reference + deltas[j];
            foreach (var start in pool)
            {
                var diff = start - expected;
                if (diff < -searchRange || diff > searchRange)
                {
                    continue;
                }

                pairs.Add((diff, j));
            }
        }

        if (pairs.Count == 0)
        {
            return null;
        }

        // 100 ms histogram peak (deterministic tie-break: bin nearest zero).
        var bins = new Dictionary<int, int>();
        foreach (var (diff, _) in pairs)
        {
            var bin = (int)Math.Floor(diff / (double)BinMs);
            bins[bin] = bins.TryGetValue(bin, out var count) ? count + 1 : 1;
        }

        var peakBin = 0;
        var peakCount = -1;
        foreach (var bin in bins.Keys.OrderBy(static b => b))
        {
            var count = bins[bin];
            if (count > peakCount
                || (count == peakCount && Math.Abs(bin * BinMs + BinMs / 2) < Math.Abs(peakBin * BinMs + BinMs / 2)))
            {
                peakCount = count;
                peakBin = bin;
            }
        }

        // Refine: median of aligned differences within ±AlignToleranceMs of
        // the histogram peak (then refine again around that median).
        var peakCenter = peakBin * BinMs + BinMs / 2;
        var aroundPeak = new List<long>();
        foreach (var (diff, _) in pairs)
        {
            if (Math.Abs(diff - peakCenter) <= AlignToleranceMs)
            {
                aroundPeak.Add(diff);
            }
        }

        if (aroundPeak.Count == 0)
        {
            return null;
        }

        var refined = Median(aroundPeak);
        var refinedSet = new List<long>();
        foreach (var (diff, _) in pairs)
        {
            if (Math.Abs(diff - refined) <= AlignToleranceMs)
            {
                refinedSet.Add(diff);
            }
        }

        if (refinedSet.Count == 0)
        {
            return null;
        }

        refined = Median(refinedSet);

        // Support: at least 50 % of the window's cue deltas must have a local
        // cue start aligned within ±150 ms of the refined offset.
        var supported = new bool[deltas.Count];
        var alignedCount = 0;
        foreach (var (diff, deltaIndex) in pairs)
        {
            if (Math.Abs(diff - refined) <= AlignToleranceMs && !supported[deltaIndex])
            {
                supported[deltaIndex] = true;
                alignedCount++;
            }
        }

        if (alignedCount <= 0 || alignedCount * 2 < deltas.Count)
        {
            return null;
        }

        var offsetMs = (long)Math.Round((double)refined, MidpointRounding.AwayFromZero);
        return new FingerprintWindowMatch(
            WindowIndex: 0,
            ReferenceAnchorMs: reference,
            LocalMs: reference + offsetMs,
            OffsetMs: offsetMs,
            Weight: alignedCount,
            AlignedCueCount: alignedCount);
    }

    private static long Median(IReadOnlyList<long> values)
    {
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
}
