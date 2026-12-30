using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Extracts dialogue anchor candidates from a filter timeline (spec §5).
///
/// Only entries whose label is a distinctive dialogue string (≥ 2 alphanumeric
/// tokens and ≥ 8 normalized characters, never a generic label like
/// <c>profanity</c>/<c>language</c>/<c>mute</c>) become anchors. Wordlist
/// entries (<c>provenance.source == "wordlist"</c>) carry the EXACT cue text and
/// were built as <c>cue.StartMs - CuePadMs .. cue.EndMs + CuePadMs</c>, so the
/// reference cue start is recovered as <c>StartMs + CuePadMs</c>; their weight is
/// scaled by token count plus a small uniqueness bonus. Other provenance gets a
/// lower-confidence anchor (weight 0.5, own start as reference, no pad assumed).
///
/// Output is ordered by <see cref="AnchorCandidate.ReferenceAnchorMs"/> with
/// deterministic tie-breaks; the input document is never modified.
/// </summary>
public static class AnchorExtractor
{
    public static IReadOnlyList<AnchorCandidate> Extract(FilterDocument? timeline)
    {
        if (timeline?.Entries is not { Count: > 0 } entries)
        {
            return Array.Empty<AnchorCandidate>();
        }

        var anchors = new List<AnchorCandidate>();
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Label))
            {
                continue;
            }

            if (!TextNormalizer.IsDistinctiveLabel(entry.Label, out var canonical, out var matchForm)
                || canonical is null)
            {
                continue;
            }

            var tokens = TextNormalizer.TokenCount(canonical);
            var source = entry.Provenance?.Source;
            var isWordlist = string.Equals(source, "wordlist", StringComparison.OrdinalIgnoreCase);
            var truncated = TextNormalizer.IsTruncated(entry.Label);

            long referenceStart;
            long referenceEnd;
            double weight;
            bool lowerConfidence;
            if (isWordlist)
            {
                referenceStart = entry.StartMs + WordlistClassifier.CuePadMs;
                referenceEnd = Math.Max(referenceStart, entry.EndMs - WordlistClassifier.CuePadMs);
                weight = WordlistWeight(tokens);
                lowerConfidence = false;
            }
            else
            {
                referenceStart = entry.StartMs;
                referenceEnd = Math.Max(entry.StartMs, entry.EndMs);
                weight = 0.5;
                lowerConfidence = true;
            }

            anchors.Add(new AnchorCandidate(
                referenceStart,
                referenceEnd,
                canonical,
                matchForm ?? canonical,
                truncated,
                tokens,
                weight,
                lowerConfidence,
                source));
        }

        anchors.Sort(static (a, b) =>
        {
            var byStart = a.ReferenceAnchorMs.CompareTo(b.ReferenceAnchorMs);
            if (byStart != 0)
            {
                return byStart;
            }

            var byEnd = a.ReferenceEndMs.CompareTo(b.ReferenceEndMs);
            if (byEnd != 0)
            {
                return byEnd;
            }

            return string.CompareOrdinal(a.NormalizedText, b.NormalizedText);
        });

        return anchors;
    }

    /// <summary>
    /// High-provenance weight: <c>min(1.0, tokens / 6.0)</c> plus a small
    /// uniqueness bonus for longer phrases (never above 1.0).
    /// </summary>
    private static double WordlistWeight(int tokens)
    {
        var baseWeight = Math.Min(1.0, tokens / 6.0);
        var bonus = tokens >= 5 ? 0.20 : tokens >= 3 ? 0.10 : 0.05;
        return Math.Min(1.0, baseWeight + bonus);
    }
}
