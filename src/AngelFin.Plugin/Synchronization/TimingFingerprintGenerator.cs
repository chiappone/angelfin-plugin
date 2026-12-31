using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Tuning knobs for <see cref="TimingFingerprintGenerator"/>. Defaults are the
/// Wave 4 contract values (stricter than the 0.85–1.15 usability gate).
/// </summary>
public sealed class FingerprintGenerationOptions
{
    public double MinRuntimeRatio { get; set; } = 0.97;
    public double MaxRuntimeRatio { get; set; } = 1.03;
    public int MinCues { get; set; } = 200;
    public double MinCuesPerRuntimeMinute { get; set; } = 8.0;
    public int WindowCount { get; set; } = 12;
    public double AnchorStartFraction { get; set; } = 0.04;
    public double AnchorEndFraction { get; set; } = 0.92;
    public long MaxAnchorSearchShiftMs { get; set; } = 60_000;
    public long WindowSpanMs { get; set; } = 90_000;
    public int MinCuesPerWindow { get; set; } = 6;
    public int MaxCuesPerWindow { get; set; } = 16;
    public int MinWindows { get; set; } = 6;
    public double MinDistinctCueTextRatio { get; set; } = 0.60;
    public double MinDistinctTokenRatio { get; set; } = 0.50;
    public double CreditBandStartFraction { get; set; } = 0.94;
}

/// <summary>
/// Wave 4 deterministic timing fingerprint generator (spec §9).
///
/// Pure function of the reference subtitle cues + runtime: selects distributed
/// 90-second windows over [4 %, 92 %] of the runtime, avoids silence,
/// repetitive dialogue and the credit band, and emits compact relative cue
/// deltas + durations (no text, paths, media ids or media samples). Any gate
/// failure returns null so the filter document stays valid and unchanged.
/// </summary>
public static class TimingFingerprintGenerator
{
    private const int WindowDiversityMinCues = 4;

    public static FilterSynchronizationFingerprint? Generate(
        IReadOnlyList<SubtitleCue> referenceCues,
        long runtimeMs,
        double? sourceFrameRate,
        double subtitleRuntimeRatio,
        FingerprintGenerationOptions? options = null)
    {
        try
        {
            options ??= new FingerprintGenerationOptions();
            if (referenceCues is null || referenceCues.Count == 0 || runtimeMs <= 0)
            {
                return null;
            }

            if (!double.IsFinite(subtitleRuntimeRatio)
                || subtitleRuntimeRatio < options.MinRuntimeRatio
                || subtitleRuntimeRatio > options.MaxRuntimeRatio)
            {
                return null;
            }

            if (referenceCues.Count < options.MinCues)
            {
                return null;
            }

            var runtimeMinutes = runtimeMs / 60_000.0;
            if (runtimeMinutes <= 0
                || referenceCues.Count / runtimeMinutes < options.MinCuesPerRuntimeMinute)
            {
                return null;
            }

            // Deterministic cue order: start, end, original index (no RNG, no
            // dictionary iteration in outputs).
            var ordered = new List<SubtitleCue>(referenceCues.Count);
            for (var i = 0; i < referenceCues.Count; i++)
            {
                var cue = referenceCues[i];
                if (cue is not null && cue.StartMs >= 0 && cue.EndMs > cue.StartMs)
                {
                    ordered.Add(cue);
                }
            }

            ordered.Sort(static (a, b) =>
            {
                var byStart = a.StartMs.CompareTo(b.StartMs);
                if (byStart != 0)
                {
                    return byStart;
                }

                var byEnd = a.EndMs.CompareTo(b.EndMs);
                return byEnd != 0 ? byEnd : a.Index.CompareTo(b.Index);
            });

            var windowCount = Math.Max(1, options.WindowCount);
            var windowSpan = Math.Max(1, options.WindowSpanMs);
            var creditLimitFraction = Math.Min(
                options.AnchorEndFraction,
                options.CreditBandStartFraction);
            var maxStart = (long)Math.Floor(runtimeMs * Math.Min(0.92, creditLimitFraction));
            if (runtimeMs > windowSpan)
            {
                maxStart = Math.Min(maxStart, runtimeMs - windowSpan);
            }

            maxStart = Math.Max(0, maxStart);

            // Candidate starts are cue starts; a window can only be good if at
            // least MinCuesPerWindow cues fall inside [start, start+span].
            var candidateStarts = new List<long>();
            var seenStarts = new HashSet<long>();
            foreach (var cue in ordered)
            {
                if (cue.StartMs >= 0 && cue.StartMs <= maxStart && seenStarts.Add(cue.StartMs))
                {
                    candidateStarts.Add(cue.StartMs);
                }
            }

            candidateStarts.Sort();

            var chosenStarts = new List<long>(windowCount);
            var previousEnd = -1L;

            for (var anchorIndex = 0; anchorIndex < windowCount; anchorIndex++)
            {
                var fraction = windowCount == 1
                    ? options.AnchorStartFraction
                    : options.AnchorStartFraction
                      + (options.AnchorEndFraction - options.AnchorStartFraction)
                      * anchorIndex / (windowCount - 1);
                var anchorMs = (long)Math.Round(runtimeMs * fraction, MidpointRounding.AwayFromZero);
                if (anchorMs > maxStart)
                {
                    anchorMs = maxStart;
                }

                var candidate = FindNearestGoodStart(
                    ordered,
                    candidateStarts,
                    anchorMs,
                    maxStart,
                    windowSpan,
                    previousEnd,
                    options);
                if (candidate is long start)
                {
                    chosenStarts.Add(start);
                    previousEnd = start + windowSpan;
                }
            }

            if (chosenStarts.Count < Math.Max(4, options.MinWindows))
            {
                return null;
            }

            var windows = new List<SynchronizationFingerprintWindow>(chosenStarts.Count);
            foreach (var start in chosenStarts)
            {
                var window = BuildWindow(ordered, start, windowSpan, options);
                if (window is not null)
                {
                    windows.Add(window);
                }
            }

            if (windows.Count < Math.Max(4, options.MinWindows))
            {
                return null;
            }

            windows.Sort(static (a, b) => a.ReferenceTimeMs.CompareTo(b.ReferenceTimeMs));

            var fp = new FilterSynchronizationFingerprint
            {
                Version = SynchronizationFingerprintValidator.CurrentVersion,
                Method = SynchronizationFingerprintValidator.MethodSubtitleTiming,
                SourceRuntimeMs = runtimeMs,
                SourceFrameRate = sourceFrameRate is double rate && rate > 0 && double.IsFinite(rate)
                    ? rate
                    : null,
                Windows = windows
            };

            return SynchronizationFingerprintValidator.Validate(fp, runtimeMs).Ok ? fp : null;
        }
        catch
        {
            return null;
        }
    }

    private static long? FindNearestGoodStart(
        IReadOnlyList<SubtitleCue> orderedCues,
        IReadOnlyList<long> candidateStarts,
        long anchorMs,
        long maxStart,
        long windowSpan,
        long previousEnd,
        FingerprintGenerationOptions options)
    {
        var shift = Math.Max(0, options.MaxAnchorSearchShiftMs);
        var low = Math.Max(0, anchorMs - shift);
        var high = Math.Min(maxStart, anchorMs + shift);

        // Collect candidates in the ±60 s search band ordered by distance from
        // the anchor (deterministic tie-break: smaller start first).
        var band = new List<(long Start, long Distance)>();
        foreach (var start in candidateStarts)
        {
            if (start < low)
            {
                continue;
            }

            if (start > high)
            {
                break;
            }

            if (start < previousEnd)
            {
                // Non-overlap: a new window must start at or after the
                // previous chosen window's exclusive end.
                continue;
            }

            band.Add((start, Math.Abs(start - anchorMs)));
        }

        band.Sort(static (a, b) =>
        {
            var byDistance = a.Distance.CompareTo(b.Distance);
            return byDistance != 0 ? byDistance : a.Start.CompareTo(b.Start);
        });

        foreach (var (start, _) in band)
        {
            if (IsGoodWindow(orderedCues, start, windowSpan, options))
            {
                return start;
            }
        }

        return null;
    }

    private static bool IsGoodWindow(
        IReadOnlyList<SubtitleCue> orderedCues,
        long startMs,
        long windowSpanMs,
        FingerprintGenerationOptions options)
    {
        var endMs = startMs + windowSpanMs;
        var eligible = new List<SubtitleCue>();
        var seenStarts = new HashSet<long>();
        foreach (var cue in orderedCues)
        {
            if (cue.StartMs < startMs)
            {
                continue;
            }

            if (cue.StartMs >= endMs)
            {
                break;
            }

            var duration = cue.EndMs - cue.StartMs;
            if (duration < SynchronizationFingerprintValidator.MinDurationMs
                || duration > SynchronizationFingerprintValidator.MaxDurationMs)
            {
                continue;
            }

            var delta = cue.StartMs - startMs;
            if (delta < 0 || delta > SynchronizationFingerprintValidator.MaxDeltaMs
                || delta + duration > SynchronizationFingerprintValidator.MaxDeltaMs)
            {
                continue;
            }

            if (!seenStarts.Add(cue.StartMs))
            {
                continue;
            }

            eligible.Add(cue);
        }

        var minCues = Math.Max(WindowDiversityMinCues, options.MinCuesPerWindow);
        if (eligible.Count < minCues)
        {
            return false;
        }

        // Text diversity: avoid repetitive dialogue / silence. Uses in-memory
        // normalized cue text only; never emitted to the fingerprint.
        var distinctTexts = new HashSet<string>(StringComparer.Ordinal);
        var distinctTokens = new HashSet<string>(StringComparer.Ordinal);
        var totalTokens = 0;
        var nonEmptyTexts = 0;
        foreach (var cue in eligible)
        {
            var normalized = NormalizeForDiversity(cue.Text);
            if (normalized.Length == 0)
            {
                continue;
            }

            nonEmptyTexts++;
            distinctTexts.Add(normalized);
            var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            totalTokens += tokens.Length;
            foreach (var token in tokens)
            {
                distinctTokens.Add(token);
            }
        }

        if (nonEmptyTexts == 0)
        {
            return false;
        }

        var distinctTextRatio = distinctTexts.Count / (double)eligible.Count;
        if (distinctTextRatio < options.MinDistinctCueTextRatio)
        {
            return false;
        }

        if (totalTokens <= 0)
        {
            return false;
        }

        var distinctTokenRatio = distinctTokens.Count / (double)totalTokens;
        if (distinctTokenRatio < options.MinDistinctTokenRatio)
        {
            return false;
        }

        return true;
    }

    private static SynchronizationFingerprintWindow? BuildWindow(
        IReadOnlyList<SubtitleCue> orderedCues,
        long startMs,
        long windowSpanMs,
        FingerprintGenerationOptions options)
    {
        var endMs = startMs + windowSpanMs;
        var eligible = new List<SubtitleCue>();
        var seenStarts = new HashSet<long>();
        foreach (var cue in orderedCues)
        {
            if (cue.StartMs < startMs)
            {
                continue;
            }

            if (cue.StartMs >= endMs)
            {
                break;
            }

            var duration = cue.EndMs - cue.StartMs;
            if (duration < SynchronizationFingerprintValidator.MinDurationMs
                || duration > SynchronizationFingerprintValidator.MaxDurationMs)
            {
                continue;
            }

            var delta = cue.StartMs - startMs;
            if (delta < 0 || delta > SynchronizationFingerprintValidator.MaxDeltaMs
                || delta + duration > SynchronizationFingerprintValidator.MaxDeltaMs)
            {
                continue;
            }

            if (!seenStarts.Add(cue.StartMs))
            {
                continue;
            }

            eligible.Add(cue);
        }

        if (eligible.Count < Math.Max(WindowDiversityMinCues, options.MinCuesPerWindow))
        {
            return null;
        }

        var maxCues = Math.Max(1, options.MaxCuesPerWindow);
        var selected = new List<SubtitleCue>(Math.Min(eligible.Count, maxCues));
        if (eligible.Count <= maxCues)
        {
            selected.AddRange(eligible);
        }
        else
        {
            var lastIndex = -1;
            for (var i = 0; i < maxCues; i++)
            {
                var index = (int)Math.Round(
                    i * (eligible.Count - 1) / (double)(maxCues - 1),
                    MidpointRounding.AwayFromZero);
                if (index <= lastIndex)
                {
                    index = lastIndex + 1;
                }

                if (index >= eligible.Count)
                {
                    break;
                }

                lastIndex = index;
                selected.Add(eligible[index]);
            }
        }

        var window = new SynchronizationFingerprintWindow
        {
            ReferenceTimeMs = startMs
        };

        foreach (var cue in selected)
        {
            window.CueDeltasMs.Add(cue.StartMs - startMs);
            window.CueDurationsMs.Add(cue.EndMs - cue.StartMs);
        }

        return window;
    }

    private static string NormalizeForDiversity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                pendingSpace = false;
                builder.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                pendingSpace = true;
            }
        }

        return builder.ToString();
    }
}
