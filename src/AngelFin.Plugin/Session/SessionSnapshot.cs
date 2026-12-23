namespace AngelFin.Plugin.Session;

/// <summary>
/// The kind of session event a <see cref="SessionSnapshot"/> was derived from.
/// </summary>
public enum SessionEventType
{
    PlaybackStart,
    PlaybackProgress,
    PlaybackStopped
}

/// <summary>
/// One audio stream of the playing item, carrying the ABSOLUTE Jellyfin media
/// stream index (<c>MediaStream.Index</c>) so a reported
/// <c>PlayState.AudioStreamIndex</c> can be resolved against the real stream
/// rather than a filtered audio-only list position.
/// </summary>
public sealed record AudioTrack(int Index, string Language, bool IsDefault = false);

/// <summary>
/// A normalized, immutable snapshot of a Jellyfin playback session event
/// (PLG-004). Downstream consumers (clock, enforcement engine) receive these
/// instead of touching raw SDK event args.
/// </summary>
public sealed record SessionSnapshot
{
    /// <summary>The event this snapshot was derived from.</summary>
    public required SessionEventType EventType { get; init; }

    /// <summary>Jellyfin session id.</summary>
    public required string SessionId { get; init; }

    /// <summary>Jellyfin user id, when available on the session.</summary>
    public string? UserId { get; init; }

    /// <summary>The playing item's id (Jellyfin internal id).</summary>
    public required Guid ItemId { get; init; }

    /// <summary>Client play session id, when reported.</summary>
    public string? PlaySessionId { get; init; }

    /// <summary>Media source id, when reported.</summary>
    public string? MediaSourceId { get; init; }

    /// <summary>Client-reported playback position in ticks (10,000,000 per second). Null when unknown.</summary>
    public long? PositionTicks { get; init; }

    /// <summary>Whether the client reported itself paused (progress events only, when known).</summary>
    public bool? IsPaused { get; init; }

    /// <summary>The selected audio stream index, when reported.</summary>
    public int? AudioStreamIndex { get; init; }

    /// <summary>Languages of the item's audio streams (in stream order).</summary>
    public IReadOnlyList<string> AudioLanguages { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Audio streams with their absolute media-stream index (PLG-023). Empty on
    /// synthetic/legacy snapshots that carry only <see cref="AudioLanguages"/>;
    /// in that case resolution falls back to positional indexing.
    /// </summary>
    public IReadOnlyList<AudioTrack> AudioTracks { get; init; } = Array.Empty<AudioTrack>();

    /// <summary>The item's TMDB id, when present in ProviderIds.</summary>
    public string? TmdbId { get; init; }

    /// <summary>The item's IMDb id, when present in ProviderIds.</summary>
    public string? ImdbId { get; init; }

    /// <summary>The item's full ProviderIds dictionary (PLG-020), when available.</summary>
    public IReadOnlyDictionary<string, string>? ProviderIds { get; init; }

    /// <summary>The item's title (PLG-020 low-confidence fallback only).</summary>
    public string? Title { get; init; }

    /// <summary>The item's production year (PLG-020 low-confidence fallback only).</summary>
    public int? ProductionYear { get; init; }

    /// <summary>The item's runtime in milliseconds (RunTimeTicks / 10,000), when known.</summary>
    public long? RuntimeMs { get; init; }

    /// <summary>The episode's SERIES TMDB id (from the series provider ids), when the item is an episode.</summary>
    public string? SeriesTmdbId { get; init; }

    /// <summary>Season number of the playing episode (Jellyfin ParentIndexNumber).</summary>
    public int? SeasonNumber { get; init; }

    /// <summary>Episode number of the playing episode (Jellyfin IndexNumber).</summary>
    public int? EpisodeNumber { get; init; }

    /// <summary>Whether playback ran to completion (stop events only).</summary>
    public bool? PlayedToCompletion { get; init; }

    /// <summary>When the server observed the event (UTC).</summary>
    public required DateTimeOffset ObservedAtUtc { get; init; }
}
