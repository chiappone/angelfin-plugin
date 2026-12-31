using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Extracts dialogue anchor candidates from a filter timeline (spec §5).
///
/// Distinctive dialogue labels (≥ 2 alphanumeric tokens and ≥ 8 normalized
/// characters, never a generic label like <c>profanity</c>/<c>language</c>/
/// <c>mute</c>) become <see cref="AnchorKind.LabelText"/> anchors (wordlist
/// provenance) or <see cref="AnchorKind.DescriptionLabel"/> anchors
/// (non-language descriptive labels such as imported visual descriptions).
/// Wordlist entries (<c>provenance.source == "wordlist"</c>) carry the EXACT
/// cue text and were built as <c>cue.StartMs - CuePadMs .. cue.EndMs + CuePadMs</c>,
/// so the reference cue start is recovered as <c>StartMs + CuePadMs</c>; their
/// weight is scaled by token count plus a small uniqueness bonus.
///
/// Wave 6: language entries whose label is a single masked/plain profanity
/// term token (1–2 tokens, ≥ 3 characters each, masked characters
/// <c>* # @ $ %</c> preserved) become <see cref="AnchorKind.TermToken"/>
/// anchors (weight 0.6, <see cref="AnchorCandidate.LowerConfidence"/> true;
/// reference start = <c>entry.StartMs</c> + <c>CuePadMs</c> only for wordlist
/// provenance). Generic labels remain rejected.
///
/// Output is ordered by <see cref="AnchorCandidate.ReferenceAnchorMs"/> with
/// deterministic tie-breaks; the input document is never modified.
/// </summary>
public static class AnchorExtractor
{
    private const double TermWeight = 0.6;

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

            var source = entry.Provenance?.Source;
            var isWordlist = string.Equals(source, "wordlist", StringComparison.OrdinalIgnoreCase);
            var isLanguage = string.Equals(entry.Category, "language", StringComparison.OrdinalIgnoreCase);
            var maskedForm = string.Empty;
            var termTokens = 0;
            var isTermLabel = isLanguage
                && TryTermTokenLabel(entry.Label, out maskedForm, out termTokens);
            var termHasMask = isTermLabel
                && maskedForm.IndexOfAny(new[] { '*', '@', '#', '$', '%' }) >= 0;
            var isDistinctive = TextNormalizer.IsDistinctiveLabel(
                entry.Label, out var canonical, out var matchForm);

            if (isTermLabel && (termHasMask || !isDistinctive))
            {
                long referenceStart;
                long referenceEnd;
                if (isWordlist)
                {
                    referenceStart = entry.StartMs + WordlistClassifier.CuePadMs;
                    referenceEnd = Math.Max(referenceStart, entry.EndMs - WordlistClassifier.CuePadMs);
                }
                else
                {
                    referenceStart = entry.StartMs;
                    referenceEnd = Math.Max(entry.StartMs, entry.EndMs);
                }

                anchors.Add(new AnchorCandidate(
                    referenceStart,
                    referenceEnd,
                    canonical ?? TextNormalizer.Normalize(entry.Label) ?? maskedForm,
                    maskedForm,
                    false,
                    termTokens,
                    TermWeight,
                    true,
                    source,
                    AnchorKind.TermToken));
                continue;
            }

            if (isDistinctive && canonical is not null)
            {
                var tokens = TextNormalizer.TokenCount(canonical);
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
                    source,
                    isLanguage ? AnchorKind.LabelText : AnchorKind.DescriptionLabel));
            }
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

            var byKind = a.Kind.CompareTo(b.Kind);
            if (byKind != 0)
            {
                return byKind;
            }

            return string.CompareOrdinal(a.NormalizedText, b.NormalizedText);
        });

        return anchors;
    }

    /// <summary>
    /// Wave 6: true when a language label is a single masked/plain profanity
    /// term token (or a two-token masked phrase such as <c>th* h*ll</c>).
    /// Generic labels are rejected.
    /// </summary>
    private static bool TryTermTokenLabel(string label, out string maskedForm, out int tokenCount)
    {
        maskedForm = string.Empty;
        tokenCount = 0;

        var trimmed = label.Trim();
        if (trimmed.Length == 0 || TextNormalizer.IsGenericLabel(trimmed))
        {
            return false;
        }

        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2)
        {
            return false;
        }

        var minTokenLength = parts.Length == 1 ? 3 : 2;
        var totalLength = 0;
        foreach (var part in parts)
        {
            var token = part.Trim('"', '\'', '’', '.', ',', '!', '?', ';', ':', '(', ')', '[', ']');
            if (token.Length < minTokenLength)
            {
                return false;
            }

            totalLength += token.Length;

            var hasLetter = false;
            foreach (var ch in token)
            {
                if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
                {
                    hasLetter = true;
                }
                else if (ch is '*' or '@' or '#' or '$' or '%' or '\'')
                {
                    // mask characters / apostrophes are allowed
                }
                else
                {
                    return false;
                }
            }

            if (!hasLetter)
            {
                return false;
            }
        }

        if (totalLength < 3)
        {
            return false;
        }

        maskedForm = trimmed.ToLowerInvariant();
        tokenCount = parts.Length;
        return true;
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
