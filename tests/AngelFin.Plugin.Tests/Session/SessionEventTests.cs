using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Playback;
using Microsoft.Extensions.Logging.Abstractions;
using Jellyfin.Data.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.SyncPlay;

namespace AngelFin.Plugin.Tests.Session;

/// <summary>Fake event source for dispatcher tests (no real ISessionManager needed).</summary>
public sealed class FakeSessionEventSource : ISessionEventSource
{
    public event Action<SessionSnapshot>? SnapshotReceived;
    public bool Started { get; private set; }
    public bool Disposed { get; private set; }

    public void Start() => Started = true;

    public void Raise(SessionSnapshot snapshot) => SnapshotReceived?.Invoke(snapshot);

    public void Dispose() => Disposed = true;
}

public class SessionEventDispatcherTests
{
    private static SessionSnapshot Snapshot(
        SessionEventType type,
        long? positionTicks = null,
        bool? isPaused = null) => new()
    {
        EventType = type,
        SessionId = "sess-1",
        UserId = "user-42",
        ItemId = Guid.NewGuid(),
        PlaySessionId = "play-1",
        MediaSourceId = "ms-1",
        PositionTicks = positionTicks,
        IsPaused = isPaused,
        AudioStreamIndex = 1,
        AudioLanguages = new[] { "eng", "jpn" },
        TmdbId = "tmdb-123",
        ImdbId = "tt0000001",
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Start_SubscribesAndStartsSource()
    {
        var source = new FakeSessionEventSource();
        using var dispatcher = new SessionEventDispatcher(
            source, new PlaybackClock(), NullLogger<SessionEventDispatcher>.Instance);

        dispatcher.Start();

        Assert.True(source.Started);
    }

    [Fact]
    public void PlaybackStart_LogsAndAnchorsClock()
    {
        var source = new FakeSessionEventSource();
        var clock = new PlaybackClock();
        var received = new List<SessionSnapshot>();
        using var dispatcher = new SessionEventDispatcher(
            source, clock, NullLogger<SessionEventDispatcher>.Instance);
        dispatcher.SnapshotObserved += received.Add;
        dispatcher.Start();

        var snapshot = Snapshot(SessionEventType.PlaybackStart, positionTicks: 0);
        source.Raise(snapshot);

        Assert.Single(received);
        Assert.Equal(snapshot, received[0]);
        Assert.Equal(PlaybackClockState.Running, clock.State);
    }

    [Fact]
    public void PlaybackProgress_UpdatesClockAnchor()
    {
        var source = new FakeSessionEventSource();
        var clock = new PlaybackClock();
        using var dispatcher = new SessionEventDispatcher(
            source, clock, NullLogger<SessionEventDispatcher>.Instance);
        dispatcher.Start();

        source.Raise(Snapshot(SessionEventType.PlaybackStart, positionTicks: 0));
        source.Raise(Snapshot(SessionEventType.PlaybackProgress, positionTicks: 30 * Ticks.PerSecond));

        Assert.Equal(30 * Ticks.PerSecond, clock.AnchorPositionTicks);
    }

    [Fact]
    public void PausedProgress_PausesClock()
    {
        var source = new FakeSessionEventSource();
        var clock = new PlaybackClock();
        using var dispatcher = new SessionEventDispatcher(
            source, clock, NullLogger<SessionEventDispatcher>.Instance);
        dispatcher.Start();

        source.Raise(Snapshot(SessionEventType.PlaybackStart, positionTicks: 0));
        source.Raise(Snapshot(SessionEventType.PlaybackProgress, positionTicks: 0, isPaused: true));

        Assert.Equal(PlaybackClockState.Paused, clock.State);
    }

    [Fact]
    public void PlaybackStopped_InvalidatesClock()
    {
        var source = new FakeSessionEventSource();
        var clock = new PlaybackClock();
        using var dispatcher = new SessionEventDispatcher(
            source, clock, NullLogger<SessionEventDispatcher>.Instance);
        dispatcher.Start();

        source.Raise(Snapshot(SessionEventType.PlaybackStart, positionTicks: 0));
        source.Raise(Snapshot(SessionEventType.PlaybackStopped, positionTicks: 100 * Ticks.PerSecond));

        Assert.Equal(PlaybackClockState.Invalid, clock.State);
    }

    [Fact]
    public void SnapshotWithoutPosition_DoesNotTouchClock()
    {
        var source = new FakeSessionEventSource();
        var clock = new PlaybackClock();
        using var dispatcher = new SessionEventDispatcher(
            source, clock, NullLogger<SessionEventDispatcher>.Instance);
        dispatcher.Start();

        source.Raise(Snapshot(SessionEventType.PlaybackProgress, positionTicks: null, isPaused: false));

        Assert.Equal(PlaybackClockState.Invalid, clock.State);
        Assert.Null(clock.AnchorPositionTicks);
    }
}

public class SessionSnapshotMapperTests
{
    [Fact]
    public void FromEvent_MapsCoreFields()
    {
        var streams = new[]
        {
            new MediaStream { Type = MediaStreamType.Video },
            new MediaStream { Type = MediaStreamType.Audio, Language = "eng" },
            new MediaStream { Type = MediaStreamType.Audio, Language = "jpn" }
        };
        var providerIds = new Dictionary<string, string>
        {
            ["Tmdb"] = "12345",
            ["Imdb"] = "tt0117731",
            ["Tvdb"] = "irrelevant"
        };
        var observed = DateTimeOffset.UtcNow;

        var snapshot = SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackProgress,
            sessionId: "sess-9",
            userId: "user-1",
            itemId: Guid.NewGuid(),
            playSessionId: "play-9",
            mediaSourceId: "ms-9",
            positionTicks: 42 * Ticks.PerSecond,
            isPaused: false,
            audioStreamIndex: 2,
            mediaStreams: streams,
            observedAtUtc: observed,
            providerIds: providerIds);

        Assert.Equal(SessionEventType.PlaybackProgress, snapshot.EventType);
        Assert.Equal("sess-9", snapshot.SessionId);
        Assert.Equal("user-1", snapshot.UserId);
        Assert.Equal("play-9", snapshot.PlaySessionId);
        Assert.Equal("ms-9", snapshot.MediaSourceId);
        Assert.Equal(42 * Ticks.PerSecond, snapshot.PositionTicks);
        Assert.False(snapshot.IsPaused!.Value);
        Assert.Equal(2, snapshot.AudioStreamIndex);
        Assert.Equal(new[] { "eng", "jpn" }, snapshot.AudioLanguages);
        Assert.Equal("12345", snapshot.TmdbId);
        Assert.Equal("tt0117731", snapshot.ImdbId);
        Assert.Equal(observed, snapshot.ObservedAtUtc);
    }

    [Fact]
    public void FromEvent_Stop_MapsCompletion()
    {
        var snapshot = SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackStopped,
            sessionId: "sess-9",
            userId: null,
            itemId: Guid.NewGuid(),
            playSessionId: null,
            mediaSourceId: null,
            positionTicks: 90 * Ticks.PerSecond,
            isPaused: null,
            audioStreamIndex: null,
            mediaStreams: null,
            observedAtUtc: DateTimeOffset.UtcNow,
            playedToCompletion: true);

        Assert.Equal(SessionEventType.PlaybackStopped, snapshot.EventType);
        Assert.True(snapshot.PlayedToCompletion!.Value);
        Assert.Equal(Array.Empty<string>(), snapshot.AudioLanguages);
        Assert.Null(snapshot.TmdbId);
        Assert.Null(snapshot.ImdbId);
    }

    [Fact]
    public void AudioLanguages_FiltersNonAudioStreams()
    {
        var streams = new[]
        {
            new MediaStream { Type = MediaStreamType.Video },
            new MediaStream { Type = MediaStreamType.Audio, Language = "eng" },
            new MediaStream { Type = MediaStreamType.Subtitle },
            new MediaStream { Type = MediaStreamType.Audio },
            new MediaStream { Type = MediaStreamType.Audio, Language = "fre" }
        };

        Assert.Equal(new[] { "eng", "", "fre" }, SessionSnapshotMapper.AudioLanguages(streams));
        Assert.Equal(Array.Empty<string>(), SessionSnapshotMapper.AudioLanguages(null));
    }

    [Fact]
    public void AudioTracks_KeepsAbsoluteIndexesAndFiltersNonAudio()
    {
        var streams = new[]
        {
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Language = "eng" },
            new MediaStream { Type = MediaStreamType.Audio, Index = 3, Language = "fre" }
        };

        var tracks = SessionSnapshotMapper.AudioTracks(streams);

        Assert.Equal(2, tracks.Count);
        Assert.Equal(new AudioTrack(1, "eng", true), tracks[0]);
        Assert.Equal(new AudioTrack(3, "fre", false), tracks[1]);
        Assert.Equal(Array.Empty<AudioTrack>(), SessionSnapshotMapper.AudioTracks(null));
    }
}

/// <summary>
/// Exercises the production adapter against real Jellyfin SDK types
/// (PlaybackProgressEventArgs / PlaybackStopEventArgs / SessionInfo) with no
/// server required.
/// </summary>
public class JellyfinSessionEventSourceTests
{
    private sealed class RecordingSessionManager : ISessionPlaybackEventProvider
    {
        public event EventHandler<PlaybackProgressEventArgs>? PlaybackStart;
        public event EventHandler<PlaybackProgressEventArgs>? PlaybackProgress;
        public event EventHandler<PlaybackStopEventArgs>? PlaybackStopped;

        public void RaiseStart(PlaybackProgressEventArgs e) => PlaybackStart?.Invoke(this, e);
        public void RaiseProgress(PlaybackProgressEventArgs e) => PlaybackProgress?.Invoke(this, e);
        public void RaiseStop(PlaybackStopEventArgs e) => PlaybackStopped?.Invoke(this, e);
    }

    private static readonly RecordingSessionManager SharedManager = new();

    private static (JellyfinSessionEventSource Source, RecordingSessionManager Manager) Create()
    {
        var manager = new RecordingSessionManager();
        var source = new JellyfinSessionEventSource(
            manager, NullLogger<JellyfinSessionEventSource>.Instance);
        return (source, manager);
    }

    private static SessionInfo SessionWithItem(Guid itemId, string sessionId, string userId)
    {
        var item = new MediaBrowser.Controller.Entities.Movies.Movie();
        item.ProviderIds["Tmdb"] = "tmdb-777";
        item.ProviderIds["Imdb"] = "tt1234567";
        typeof(MediaBrowser.Controller.Entities.BaseItem)
            .GetProperty("Id")!
            .SetValue(item, itemId);

        return new SessionInfo(null!, NullLogger.Instance)
        {
            Id = sessionId,
            UserId = Guid.Parse(userId),
            FullNowPlayingItem = item
        };
    }

    [Fact]
    public void PlaybackStart_EmitsSnapshotWithItemAndProviderData()
    {
        var (source, manager) = Create();
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        var itemId = Guid.NewGuid();
        manager.RaiseStart(new PlaybackProgressEventArgs
        {
            Session = SessionWithItem(itemId, "sess-1", "11111111-1111-1111-1111-111111111111"),
            PlaybackPositionTicks = 0,
            IsPaused = false,
            PlaySessionId = "play-1"
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(SessionEventType.PlaybackStart, snapshot.EventType);
        Assert.Equal("sess-1", snapshot.SessionId);
        Assert.Equal("11111111-1111-1111-1111-111111111111", snapshot.UserId);
        Assert.Equal(itemId, snapshot.ItemId);
        Assert.Equal("play-1", snapshot.PlaySessionId);
        Assert.Equal("tmdb-777", snapshot.TmdbId);
        Assert.Equal("tt1234567", snapshot.ImdbId);
        Assert.Equal(0, snapshot.PositionTicks);
    }

    [Fact]
    public void PlaybackProgress_EmitsProgressSnapshot()
    {
        var (source, manager) = Create();
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        manager.RaiseProgress(new PlaybackProgressEventArgs
        {
            Session = SessionWithItem(Guid.NewGuid(), "sess-1", "11111111-1111-1111-1111-111111111111"),
            PlaybackPositionTicks = 42 * Ticks.PerSecond,
            IsPaused = true
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(SessionEventType.PlaybackProgress, snapshot.EventType);
        Assert.True(snapshot.IsPaused!.Value);
        Assert.Equal(42 * Ticks.PerSecond, snapshot.PositionTicks);
    }

    [Fact]
    public void PlaybackStopped_EmitsStopSnapshotWithCompletion()
    {
        var (source, manager) = Create();
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        manager.RaiseStop(new PlaybackStopEventArgs
        {
            Session = SessionWithItem(Guid.NewGuid(), "sess-1", "11111111-1111-1111-1111-111111111111"),
            PlaybackPositionTicks = 90 * Ticks.PerSecond,
            PlayedToCompletion = true
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(SessionEventType.PlaybackStopped, snapshot.EventType);
        Assert.True(snapshot.PlayedToCompletion!.Value);
    }
}
