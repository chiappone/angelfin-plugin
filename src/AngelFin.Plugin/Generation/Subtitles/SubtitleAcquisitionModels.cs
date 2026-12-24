namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>One subtitle stream on a Jellyfin media item (subset of MediaStream).</summary>
public sealed record SubtitleMediaStream(
    int Index,
    string? Language,
    string? Title,
    bool IsTextSubtitleStream,
    string? DeliveryUrl,
    bool IsForced = false,
    bool IsHearingImpaired = false);

/// <summary>Where an acquired subtitle text came from.</summary>
public enum SubtitleAcquisitionSource
{
    None,
    Embedded,
    Subtitlecat
}

/// <summary>
/// Result of one embedded (Jellyfin) track extraction attempt. Carries the
/// track metadata needed to describe the chosen track truthfully and to apply
/// the shared quality gate before accepting it.
/// </summary>
public sealed record EmbeddedSubtitleExtraction(
    string Text,
    int? TrackIndex,
    string? Language = null,
    string? Title = null,
    bool IsForced = false);

/// <summary>
/// Evidence block contract for one subtitle acquisition (mirrored on movie
/// documents at <c>meta.analysis.subtitles</c> and on schema-v3 episode blocks
/// at <c>episodes[i].analysis.subtitles</c>). Field names are a cross-repo
/// contract with the Community registry — do not rename.
/// </summary>
public sealed record SubtitleAnalysis(
    string Source,
    string? Language,
    int CueCount,
    int DialogueWordCount,
    long FirstCueMs,
    long LastCueMs,
    double? RuntimeRatio,
    bool ChecksPassed);

/// <summary>Input for <see cref="ISubtitleAcquisitionService"/>.</summary>
public sealed record SubtitleAcquisitionRequest(
    string Title,
    string PreferredLanguage = "english",
    int? Year = null,
    string? ItemId = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    long? RuntimeMs = null);

/// <summary>Outcome of subtitle acquisition: text plus provenance, or <see cref="SubtitleAcquisitionSource.None"/>.</summary>
public sealed record SubtitleAcquisitionResult(
    string? SubtitleText,
    SubtitleAcquisitionSource Source,
    int? EmbeddedTrackIndex = null,
    string? SubtitlecatDetailUrl = null,
    SubtitleAnalysis? Analysis = null,
    IReadOnlyList<string>? Rejections = null)
{
    public static readonly SubtitleAcquisitionResult Empty = new(null, SubtitleAcquisitionSource.None);

    public bool HasText => !string.IsNullOrWhiteSpace(SubtitleText);
}

/// <summary>Options for subtitle acquisition (spec §6.3).</summary>
public sealed class SubtitleAcquisitionOptions
{
    /// <summary>
    /// Short timeout for embedded-SRT extraction. Jellyfin subtitle extraction can hang on
    /// large files; on timeout the acquisition falls back to subtitlecat immediately.
    /// 15s (live validation 2026-12-11): a cold ASS→SRT conversion on a feature-length
    /// movie exceeds 5s — the warm-cache retry succeeded only after the fallback burned
    /// its subtitlecat attempts.
    /// </summary>
    public TimeSpan EmbeddedExtractionTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Timeout for each subtitlecat HTTP request (search / detail / download).</summary>
    public TimeSpan SubtitlecatRequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Timeout for the subtitlecat .srt download specifically.</summary>
    public TimeSpan SubtitlecatDownloadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum subtitlecat search results tried before giving up (legacy: 3; widened to 5 on
    /// 2026-12-14 — wrong-title junk crowds the top of fuzzy search results; widened to 10
    /// because a single detail page can now try several language candidates and genuine
    /// originals often sit below ad-stub/machine-translation entries).
    /// </summary>
    public int MaxSubtitlecatResults { get; init; } = 10;

    /// <summary>Enable the subtitlecat fallback (plugin preference, §6.4).</summary>
    public bool SubtitleFallbackEnabled { get; init; } = true;
}

/// <summary>Acquires subtitle text for a work: embedded extraction with short timeout, then subtitlecat fallback.</summary>
public interface ISubtitleAcquisitionService
{
    Task<SubtitleAcquisitionResult> AcquireAsync(SubtitleAcquisitionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Single-track legacy embedded extraction contract (kept for existing fakes and
/// callers). Implement <see cref="IMultiTrackEmbeddedSubtitleProvider"/> to expose
/// every eligible track so acquisition can try the next candidate when one fails
/// the shared quality gate.
/// </summary>
public interface IEmbeddedSubtitleProvider
{
    Task<EmbeddedSubtitleExtraction?> ExtractAsync(
        string title, CancellationToken cancellationToken = default, string? itemId = null);
}

/// <summary>
/// Multi-track embedded extraction: yields eligible text tracks in preference
/// order (full English SDH/CC, then full English), never forced or
/// signs-and-songs tracks, lazily so the caller's extraction timeout covers the
/// whole walk and a failing candidate falls through to the next.
/// </summary>
public interface IMultiTrackEmbeddedSubtitleProvider : IEmbeddedSubtitleProvider
{
    IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
        string title,
        string preferredLanguage,
        CancellationToken cancellationToken = default,
        string? itemId = null);
}
