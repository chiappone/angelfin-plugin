using AngelFin.Plugin.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Session;

/// <summary>
/// Production <see cref="ISessionEventSource"/> backed by Jellyfin's
/// <c>ISessionManager</c> playback events (PLG-004). Subscribes to
/// PlaybackStart / PlaybackProgress / PlaybackStopped and emits normalized
/// <see cref="SessionSnapshot"/>s enriched with item provider ids and audio
/// stream languages from the session's full now-playing item.
/// </summary>
public sealed class JellyfinSessionEventSource : ISessionEventSource
{
    private readonly ISessionPlaybackEventProvider _events;
    private readonly ILogger<JellyfinSessionEventSource> _logger;
    private readonly ILibraryManager? _libraryManager;

    public JellyfinSessionEventSource(
        ISessionPlaybackEventProvider events,
        ILogger<JellyfinSessionEventSource> logger,
        ILibraryManager? libraryManager = null)
    {
        _events = events;
        _logger = logger;
        _libraryManager = libraryManager;
    }

    public event Action<SessionSnapshot>? SnapshotReceived;

    public void Start()
    {
        _events.PlaybackStart += OnPlaybackStart;
        _events.PlaybackProgress += OnPlaybackProgress;
        _events.PlaybackStopped += OnPlaybackStopped;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) =>
        Emit(SessionEventType.PlaybackStart, e, playedToCompletion: null);

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) =>
        Emit(SessionEventType.PlaybackProgress, e, playedToCompletion: null);

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
        Emit(SessionEventType.PlaybackStopped, e, e.PlayedToCompletion);

    private void Emit(SessionEventType type, PlaybackProgressEventArgs e, bool? playedToCompletion)
    {
        var session = e.Session;
        var item = session?.FullNowPlayingItem;

        int? seasonNumber = null;
        int? episodeNumber = null;
        string? seriesTmdbId = null;
        if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
        {
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;
            seriesTmdbId = TryGetSeriesTmdbId(episode);
        }

        var snapshot = SessionSnapshotMapper.FromEvent(
            type,
            sessionId: session?.Id ?? string.Empty,
            userId: session?.UserId.ToString(),
            itemId: item?.Id ?? Guid.Empty,
            playSessionId: e.PlaySessionId,
            mediaSourceId: e.MediaSourceId,
            positionTicks: e.PlaybackPositionTicks,
            isPaused: e.IsPaused,
            audioStreamIndex: session?.PlayState?.AudioStreamIndex,
            mediaStreams: TryGetMediaStreams(item),
            observedAtUtc: DateTimeOffset.UtcNow,
            playedToCompletion: playedToCompletion,
            providerIds: item?.ProviderIds,
            title: item?.Name,
            productionYear: item?.ProductionYear,
            runtimeTicks: item?.RunTimeTicks,
            seriesTmdbId: seriesTmdbId,
            seasonNumber: seasonNumber,
            episodeNumber: episodeNumber);

        SnapshotReceived?.Invoke(snapshot);
    }

    /// <summary>
    /// Series TMDB id for an episode. Jellyfin 12.4 exposes no
    /// <c>Episode.SeriesProviderIds</c> (that lives on
    /// <see cref="EpisodeInfo"/>), so the series provider ids are read from the
    /// series item via <c>episode.SeriesId</c> + <see cref="ILibraryManager"/>,
    /// with lookup-info / <c>Episode.Series</c> fallbacks. Never throws — a
    /// missing series leaves the id null (series matching then reports incompatible).
    /// </summary>
    private string? TryGetSeriesTmdbId(Episode episode)
    {
        try
        {
            var seriesId = episode.SeriesId;
            if (seriesId != Guid.Empty && _libraryManager is not null)
            {
                var series = _libraryManager.GetItemById(seriesId);
                if (TryGetTmdb(series?.ProviderIds, out var tmdb))
                {
                    return tmdb;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve series provider ids for episode {ItemId}", episode.Id);
        }

        try
        {
            if (episode.GetLookupInfo() is EpisodeInfo info
                && TryGetTmdb(info.SeriesProviderIds, out var tmdb))
            {
                return tmdb;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve episode lookup info for episode {ItemId}", episode.Id);
        }

        try
        {
            if (TryGetTmdb(episode.Series?.ProviderIds, out var tmdb))
            {
                return tmdb;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve series item for episode {ItemId}", episode.Id);
        }

        return null;
    }

    private static bool TryGetTmdb(IEnumerable<KeyValuePair<string, string>>? ids, out string? tmdb)
    {
        if (ids is not null)
        {
            foreach (var pair in ids)
            {
                if (string.Equals(pair.Key, "Tmdb", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    tmdb = pair.Value;
                    return true;
                }
            }
        }

        tmdb = null;
        return false;
    }

    private IReadOnlyList<MediaStream>? TryGetMediaStreams(MediaBrowser.Controller.Entities.BaseItem? item)
    {
        if (item is null)
        {
            return null;
        }

        try
        {
            return item.GetMediaStreams();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve media streams for item {ItemId}", item.Id);
            return null;
        }
    }

    public void Dispose()
    {
        _events.PlaybackStart -= OnPlaybackStart;
        _events.PlaybackProgress -= OnPlaybackProgress;
        _events.PlaybackStopped -= OnPlaybackStopped;
    }
}
