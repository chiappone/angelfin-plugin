using MediaBrowser.Model.Entities;

namespace AngelFin.Plugin.Session;

/// <summary>
/// Pure mapping from raw Jellyfin session event data to <see cref="SessionSnapshot"/>.
/// Values are passed as primitives/collections extracted by the adapter so this
/// class stays unit-testable without a live server or item database.
/// </summary>
public static class SessionSnapshotMapper
{
    /// <summary>Audio stream language codes derived from the item's media streams.</summary>
    public static IReadOnlyList<string> AudioLanguages(IEnumerable<MediaStream>? streams) =>
        streams?.Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => s.Language ?? string.Empty)
            .ToArray() ?? Array.Empty<string>();

    /// <summary>
    /// Audio streams with their ABSOLUTE media-stream index. Jellyfin's
    /// <c>PlayState.AudioStreamIndex</c> indexes all streams (video included),
    /// not the filtered audio-only list, so binding must look tracks up by
    /// <see cref="MediaStream.Index"/>.
    /// </summary>
    public static IReadOnlyList<AudioTrack> AudioTracks(IEnumerable<MediaStream>? streams) =>
        streams?.Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => new AudioTrack(s.Index, s.Language ?? string.Empty, s.IsDefault))
            .ToArray() ?? Array.Empty<AudioTrack>();

    public static SessionSnapshot FromEvent(
        SessionEventType eventType,
        string sessionId,
        string? userId,
        Guid itemId,
        string? playSessionId,
        string? mediaSourceId,
        long? positionTicks,
        bool? isPaused,
        int? audioStreamIndex,
        IEnumerable<MediaStream>? mediaStreams,
        DateTimeOffset observedAtUtc,
        bool? playedToCompletion = null,
        IReadOnlyDictionary<string, string>? providerIds = null,
        string? title = null,
        int? productionYear = null,
        long? runtimeTicks = null,
        string? seriesTmdbId = null,
        int? seasonNumber = null,
        int? episodeNumber = null)
    {
        return new SessionSnapshot
        {
            EventType = eventType,
            SessionId = sessionId,
            UserId = userId,
            ItemId = itemId,
            PlaySessionId = playSessionId,
            MediaSourceId = mediaSourceId,
            PositionTicks = positionTicks,
            IsPaused = isPaused,
            AudioStreamIndex = audioStreamIndex,
            AudioLanguages = AudioLanguages(mediaStreams),
            AudioTracks = AudioTracks(mediaStreams),
            TmdbId = providerIds is not null && providerIds.TryGetValue("Tmdb", out var tmdb) ? tmdb : null,
            ImdbId = providerIds is not null && providerIds.TryGetValue("Imdb", out var imdb) ? imdb : null,
            ProviderIds = providerIds,
            Title = title,
            ProductionYear = productionYear,
            RuntimeMs = runtimeTicks is long ticks && ticks > 0 ? ticks / TimeSpan.TicksPerMillisecond : null,
            SeriesTmdbId = seriesTmdbId,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            PlayedToCompletion = playedToCompletion,
            ObservedAtUtc = observedAtUtc
        };
    }
}
