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

    /// <summary>
    /// Second-stage check on the candidate name once the item's year is
    /// known: a conflicting release year in the name ("Female Fight Club
    /// 2016" vs Fight Club 1999 — live finding) or a TV-episode marker
    /// (S01E10) disqualifies the candidate. Names without a year or episode
    /// marker pass this check (the token gate still applies).
    /// </summary>
    public static bool MatchesYear(string? candidateName, int? itemYear)
    {
        if (string.IsNullOrWhiteSpace(candidateName))
        {
            return false;
        }

        // TV-episode release names (S01E10, 1x02, "Season 1 Episode 10")
        // are never movie subtitles; generation only targets movies.
        if (EpisodeMarker().IsMatch(candidateName))
        {
            return false;
        }

        if (itemYear is null)
        {
            return true; // nothing to conflict with
        }

        var nameYear = YearMarker().Match(candidateName);
        return !nameYear.Success
            || nameYear.Groups[1].Value.Equals(itemYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>First 4-digit year 1900–2099 in the name.</summary>
    private static System.Text.RegularExpressions.Regex YearMarker() =>
        new(@"(?:^|\D)(19\d{2}|20\d{2})(?:\D|$)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Ranking score for a candidate that passed both gates: higher = more
    /// likely the right movie. Token match = 1; a name year equal to the
    /// item's year = +2; the full title as a substring = +1. Wrong-title and
    /// year/episode-conflicting candidates score int.MinValue (gates reject).
    /// Live finding: for "Fight Club" the correct "Fight.Club.1999.REMASTERED"
    /// ranked below a TV episode and "Female Fight Club 2016" under the old
    /// claimed-language sort — scoring puts the real movie first.
    /// </summary>
    public static int Score(string requestTitle, string candidateName, int? itemYear)
    {
        if (!Matches(requestTitle, candidateName) || !MatchesYear(candidateName, itemYear))
        {
            return int.MinValue;
        }

        var score = 1;
        if (itemYear is not null && YearMarker().Match(candidateName) is { Success: true } y
            && y.Groups[1].Value == itemYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            score += 2;
        }

        var normalizedTitle = Normalize(requestTitle);
        if (normalizedTitle.Length > 0 && Normalize(candidateName).Contains(normalizedTitle, StringComparison.Ordinal))
        {
            score += 1;
        }

        return score;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var chars = value.ToLowerInvariant().ToArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i]))
            {
                chars[i] = ' ';
            }
        }

        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>TV episode markers: S01E10, 1x02 (word-bounded), "Season 1".</summary>
    private static System.Text.RegularExpressions.Regex EpisodeMarker() =>
        new(@"\b[sS]\d{1,2}[\s.\-_]?[eE]\d{1,3}\b|\b\d{1,2}[xX]\d{1,3}\b|\b[sS]eason\s+\d{1,2}\b", System.Text.RegularExpressions.RegexOptions.Compiled);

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
