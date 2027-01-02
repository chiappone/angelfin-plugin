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
    /// unknown: no track index reported (and no unambiguous default track),
    /// the index is out of range / matches no audio stream, or the stream
    /// list carries no languages.
    /// </summary>
    /// <remarks>
    /// Jellyfin's <c>PlayState.AudioStreamIndex</c> is the ABSOLUTE media-stream
    /// index (a video stream is typically index 0, so the first audio track is
    /// index 1). When the snapshot carries <see cref="SessionSnapshot.AudioTracks"/>
    /// the selected track is resolved by its real <see cref="AudioTrack.Index"/>;
    /// snapshots without track metadata fall back to positional indexing of
    /// <see cref="SessionSnapshot.AudioLanguages"/> (legacy/synthetic shape).
    /// </remarks>
    public static string? ActiveLanguageOf(SessionSnapshot snapshot)
    {
        if (snapshot.AudioTracks.Count > 0)
        {
            return ResolveFromTracks(snapshot.AudioTracks, snapshot.AudioStreamIndex);
        }

        if (snapshot.AudioStreamIndex is not int index)
        {
            return null;
        }

        var languages = snapshot.AudioLanguages;
        if (languages.Count == 0 || index < 0 || index >= languages.Count)
        {
            return null;
        }

        return NormalizeLanguage(languages[index]);
    }

    private static string? ResolveFromTracks(
        IReadOnlyList<AudioTrack> tracks,
        int? audioStreamIndex)
    {
        if (audioStreamIndex is int index)
        {
            foreach (var track in tracks)
            {
                if (track.Index == index)
                {
                    return NormalizeLanguage(track.Language);
                }
            }

            // Reported index matches no audio stream (e.g. missing/external
            // stream) — unknown, never fall back to a positional guess.
            return null;
        }

        // No index reported: a single audio track is unambiguous. With multiple
        // tracks, use the default only when exactly one track is flagged default.
        if (tracks.Count == 1)
        {
            return NormalizeLanguage(tracks[0].Language);
        }

        AudioTrack? defaultTrack = null;
        foreach (var track in tracks)
        {
            if (!track.IsDefault)
            {
                continue;
            }

            if (defaultTrack is not null)
            {
                return null; // ambiguous: more than one default track
            }

            defaultTrack = track;
        }

        return defaultTrack is null ? null : NormalizeLanguage(defaultTrack.Language);
    }

    private static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Trim();

    /// <summary>
    /// True when a language code is absent, blank, <c>"und"</c>, or <c>"unknown"</c>
    /// (case-insensitive).
    /// </summary>
    public static bool IsUnknownLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return true;
        }

        var trimmed = code.Trim();
        return trimmed.Equals("und", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evaluate the binding for a snapshot against a filter edition's
    /// declared audioLanguage (may be null when the edition declares none —
    /// in that case a known active language still binds ok: there is nothing
    /// to mismatch, and mutes follow whatever track plays).
    /// When <paramref name="allowUnknownLanguageFallback"/> is true and the
    /// active track's language is unknown/und/blank, returns <see cref="AudioBindingStatus.Ok"/>
    /// so language mutes still enforce. A known language mismatch still degrades.
    /// </summary>
    public BindingDecision Evaluate(
        SessionSnapshot snapshot,
        string? filterAudioLanguage,
        bool allowUnknownLanguageFallback = false)
    {
        var active = ActiveLanguageOf(snapshot);

        if (active is null || IsUnknownLanguage(active))
        {
            if (allowUnknownLanguageFallback)
            {
                return BindingDecision.Ok(active, filterAudioLanguage);
            }

            return BindingDecision.Degrade(
                active is null
                    ? "active audio track language unknown — language mutes degrade to report-only"
                    : $"active audio track language '{active}' unknown — language mutes degrade to report-only",
                active,
                filterAudioLanguage);
        }

        if (string.IsNullOrWhiteSpace(filterAudioLanguage))
        {
            return BindingDecision.Ok(active, filterAudioLanguage);
        }

        if (!LanguagesEquivalent(active, filterAudioLanguage))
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
    /// ISO 639-1 codes and ISO 639-2/T terminology codes → a common canonical
    /// code (ISO 639-2/T). Jellyfin reports track languages as ISO 639-2
    /// ('eng') while filter documents from the deploy route carry ISO 639-1
    /// ('en'); an exact-string compare degraded every language mute.
    /// </summary>
    private static readonly Dictionary<string, string> Iso639Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // ISO 639-1 → ISO 639-2/T
        ["af"] = "afr", ["am"] = "amh", ["ar"] = "ara", ["az"] = "aze", ["be"] = "bel",
        ["bg"] = "bul", ["bn"] = "ben", ["bo"] = "bod", ["bs"] = "bos", ["ca"] = "cat",
        ["cs"] = "ces", ["cy"] = "cym", ["da"] = "dan", ["de"] = "deu", ["el"] = "ell",
        ["en"] = "eng", ["eo"] = "epo", ["es"] = "spa", ["et"] = "est", ["eu"] = "eus",
        ["fa"] = "fas", ["fi"] = "fin", ["fil"] = "fil", ["fr"] = "fra", ["ga"] = "gle",
        ["gl"] = "glg", ["gu"] = "guj", ["he"] = "heb", ["hi"] = "hin", ["hr"] = "hrv",
        ["hu"] = "hun", ["hy"] = "hye", ["id"] = "ind", ["is"] = "isl", ["it"] = "ita",
        ["iw"] = "heb", ["ja"] = "jpn", ["ka"] = "kat", ["kk"] = "kaz", ["km"] = "khm",
        ["kn"] = "kan", ["ko"] = "kor", ["la"] = "lat", ["lo"] = "lao", ["lt"] = "lit",
        ["lv"] = "lav", ["mi"] = "mri", ["mk"] = "mkd", ["ml"] = "mal", ["mn"] = "mon",
        ["mr"] = "mar", ["ms"] = "msa", ["mt"] = "mlt", ["my"] = "mya", ["nb"] = "nob",
        ["ne"] = "nep", ["nl"] = "nld", ["no"] = "nor", ["pa"] = "pan", ["pl"] = "pol",
        ["pt"] = "por", ["ro"] = "ron", ["ru"] = "rus", ["si"] = "sin", ["sk"] = "slk",
        ["sl"] = "slv", ["sq"] = "sqi", ["sr"] = "srp", ["sv"] = "swe", ["sw"] = "swa",
        ["ta"] = "tam", ["te"] = "tel", ["th"] = "tha", ["tl"] = "tgl", ["tr"] = "tur",
        ["uk"] = "ukr", ["ur"] = "urd", ["uz"] = "uzb", ["vi"] = "vie", ["zh"] = "zho",
        ["zu"] = "zul",

        // ISO 639-2/B (bibliographic) and legacy codes → ISO 639-2/T
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya",
        ["chi"] = "zho", ["cze"] = "ces", ["dut"] = "nld", ["fre"] = "fra",
        ["geo"] = "kat", ["ger"] = "deu", ["gre"] = "ell", ["ice"] = "isl",
        ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa", ["per"] = "fas",
        ["rum"] = "ron", ["scc"] = "srp", ["scr"] = "hrv", ["slo"] = "slk",
        ["tib"] = "bod", ["wel"] = "cym"
    };

    /// <summary>
    /// True when two language codes denote the same spoken language across ISO
    /// 639-1 and ISO 639-2 B/T forms. Trims and ignores case; null, blank,
    /// 'und' and 'unknown' never bind (unknown-track degrade path unchanged).
    /// </summary>
    public static bool LanguagesEquivalent(string? a, string? b)
    {
        var na = Canonicalize(a);
        var nb = Canonicalize(b);
        return na is not null
            && nb is not null
            && string.Equals(na, nb, StringComparison.Ordinal);
    }

    private static string? Canonicalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var trimmed = code.Trim();
        if (trimmed.Equals("und", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Iso639Aliases.TryGetValue(trimmed, out var canonical)
            ? canonical
            : trimmed.ToLowerInvariant();
    }
}
