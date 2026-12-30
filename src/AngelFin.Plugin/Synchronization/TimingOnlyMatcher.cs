using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Weaker timing-pattern matcher for timelines with no usable text anchors
/// (wordlist-only timeline with generic labels). Reference events are the
/// <c>language</c> entry start times; local events are the cue start times that
/// <see cref="WordlistClassifier.ClassifyWithMatches"/> fires on. Pairwise
/// differences (local − reference) are histogrammed over a bounded
/// ±600,000 ms range in 100 ms bins; the peak bin is refined with the median of
/// the differences within ±200 ms. Accepted only when ≥ 10 aligned events and
/// ≥ 3 distinct aligned reference events fall in each third of the timeline
/// (temporal coverage ≥ 0.5). Confidence is capped at 0.6 and the caller marks
/// the result report-only (<c>RequiresReview = true</c>).
/// </summary>
public static class TimingOnlyMatcher
{
    private const long MaxSearchRangeMs = 600_000;
    private const long BinWidthMs = 100;
    private const long RefineWindowMs = 200;
    private const int MinAlignedEvents = 10;
    private const int MinEventsPerThird = 3;
    private const double MinTemporalCoverage = 0.5;
    private const double MaxConfidence = 0.6;
    private const long AlignToleranceMs = 300;

    public static TimingOnlyMatchResult? Match(
        FilterDocument? timeline,
        IReadOnlyList<SubtitleCue>? cues,
        long? runtimeMs)
    {
        if (timeline?.Entries is not { Count: > 0 } entries || cues is not { Count: > 0 })
        {
            return null;
        }

        var references = new List<long>();
        foreach (var entry in entries)
        {
            if (entry is not null
                && string.Equals(entry.Category, "language", StringComparison.OrdinalIgnoreCase))
            {
                references.Add(entry.StartMs);
            }
        }

        references.Sort();
        var distinctReferences = new List<long>(references.Count);
        foreach (var reference in references)
        {
            if (distinctReferences.Count == 0 || distinctReferences[^1] != reference)
            {
                distinctReferences.Add(reference);
            }
        }

        if (distinctReferences.Count == 0)
        {
            return null;
        }

        var localEvents = new List<long>();
        foreach (var match in WordlistClassifier.ClassifyWithMatches(cues))
        {
            if (match.CueIndex >= 0 && match.CueIndex < cues.Count)
            {
                localEvents.Add(cues[match.CueIndex].StartMs);
            }
        }

        if (localEvents.Count == 0)
        {
            return null;
        }

        localEvents.Sort();
        var distinctLocal = new List<long>(localEvents.Count);
        foreach (var local in localEvents)
        {
            if (distinctLocal.Count == 0 || distinctLocal[^1] != local)
            {
                distinctLocal.Add(local);
            }
        }

        // Histogram of pairwise differences within the bounded search range.
        var histogram = new SortedDictionary<long, int>();
        foreach (var reference in distinctReferences)
        {
            foreach (var local in distinctLocal)
            {
                var diff = local - reference;
                if (Math.Abs(diff) > MaxSearchRangeMs)
                {
                    continue;
                }

                var bin = (long)Math.Floor(diff / (double)BinWidthMs);
                histogram[bin] = histogram.TryGetValue(bin, out var count) ? count + 1 : 1;
            }
        }

        if (histogram.Count == 0)
        {
            return null;
        }

        long peakBin = 0;
        var peakCount = -1;
        foreach (var pair in histogram)
        {
            if (pair.Value > peakCount)
            {
                peakCount = pair.Value;
                peakBin = pair.Key;
            }
        }

        if (peakCount < MinAlignedEvents)
        {
            return null;
        }

        var peakCenter = peakBin * BinWidthMs;
        var refinement = new List<long>();
        foreach (var reference in distinctReferences)
        {
            foreach (var local in distinctLocal)
            {
                var diff = local - reference;
                if (Math.Abs(diff - peakCenter) <= RefineWindowMs + BinWidthMs)
                {
                    refinement.Add(diff);
                }
            }
        }

        if (refinement.Count == 0)
        {
            return null;
        }

        refinement.Sort();
        var offset = refinement[(refinement.Count - 1) / 2];
        if (refinement.Count % 2 == 0)
        {
            offset = (long)Math.Round((refinement[refinement.Count / 2 - 1] + refinement[refinement.Count / 2]) / 2.0,
                MidpointRounding.AwayFromZero);
        }

        // Count aligned distinct reference events.
        var alignedReferences = new List<long>();
        foreach (var reference in distinctReferences)
        {
            var target = reference + offset;
            var aligned = false;
            foreach (var local in distinctLocal)
            {
                if (Math.Abs(local - target) <= AlignToleranceMs)
                {
                    aligned = true;
                    break;
                }
            }

            if (aligned)
            {
                alignedReferences.Add(reference);
            }
        }

        if (alignedReferences.Count < MinAlignedEvents)
        {
            return null;
        }

        var runtime = runtimeMs is > 0
            ? runtimeMs.Value
            : Math.Max(1, Math.Max(distinctReferences[^1], distinctLocal[^1]));
        var span = alignedReferences[^1] - alignedReferences[0];
        var coverage = Math.Clamp(span / (double)runtime, 0.0, 1.0);
        if (coverage < MinTemporalCoverage)
        {
            return null;
        }

        var third = runtime / 3.0;
        var firstThird = 0;
        var middleThird = 0;
        var lastThird = 0;
        foreach (var reference in alignedReferences)
        {
            if (reference < third)
            {
                firstThird++;
            }
            else if (reference < 2 * third)
            {
                middleThird++;
            }
            else
            {
                lastThird++;
            }
        }

        if (firstThird < MinEventsPerThird || middleThird < MinEventsPerThird || lastThird < MinEventsPerThird)
        {
            return null;
        }

        var confidence = Math.Round(Math.Min(MaxConfidence, 0.3 + 0.3 * coverage), 4);
        return new TimingOnlyMatchResult(
            offset,
            confidence,
            alignedReferences.Count,
            distinctReferences.Count,
            Math.Round(coverage, 4));
    }
}
