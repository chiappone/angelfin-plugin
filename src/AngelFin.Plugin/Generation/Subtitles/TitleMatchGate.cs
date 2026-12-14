using System;
using System.Collections.Generic;
using System.Linq;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Title-match gate for subtitlecat candidates (live finding 2026-12-14):
/// subtitlecat's search is fuzzy and returned a <em>Fantasy Island</em>
/// subtitle for a "Fight Club" query — an English file, so the language gate
/// passed and the classifiers silently worked on a wrong movie's dialogue.
/// Candidates whose name shares no significant token with the requested
/// title are rejected before any download.
/// </summary>
public static class TitleMatchGate
{
    /// <summary>Minimum length for a token to be significant in the match.</summary>
    private const int MinTokenLength = 3;

    /// <summary>
    /// True when the candidate subtitle's name plausibly belongs to the
    /// requested title. Names carry release junk ("fight.club.1999.720p"),
    /// so matching is token-set based after normalization. Every significant
    /// request token (len ≥ 3) must appear among the name's tokens; titles
    /// with no significant tokens (e.g. "It") always match (can't gate).
    /// </summary>
    public static bool Matches(string requestTitle, string? candidateName)
    {
        if (string.IsNullOrWhiteSpace(candidateName))
        {
            return false;
        }

        var requestTokens = Tokens(requestTitle).ToHashSet(StringComparer.Ordinal);
        if (requestTokens.Count == 0)
        {
            return true; // nothing to verify against — don't block
        }

        var nameTokens = Tokens(candidateName).ToHashSet(StringComparer.Ordinal);
        return requestTokens.All(nameTokens.Contains);
    }

    private static IEnumerable<string> Tokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        // Normalize separators/punctuation ("fight.club" → "fight club").
        var chars = value.ToLowerInvariant().ToArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i]))
            {
                chars[i] = ' ';
            }
        }

        foreach (var token in new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Length >= MinTokenLength)
            {
                yield return token;
            }
        }
    }
}
