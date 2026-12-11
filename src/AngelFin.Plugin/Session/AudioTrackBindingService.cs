using System;
using System.Collections.Generic;
using System.Linq;

namespace AngelFin.Plugin.Session;

/// <summary>Outcome of the audio-track language binding check (PLG-023, spec §3.3).</summary>
public enum AudioBindingStatus
{
    /// <summary>Active audio track matches the filter edition's audioLanguage — enforce normally.</summary>
    Ok,

    /// <summary>
    /// Active track language is unknown or differs from the filter edition's
    /// audioLanguage — language-category mutes degrade to report-only for this
    /// session. Visual-category skips are unaffected.
    /// </summary>
    DegradeLanguageMutesToReportOnly
}

/// <summary>Result of evaluating the audio-track binding for a session snapshot.</summary>
public sealed record BindingDecision
{
    public required AudioBindingStatus Status { get; init; }

    /// <summary>Human-readable reason (for logs / status surfacing). Null when ok.</summary>
    public string? Reason { get; init; }

    /// <summary>Resolved active track language, when known.</summary>
    public string? ActiveLanguage { get; init; }

    /// <summary>The filter edition's expected audioLanguage, when declared.</summary>
    public string? FilterLanguage { get; init; }

    public static BindingDecision Ok(string? activeLanguage, string? filterLanguage) => new()
    {
        Status = AudioBindingStatus.Ok,
        ActiveLanguage = activeLanguage,
        FilterLanguage = filterLanguage
    };

    public static BindingDecision Degrade(string reason, string? activeLanguage, string? filterLanguage) => new()
    {
        Status = AudioBindingStatus.DegradeLanguageMutesToReportOnly,
        Reason = reason,
        ActiveLanguage = activeLanguage,
        FilterLanguage = filterLanguage
    };
}

/// <summary>
/// Audio-track language binding (PLG-023, spec §3.3).
///
/// A filter edition is authored against a specific audio language (its
/// <c>edition.audioLanguage</c>). If the session's active audio track language
/// is unknown (no selected track index, or the stream languages are not
/// reported) or differs from the filter's language, language-category mutes
/// would mute the wrong content — they degrade to report-only (logged, never
/// fired) for that session. Visual-category intervals (skips) are
/// track-independent and keep enforcing.
///
/// Pure and stateless: callers re-evaluate on every relevant snapshot
/// (playback start, audio track change). Use <see cref="ActiveLanguageOf"/>
/// to resolve the selected track's language from a snapshot.
/// </summary>
public sealed class AudioTrackBindingService
{
    /// <summary>
    /// Resolve the language of the session's active audio track. Null when
    /// unknown: no track index reported, the index is out of range, or the
    /// stream list carries no languages.
    /// </summary>
    public static string? ActiveLanguageOf(SessionSnapshot snapshot)
    {
        if (snapshot.AudioStreamIndex is not int index)
        {
            return null;
        }

        var languages = snapshot.AudioLanguages;
        if (languages.Count == 0 || index < 0 || index >= languages.Count)
        {
            return null;
        }

        var language = languages[index];
        return string.IsNullOrWhiteSpace(language) ? null : language.Trim();
    }

    /// <summary>
    /// Evaluate the binding for a snapshot against a filter edition's
    /// declared audioLanguage (may be null when the edition declares none —
    /// in that case a known active language still binds ok: there is nothing
    /// to mismatch, and mutes follow whatever track plays).
    /// </summary>
    public BindingDecision Evaluate(SessionSnapshot snapshot, string? filterAudioLanguage)
    {
        var active = ActiveLanguageOf(snapshot);

        if (active is null)
        {
            return BindingDecision.Degrade(
                "active audio track language unknown — language mutes degrade to report-only",
                null,
                filterAudioLanguage);
        }

        if (string.IsNullOrWhiteSpace(filterAudioLanguage))
        {
            return BindingDecision.Ok(active, filterAudioLanguage);
        }

        if (filterAudioLanguage is null || !LanguagesEquivalent(active, filterAudioLanguage))
        {
            return BindingDecision.Degrade(
                $"active audio track language '{active}' differs from filter audioLanguage '{filterAudioLanguage}'"
                + " — language mutes degrade to report-only",
                active,
                filterAudioLanguage);
        }

        return BindingDecision.Ok(active, filterAudioLanguage);
    }

    /// <summary>
    /// ISO 639-1 → 639-2 equivalents. Angelfin's deploy route emits 639-1
    /// ('en') while Jellyfin reports track languages as 639-2 ('eng'); an
    /// exact-string compare degraded every language mute. Falls back to a
    /// case-insensitive exact compare for codes outside the map.
    /// </summary>
    private static readonly Dictionary<string, string> Iso639_1To2 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "eng", ["es"] = "spa", ["fr"] = "fre", ["de"] = "deu", ["it"] = "ita",
        ["ja"] = "jpn", ["pt"] = "por", ["ru"] = "rus", ["zh"] = "zho", ["ko"] = "kor",
        ["hi"] = "hin", ["sv"] = "swe", ["nl"] = "nld", ["pl"] = "pol", ["da"] = "dan",
        ["no"] = "nor", ["fi"] = "fin"
    };

    internal static bool LanguagesEquivalent(string a, string b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)) return true;
        // Same language across 639-1/639-2 forms not covered by the map
        // ('en' vs 'eng'): one is a prefix of the other.
        return na.StartsWith(nb, StringComparison.OrdinalIgnoreCase)
            || nb.StartsWith(na, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string code)
    {
        var trimmed = code.Trim();
        return trimmed.Length == 2 && Iso639_1To2.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;
    }
}
