using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;

namespace AngelFin.Plugin.Session;

/// <summary>
/// Minimal view of Jellyfin's <c>ISessionManager</c> playback events. The real
/// ISessionManager has hundreds of members; depending on only these three
/// events keeps the adapter unit-testable with a tiny fake.
/// </summary>
public interface ISessionPlaybackEventProvider
{
    event EventHandler<PlaybackProgressEventArgs>? PlaybackStart;
    event EventHandler<PlaybackProgressEventArgs>? PlaybackProgress;
    event EventHandler<PlaybackStopEventArgs>? PlaybackStopped;
}

/// <summary>Production adapter over Jellyfin's ISessionManager playback events.</summary>
public sealed class JellyfinSessionPlaybackEvents : ISessionPlaybackEventProvider
{
    private readonly ISessionManager _sessionManager;

    public JellyfinSessionPlaybackEvents(ISessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    public event EventHandler<PlaybackProgressEventArgs>? PlaybackStart
    {
        add => _sessionManager.PlaybackStart += value;
        remove => _sessionManager.PlaybackStart -= value;
    }

    public event EventHandler<PlaybackProgressEventArgs>? PlaybackProgress
    {
        add => _sessionManager.PlaybackProgress += value;
        remove => _sessionManager.PlaybackProgress -= value;
    }

    public event EventHandler<PlaybackStopEventArgs>? PlaybackStopped
    {
        add => _sessionManager.PlaybackStopped += value;
        remove => _sessionManager.PlaybackStopped -= value;
    }
}
