using AngelFin.Plugin.Playback;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Session;

/// <summary>
/// Abstraction over Jellyfin's <c>ISessionManager</c> playback events so the
/// rest of the plugin can be unit-tested without a live server (PLG-004).
/// The production implementation (<see cref="JellyfinSessionEventSource"/>) subscribes to
/// <c>PlaybackStart</c>, <c>PlaybackProgress</c> and <c>PlaybackStopped</c>;
/// tests supply a fake source that raises snapshots directly.
/// </summary>
public interface ISessionEventSource : IDisposable
{
    /// <summary>Raised for every playback start / progress / stop event.</summary>
    event Action<SessionSnapshot>? SnapshotReceived;

    /// <summary>Begin listening to session events.</summary>
    void Start();
}

/// <summary>
/// Consumes <see cref="SessionSnapshot"/>s from an <see cref="ISessionEventSource"/>.
/// For PLG-004 this only logs (no actions are taken yet, per the backlog);
/// downstream consumers (PLG-010 clock, enforcement engine) hook in here.
/// </summary>
public sealed class SessionEventDispatcher : IDisposable
{
    private readonly ISessionEventSource _source;
    private readonly ILogger<SessionEventDispatcher> _logger;
    private readonly PlaybackClock _clock;

    public SessionEventDispatcher(
        ISessionEventSource source,
        PlaybackClock clock,
        ILogger<SessionEventDispatcher> logger)
    {
        _source = source;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The shared playback clock, kept reconciled with session reports.</summary>
    public PlaybackClock Clock => _clock;

    /// <summary>Hook for additional downstream consumers of snapshots.</summary>
    public event Action<SessionSnapshot>? SnapshotObserved;

    public void Start()
    {
        _source.SnapshotReceived += OnSnapshot;
        _source.Start();
    }

    private void OnSnapshot(SessionSnapshot snapshot)
    {
        _logger.LogInformation(
            "Session event {EventType}: session={SessionId} user={UserId} item={ItemId} "
            + "playSession={PlaySessionId} positionTicks={PositionTicks} paused={IsPaused} "
            + "audioStream={AudioStreamIndex} audioLanguages=[{AudioLanguages}] "
            + "audioTracks=[{AudioTracks}] "
            + "tmdb={TmdbId} imdb={ImdbId} stopCompleted={PlayedToCompletion}",
            snapshot.EventType,
            snapshot.SessionId,
            snapshot.UserId ?? "<unknown>",
            snapshot.ItemId,
            snapshot.PlaySessionId ?? "<none>",
            snapshot.PositionTicks?.ToString() ?? "<unknown>",
            snapshot.IsPaused?.ToString() ?? "<unknown>",
            snapshot.AudioStreamIndex?.ToString() ?? "<none>",
            string.Join(",", snapshot.AudioLanguages),
            string.Join(",", snapshot.AudioTracks.Select(t => $"{t.Index}:{t.Language}{(t.IsDefault ? "*" : string.Empty)}")),
            snapshot.TmdbId ?? "<none>",
            snapshot.ImdbId ?? "<none>",
            snapshot.PlayedToCompletion?.ToString() ?? "<n/a>");

        switch (snapshot.EventType)
        {
            case SessionEventType.PlaybackStart:
            case SessionEventType.PlaybackProgress:
                if (snapshot.PositionTicks is long ticks)
                {
                    _clock.OnReport(ticks, snapshot.ObservedAtUtc);
                }

                if (snapshot.IsPaused == true)
                {
                    _clock.Pause();
                }

                break;
            case SessionEventType.PlaybackStopped:
                _clock.Invalidate();
                break;
        }

        SnapshotObserved?.Invoke(snapshot);
    }

    public void Dispose()
    {
        _source.SnapshotReceived -= OnSnapshot;
        _source.Dispose();
    }
}
