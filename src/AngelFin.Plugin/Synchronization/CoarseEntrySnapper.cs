using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Wave 8: per-entry absolute timing adjustment produced by coarse-grid
/// snapping. <see cref="EntryIndex"/> + <see cref="OriginalStartMs"/> form the
/// index match guard so a stale adjustment can never land on a different
/// entry.
/// </summary>
public sealed class EntryAdjustment
{
    [System.Text.Json.Serialization.JsonPropertyName("entryIndex")]
    public int EntryIndex { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("originalStartMs")]
    public long OriginalStartMs { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("startMs")]
    public long StartMs { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("endMs")]
    public long EndMs { get; set; }
}

/// <summary>Result of <see cref="CoarseEntrySnapper.Snap"/>: adjustments plus numeric diagnostics.</summary>
public sealed record CoarseSnapResult(
    IReadOnlyList<EntryAdjustment> Adjustments,
    int SnappedEntries,
    int LanguageEntries,
    double SnapRatio);

/// <summary>
/// Wave 8 pure snapper for coarse (VidAngel/JCF 6-second-grid) timelines.
///
/// Imported filters quantise entry times to a 6 s grid: a language mute is a
/// 1 s (or 6 s) window at the grid point, not at the spoken word. A constant
/// offset can only phase-fit cue starts; the first muted word lands ~0.6–0.95 s
/// late and later words scatter by seconds. This snapper aligns each coarse
/// language entry to the single nearest local subtitle cue containing the
/// masked/single-token term or the unambiguous full-text label within
/// <c>entry.StartMs + globalOffset ± coarseSnapWindowMs</c>, then trims the
/// cue by <c>coarseSnapPadMs</c>.
///
/// Deterministic and bounded: one cue snaps at most one entry (nearest entry
/// wins), snapped entries stay in reference order (conflicting snaps dropped),
/// and at most 500 adjustments are emitted. Never throws; never mutates input.
/// </summary>
public static class CoarseEntrySnapper
{
    private const long GridMs = 6000;
    private const int MinGridEntries = 10;
    private const int MaxAdjustments = 500;

    /// <summary>
    /// True when at least 60% of the timeline's entries start on the 6000 ms
    /// grid (and there are at least 10 entries). Wordlist/LLM drafts are not
    /// coarse.
    /// </summary>
    public static bool DetectCoarseGrid(FilterDocument? timeline)
    {
        var entries = timeline?.Entries;
        if (entries is null || entries.Count == 0)
        {
            return false;
        }

        var total = 0;
        var onGrid = 0;
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                continue;
            }

            total++;
            if (entry.StartMs % GridMs == 0)
            {
                onGrid++;
            }
        }

        return total >= MinGridEntries && onGrid * 5 >= total * 3;
    }

    /// <summary>
    /// Snaps coarse language entries to local subtitle cues near
    /// <c>entry.StartMs + globalOffsetMs</c>. Returns an empty result when
    /// the timeline has no usable language entries or cues.
    /// </summary>
    public static CoarseSnapResult Snap(
        FilterDocument timeline,
        long globalOffsetMs,
        IReadOnlyList<SubtitleCue>? cues,
        long? runtimeMs,
        SynchronizationSettings? settings)
    {
        settings ??= new SynchronizationSettings().Clamp();
        var entries = timeline?.Entries ?? new List<FilterEntry>();

        var languageEntries = 0;
        foreach (var entry in entries)
        {
            if (entry is not null
                && string.Equals(entry.Category, "language", StringComparison.OrdinalIgnoreCase))
            {
                languageEntries++;
            }
        }

        if (entries.Count == 0 || cues is not { Count: > 0 } || languageEntries == 0)
        {
            return new CoarseSnapResult(Array.Empty<EntryAdjustment>(), 0, languageEntries, 0);
        }

        try
        {
            var windowMs = Math.Clamp(settings.CoarseSnapWindowMs, 1000, 15_000);
            var padMs = Math.Clamp(settings.CoarseSnapPadMs, 0, 1000);
            var effectiveRuntime = runtimeMs is long runtime && runtime > 0
                ? runtime
                : timeline?.Edition?.RuntimeMs ?? 0;
            if (effectiveRuntime < 0)
            {
                effectiveRuntime = 0;
            }

            var cueCanonical = new string?[cues.Count];
            var cueMatchForm = new string?[cues.Count];
            var cueTokens = new HashSet<string>?[cues.Count];
            for (var i = 0; i < cues.Count; i++)
            {
                var cue = cues[i];
                if (cue is null)
                {
                    continue;
                }

                cueCanonical[i] = TextNormalizer.Normalize(cue.Text);
                cueMatchForm[i] = TextNormalizer.MatchForm(cue.Text);
                if (cueCanonical[i] is string canonical)
                {
                    cueTokens[i] = new HashSet<string>(
                        canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                        StringComparer.Ordinal);
                }
            }

            // Pass 1: best candidate cue per entry (nearest; ties are ambiguous
            // and left for the global offset).
            var provisional = new List<Provisional>();
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (entry is null
                    || !string.Equals(entry.Category, "language", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryBuildLabelMatcher(entry.Label, out var matcher))
                {
                    continue;
                }

                var target = entry.StartMs + globalOffsetMs;
                var low = target - windowMs;
                var high = target + windowMs;

                var bestCueIndex = -1;
                var bestDistance = long.MaxValue;
                var tie = false;
                for (var cueIndex = 0; cueIndex < cues.Count; cueIndex++)
                {
                    var cue = cues[cueIndex];
                    var canonical = cueCanonical[cueIndex];
                    if (cue is null || string.IsNullOrEmpty(canonical))
                    {
                        continue;
                    }

                    if (cue.StartMs < low || cue.StartMs > high)
                    {
                        continue;
                    }

                    if (!matcher(canonical, cueMatchForm[cueIndex], cueTokens[cueIndex]))
                    {
                        continue;
                    }

                    var distance = Math.Abs(cue.StartMs - target);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestCueIndex = cueIndex;
                        tie = false;
                    }
                    else if (distance == bestDistance && cueIndex != bestCueIndex)
                    {
                        tie = true;
                    }
                }

                if (bestCueIndex < 0 || tie)
                {
                    continue;
                }

                provisional.Add(new Provisional(
                    index, entry.StartMs, bestCueIndex, cues[bestCueIndex]!.StartMs, bestDistance));
            }

            if (provisional.Count == 0)
            {
                return new CoarseSnapResult(Array.Empty<EntryAdjustment>(), 0, languageEntries, 0);
            }

            // Pass 2: one cue may snap at most one entry — the nearest entry in
            // reference order wins a shared cue.
            var byCue = new Dictionary<int, Provisional>();
            foreach (var candidate in provisional)
            {
                if (!byCue.TryGetValue(candidate.CueIndex, out var existing)
                    || candidate.Distance < existing.Distance
                    || (candidate.Distance == existing.Distance
                        && candidate.EntryIndex < existing.EntryIndex))
                {
                    byCue[candidate.CueIndex] = candidate;
                }
            }

            var unique = new List<Provisional>(byCue.Values);
            unique.Sort(static (a, b) => a.EntryIndex.CompareTo(b.EntryIndex));

            // Pass 3: chronological order of snapped entries must follow
            // reference order — drop conflicting snaps.
            var adjustments = new List<EntryAdjustment>(Math.Min(unique.Count, MaxAdjustments));
            var lastCueStartMs = long.MinValue;
            foreach (var candidate in unique)
            {
                if (adjustments.Count >= MaxAdjustments)
                {
                    break;
                }

                var cue = cues[candidate.CueIndex];
                if (cue is null || cue.StartMs <= lastCueStartMs)
                {
                    continue;
                }

                var newStart = cue.StartMs - padMs;
                var newEnd = cue.EndMs + padMs;
                if (newStart < 0)
                {
                    newStart = 0;
                }

                if (effectiveRuntime > 0 && newEnd > effectiveRuntime)
                {
                    newEnd = effectiveRuntime;
                }

                if (newStart < 0 || newEnd <= newStart)
                {
                    continue;
                }

                if (effectiveRuntime > 0 && newStart >= effectiveRuntime)
                {
                    continue;
                }

                adjustments.Add(new EntryAdjustment
                {
                    EntryIndex = candidate.EntryIndex,
                    OriginalStartMs = candidate.OriginalStartMs,
                    StartMs = newStart,
                    EndMs = newEnd
                });
                lastCueStartMs = cue.StartMs;
            }

            var snapped = adjustments.Count;
            var ratio = languageEntries > 0
                ? Math.Round(snapped / (double)languageEntries, 4)
                : 0;
            return new CoarseSnapResult(adjustments, snapped, languageEntries, ratio);
        }
        catch
        {
            return new CoarseSnapResult(Array.Empty<EntryAdjustment>(), 0, languageEntries, 0);
        }
    }

    private sealed record Provisional(
        int EntryIndex,
        long OriginalStartMs,
        int CueIndex,
        long CueStartMs,
        long Distance);

    private delegate bool CueMatcher(string cueCanonical, string? cueMatchForm, HashSet<string>? cueTokens);

    private static bool TryBuildLabelMatcher(string? label, out CueMatcher matcher)
    {
        matcher = static (_, _, _) => false;
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        var matchForm = TextNormalizer.MatchForm(label);
        if (string.IsNullOrWhiteSpace(matchForm))
        {
            return false;
        }

        // Single-token labels (masked profanity like G*d / Sh*t, or a plain
        // profanity word) resolve through MaskedTokenResolver.
        if (matchForm.IndexOf(' ') < 0)
        {
            if (TextNormalizer.IsGenericLabel(label))
            {
                return false;
            }

            var patternBody = MaskedTokenResolver.BuildTokenPattern(matchForm, flexibleRuns: false);
            if (string.IsNullOrEmpty(patternBody))
            {
                return false;
            }

            Regex regex;
            try
            {
                regex = new Regex(
                    "(?<![a-z0-9])" + patternBody + "(?![a-z0-9])",
                    RegexOptions.CultureInvariant);
            }
            catch
            {
                return false;
            }

            matcher = (canonical, _, _) => regex.IsMatch(canonical);
            return true;
        }

        // Multi-token full-text label: unambiguous (not generic) and matched
        // through TextNormalizer.
        var canonical = TextNormalizer.Normalize(label);
        if (string.IsNullOrEmpty(canonical) || TextNormalizer.IsGenericLabel(label, canonical))
        {
            return false;
        }

        var truncated = TextNormalizer.IsTruncated(label);
        var labelTokens = canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        matcher = (cueCanonical, cueMatchForm, cueTokens) =>
        {
            if (TextNormalizer.Matches(canonical, cueCanonical, matchForm, truncated, cueMatchForm))
            {
                return true;
            }

            if (cueTokens is null || labelTokens.Length < 2)
            {
                return false;
            }

            // Substring containment: the matched label appears as a contiguous
            // canonical token run inside a longer cue line.
            var cueList = cueCanonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cueList.Length < labelTokens.Length)
            {
                return false;
            }

            for (var i = 0; i + labelTokens.Length <= cueList.Length; i++)
            {
                var all = true;
                for (var j = 0; j < labelTokens.Length; j++)
                {
                    if (!string.Equals(cueList[i + j], labelTokens[j], StringComparison.Ordinal))
                    {
                        all = false;
                        break;
                    }
                }

                if (all)
                {
                    return true;
                }
            }

            return false;
        };
        return true;
    }
}
