using AngelFin.Plugin.Playback;
using MediaBrowser.Controller.Library;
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

    public JellyfinSessionEventSource(
        ISessionPlaybackEventProvider events,
        ILogger<JellyfinSessionEventSource> logger)
    {
        _events = events;
        _logger = logger;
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
            runtimeTicks: item?.RunTimeTicks);

        SnapshotReceived?.Invoke(snapshot);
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
