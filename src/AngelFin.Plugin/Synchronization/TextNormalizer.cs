using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Deterministic text normalization and wildcard/tolerant matching used on BOTH
/// sides of anchor matching (filter labels and local cue text).
///
/// Normalization (canonical form): lowercase; typographic quotes/apostrophes to
/// ASCII; strip HTML tags; strip hearing-impaired annotations (fully enclosed
/// <c>[...]</c> / <c>(...)</c> segments); strip <c>&gt;&gt;</c>/<c>&lt;&lt;</c>,
/// music glyphs and leading speaker dashes; replace every non <c>[a-z0-9]</c>
/// character with a space; collapse spaces; trim.
///
/// A second "match form" preserves the masking characters <c>* # @ $ %</c> so
/// wildcard matching can run before masking is erased (masked profanity like
/// <c>f*ck</c> / <c>sh*t</c> becomes <c>[a-z0-9]{0,3}</c>).
///
/// Matching order: exact canonical equality → wildcard (regex built from the
/// match form, symmetric) → elongation collapse (runs of ≥3 identical letters
/// collapse to 1) → ellipsis truncation prefix match on ≥2 tokens. Wildcard and
/// prefix matches require ≥2 tokens so a single word can never match loosely.
/// </summary>
public static class TextNormalizer
{
    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Bracketed = new(@"\[[^\]]*\]", RegexOptions.Compiled);
    private static readonly Regex Parenthesized = new(@"\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex ArrowRuns = new(@">>|<<", RegexOptions.Compiled);
    private static readonly Regex Music = new("[♪♫♬🎵🎶]", RegexOptions.Compiled);
    private static readonly Regex LeadingDash = new(@"^\s*[-–—]\s*", RegexOptions.Compiled);
    private static readonly Regex NonCanonical = new("[^a-z0-9]+", RegexOptions.Compiled);
    private static readonly Regex NonMatchForm = new("[^a-z0-9*#@$%]+", RegexOptions.Compiled);
    private static readonly Regex RunOfLetters = new(@"([a-z])\1{2,}", RegexOptions.Compiled);
    private static readonly Regex MaskRun = new("[*#@$%]+", RegexOptions.Compiled);

    /// <summary>Generic labels that never identify a unique dialogue event (spec §5).</summary>
    private static readonly HashSet<string> GenericLabels = new(StringComparer.Ordinal)
    {
        "profanity",
        "language",
        "strong language",
        "dialogue",
        "mute",
        "swearing",
        "language profanity",
        "sexual references"
    };

    /// <summary>Canonical (searchable) form of a text, or null when nothing usable remains.</summary>
    public static string? Normalize(string? text)
    {
        var prepared = Prepare(text);
        if (prepared is null)
        {
            return null;
        }

        var lowered = prepared.ToLowerInvariant();
        var stripped = NonCanonical.Replace(lowered, " ").Trim();
        return stripped.Length == 0 ? null : stripped;
    }

    /// <summary>
    /// Match form: like <see cref="Normalize"/> but masking characters
    /// <c>* # @ $ %</c> survive inside tokens so wildcards can be matched with a
    /// regex. Empty string when nothing survives.
    /// </summary>
    public static string? MatchForm(string? text)
    {
        var prepared = Prepare(text);
        if (prepared is null)
        {
            return null;
        }

        var lowered = prepared.ToLowerInvariant();
        var stripped = NonMatchForm.Replace(lowered, " ").Trim();
        return stripped.Length == 0 ? null : stripped;
    }

    /// <summary>True when the raw anchor text ends with an ellipsis marker before normalization.</summary>
    public static bool IsTruncated(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.TrimEnd();
        return trimmed.EndsWith("...", StringComparison.Ordinal)
            || trimmed.EndsWith("…", StringComparison.Ordinal)
            || trimmed.EndsWith("..", StringComparison.Ordinal);
    }

    /// <summary>Alphanumeric token count of a canonical string (0 for blank).</summary>
    public static int TokenCount(string? canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return 0;
        }

        return canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>True when the label is generic / non-identifying (never an anchor).</summary>
    public static bool IsGenericLabel(string? label, string? canonical = null)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return true;
        }

        var norm = canonical ?? Normalize(label);
        if (string.IsNullOrWhiteSpace(norm))
        {
            return true;
        }

        if (GenericLabels.Contains(norm))
        {
            return true;
        }

        // Raw-label comparison for labels whose normalization adds noise.
        var rawLower = label.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        return GenericLabels.Contains(rawLower);
    }

    /// <summary>True when the label is distinctive enough to be a dialogue anchor.</summary>
    public static bool IsDistinctiveLabel(string? label, out string? canonical, out string? matchForm)
    {
        canonical = null;
        matchForm = null;
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        canonical = Normalize(label);
        if (canonical is null || canonical.Length < 8)
        {
            return false;
        }

        if (TokenCount(canonical) < 2)
        {
            return false;
        }

        if (IsGenericLabel(label, canonical))
        {
            return false;
        }

        matchForm = MatchForm(label) ?? canonical;
        return true;
    }

    /// <summary>
    /// Anchor ↔ cue matching. Inputs are canonical strings; when the anchor's
    /// raw text carried masking characters pass <paramref name="anchorMatchForm"/>
    /// (and <paramref name="truncated"/> for ellipsis anchors).
    /// </summary>
    public static bool Matches(
        string? anchorCanonical,
        string? cueCanonical,
        string? anchorMatchForm = null,
        bool truncated = false,
        string? cueMatchForm = null)
    {
        if (string.IsNullOrWhiteSpace(anchorCanonical) || string.IsNullOrWhiteSpace(cueCanonical))
        {
            return false;
        }

        // 1. Exact canonical equality.
        if (string.Equals(anchorCanonical, cueCanonical, StringComparison.Ordinal))
        {
            return true;
        }

        var anchorTokens = TokenCount(anchorCanonical);
        var cueTokens = TokenCount(cueCanonical);
        if (anchorTokens < 1 || cueTokens < 1)
        {
            return false;
        }

        // 2. Wildcard matching (masking characters act as 0..3 alphanumerics).
        var anchorHasMask = HasMask(anchorMatchForm) || HasMask(anchorCanonical);
        var cueHasMask = HasMask(cueMatchForm) || HasMask(cueCanonical);
        if ((anchorHasMask || cueHasMask) && anchorTokens >= 2)
        {
            if (anchorHasMask && WildcardMatch(anchorMatchForm ?? anchorCanonical, cueCanonical))
            {
                return true;
            }

            if (cueHasMask && WildcardMatch(cueMatchForm ?? cueCanonical, anchorCanonical))
            {
                return true;
            }

            if (anchorHasMask && cueHasMask)
            {
                // Both sides are masked with possibly different spellings
                // (f*ck vs f**k): compare each wildcard pattern against the
                // other side's mask-less form.
                if (WildcardMatch(anchorMatchForm!, StripMasks(cueMatchForm!)))
                {
                    return true;
                }

                if (WildcardMatch(cueMatchForm!, StripMasks(anchorMatchForm!)))
                {
                    return true;
                }
            }
        }

        // 3. Elongation collapse (runs of >= 3 identical letters collapse to 1).
        var anchorCollapsed = CollapseElongation(anchorCanonical);
        var cueCollapsed = CollapseElongation(cueCanonical);
        if (anchorTokens >= 2 && string.Equals(anchorCollapsed, cueCollapsed, StringComparison.Ordinal))
        {
            return true;
        }

        // 4. Ellipsis truncation: prefix match on the first >= 2 tokens.
        if (truncated && anchorTokens >= 2)
        {
            var prefixTokens = anchorCanonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var cueTokenList = cueCanonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cueTokenList.Length >= 2 && prefixTokens.Length <= cueTokenList.Length)
            {
                var all = true;
                for (var i = 0; i < prefixTokens.Length; i++)
                {
                    if (!string.Equals(prefixTokens[i], cueTokenList[i], StringComparison.Ordinal)
                        && !string.Equals(
                            CollapseElongation(prefixTokens[i]),
                            CollapseElongation(cueTokenList[i]),
                            StringComparison.Ordinal))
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
        }

        return false;
    }

    /// <summary>Collapses runs of ≥3 identical letters to a single letter.</summary>
    public static string CollapseElongation(string text) => RunOfLetters.Replace(text, "$1");

    /// <summary>First-token prefix bucket key (first character of the first token).</summary>
    public static string BucketKey(string? canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return string.Empty;
        }

        var trimmed = canonical.TrimStart(' ', '*', '#', '@', '$', '%');
        return trimmed.Length == 0 ? string.Empty : trimmed[..1];
    }

    private static bool HasMask(string? value) =>
        !string.IsNullOrEmpty(value) && value.IndexOfAny(new[] { '*', '#', '@', '$', '%' }) >= 0;

    /// <summary>Mask form with mask runs removed (<c>f*ck</c> → <c>fck</c>).</summary>
    private static string StripMasks(string value)
    {
        var stripped = MaskRun.Replace(value, string.Empty);
        var cleaned = NonCanonical.Replace(stripped.ToLowerInvariant(), " ").Trim();
        return cleaned;
    }

    private static bool WildcardMatch(string patternForm, string targetCanonical)
    {
        if (string.IsNullOrWhiteSpace(patternForm) || string.IsNullOrWhiteSpace(targetCanonical))
        {
            return false;
        }

        // Build an anchored regex: mask runs → [a-z0-9]{0,3}; everything else escaped.
        var builder = new StringBuilder("^");
        var index = 0;
        while (index < patternForm.Length)
        {
            var ch = patternForm[index];
            if (IsMaskChar(ch))
            {
                while (index < patternForm.Length && IsMaskChar(patternForm[index]))
                {
                    index++;
                }

                builder.Append("[a-z0-9]{0,3}");
                continue;
            }

            if (ch == ' ')
            {
                builder.Append(" +");
            }
            else
            {
                builder.Append(Regex.Escape(ch.ToString()));
            }

            index++;
        }

        builder.Append('$');
        return Regex.IsMatch(targetCanonical, builder.ToString(), RegexOptions.CultureInvariant);
    }

    private static bool IsMaskChar(char ch) => ch is '*' or '#' or '@' or '$' or '%';

    private static string? Prepare(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text;
        value = value.Replace('’', '\'').Replace('‘', '\'')
            .Replace('“', '"').Replace('”', '"')
            .Replace('´', '\'').Replace('`', '\'');
        value = HtmlTag.Replace(value, " ");
        value = Bracketed.Replace(value, " ");
        value = Parenthesized.Replace(value, " ");
        value = ArrowRuns.Replace(value, " ");
        value = Music.Replace(value, " ");

        // Leading speaker dashes (possibly several stacked dashes).
        while (true)
        {
            var next = LeadingDash.Replace(value, string.Empty);
            if (ReferenceEquals(next, value) || next == value)
            {
                break;
            }

            value = next;
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
