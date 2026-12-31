using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Generation.Analysis;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Wave 6: resolves masked profanity tokens (e.g. <c>G*d</c>, <c>Sh*t</c>,
/// <c>B**ch</c>) into candidate canonical words by intersecting the token's
/// exact length + fixed letters with the reviewed wordlist vocabulary plus a
/// small curated supplement observed in VidAngel/JCF imports.
///
/// Mask scheme (VidAngel/JCF): one mask character <c>* @ # $ %</c> stands for
/// exactly ONE masked letter. Resolution never invents candidates: a token
/// resolves only when at least one vocabulary word has the same length and
/// the same fixed letters. Unresolved tokens fall back to an exact-length
/// wildcard pattern (<c>[a-z]</c> per mask character).
///
/// Curated supplement words (justified by the host imported-filter token scan
/// — see docs/SYNCHRONIZATION.md): god, jesus, christ, hell, damn, crap, lord,
/// pussy, nigger, the, screw, bloody, balls, butt, bugger, nuts, faggot,
/// bollocks, arse, tits, tit, fag, kraut, vagina, dumb, boobs, retard, sex,
/// naked, nude, idiot, stupid.
/// </summary>
public static class MaskedTokenResolver
{
    public const int MaxCandidates = 8;

    private static readonly char[] MaskChars = { '*', '@', '#', '$', '%' };

    private static readonly string[] CuratedWords =
    {
        "arse", "balls", "bloody", "boobs", "bollocks", "bugger", "butt",
        "christ", "crap", "damn", "dumb", "fag", "faggot", "god", "hell",
        "idiot", "jesus", "kraut", "lord", "naked", "nigger", "nude", "nuts",
        "pussy", "retard", "screw", "sex", "stupid", "the", "tits", "tit",
        "vagina"
    };

    private static readonly Lazy<IReadOnlyList<string>> VocabularyWords = new(BuildVocabulary);

    /// <summary>All resolvable words (wordlist vocabulary + curated supplement), lowercased.</summary>
    public static IReadOnlyList<string> Vocabulary => VocabularyWords.Value;

    /// <summary>True when the token carries at least one mask character.</summary>
    public static bool IsMasked(string? token) =>
        !string.IsNullOrEmpty(token) && token.IndexOfAny(MaskChars) >= 0;

    /// <summary>
    /// Candidate canonical words for a masked token (empty when none match the
    /// exact length + fixed letters). Sorted ordinal, capped at 8.
    /// </summary>
    public static IReadOnlyList<string> Resolve(string? maskedToken)
    {
        var token = NormalizeToken(maskedToken);
        if (token.Length == 0 || !IsMasked(token))
        {
            return Array.Empty<string>();
        }

        var candidates = new List<string>();
        foreach (var word in Vocabulary)
        {
            if (word.Length != token.Length)
            {
                continue;
            }

            var matches = true;
            for (var i = 0; i < token.Length; i++)
            {
                var ch = token[i];
                if (IsMaskChar(ch))
                {
                    continue;
                }

                if (ch != word[i])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                candidates.Add(word);
                if (candidates.Count >= MaxCandidates)
                {
                    break;
                }
            }
        }

        candidates.Sort(StringComparer.Ordinal);
        return candidates;
    }

    /// <summary>
    /// Builds a token regex body (no lookarounds): resolved candidates become
    /// an alternation of escaped exact words; unresolved tokens become an
    /// exact-length mask pattern (one <c>[a-z]</c> per mask character), or a
    /// <c>{k-1,k,k+1}</c> flexible variant when <paramref name="flexibleRuns"/>
    /// is true (fallback pass only).
    /// </summary>
    public static string BuildTokenPattern(string? maskedToken, bool flexibleRuns)
    {
        var token = NormalizeToken(maskedToken);
        if (token.Length == 0)
        {
            return string.Empty;
        }

        if (!flexibleRuns)
        {
            var resolved = Resolve(token);
            if (resolved.Count > 0)
            {
                var builder = new StringBuilder("(?:");
                for (var i = 0; i < resolved.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append('|');
                    }

                    builder.Append(Regex.Escape(resolved[i]));
                }

                builder.Append(')');
                return builder.ToString();
            }
        }

        return BuildMaskPattern(token, flexibleRuns);
    }

    /// <summary>Exact-length (or flexible ±1) mask pattern body for a token.</summary>
    public static string BuildMaskPattern(string? maskedToken, bool flexibleRuns)
    {
        var token = NormalizeToken(maskedToken);
        var builder = new StringBuilder();
        var index = 0;
        while (index < token.Length)
        {
            var ch = token[index];
            if (IsMaskChar(ch))
            {
                var runStart = index;
                while (index < token.Length && IsMaskChar(token[index]))
                {
                    index++;
                }

                var run = index - runStart;
                if (flexibleRuns)
                {
                    var low = Math.Max(1, run - 1);
                    builder.Append("[a-z]{").Append(low).Append(',').Append(run + 1).Append('}');
                }
                else
                {
                    builder.Append("[a-z]{").Append(run).Append('}');
                }

                continue;
            }

            if (ch == '\'')
            {
                builder.Append("'?");
            }
            else
            {
                builder.Append(Regex.Escape(ch.ToString()));
            }

            index++;
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> BuildVocabulary()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in WordlistClassifier.Vocabulary)
        {
            if (!string.IsNullOrWhiteSpace(word))
            {
                words.Add(word.ToLowerInvariant());
            }
        }

        foreach (var word in CuratedWords)
        {
            words.Add(word);
        }

        var ordered = new List<string>(words);
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    private static string NormalizeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        return token.Trim().Trim('\'', '’', '"', '.', ',', '!', '?', ';', ':', '(', ')', '[', ']')
            .ToLowerInvariant();
    }

    private static bool IsMaskChar(char ch) => ch is '*' or '@' or '#' or '$' or '%';
}
