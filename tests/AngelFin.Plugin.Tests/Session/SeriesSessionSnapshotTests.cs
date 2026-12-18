using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AngelFin.Plugin.Session;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Session;

/// <summary>
/// Series-related snapshot fields (series filters contract §2.1–§2.3): mapper
/// trailing params + event source populating series TMDB id and episode
/// coordinates for Episodes while leaving movies unchanged.
/// </summary>
public class SeriesSessionSnapshotTests
{
    private static void SetProperty(object target, string name, object? value)
    {
        var type = target.GetType();
        while (type is not null)
        {
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop is not null)
            {
                prop.SetValue(target, value);
                return;
            }

            type = type.BaseType;
        }

        throw new InvalidOperationException($"Property {name} not found on {target.GetType().Name}");
    }

    // ---- mapper ----

    [Fact]
    public void FromEvent_MapsSeriesFields_WhenProvided()
    {
        var snapshot = SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackProgress,
            sessionId: "sess-ep",
            userId: "user-1",
            itemId: Guid.NewGuid(),
            playSessionId: "play-1",
            mediaSourceId: "ms-1",
            positionTicks: 1000,
            isPaused: false,
            audioStreamIndex: 0,
            mediaStreams: null,
            observedAtUtc: DateTimeOffset.UtcNow,
            providerIds: new Dictionary<string, string> { ["Tmdb"] = "62085" },
            seriesTmdbId: "1396",
            seasonNumber: 1,
            episodeNumber: 2);

        Assert.Equal("1396", snapshot.SeriesTmdbId);
        Assert.Equal(1, snapshot.SeasonNumber);
        Assert.Equal(2, snapshot.EpisodeNumber);
        Assert.Equal("62085", snapshot.TmdbId); // item's own provider id stays separate
    }

    [Fact]
    public void FromEvent_DefaultsSeriesFieldsToNull()
    {
        var snapshot = SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackStart,
            sessionId: "sess-movie",
            userId: null,
            itemId: Guid.NewGuid(),
            playSessionId: null,
            mediaSourceId: null,
            positionTicks: 0,
            isPaused: null,
            audioStreamIndex: null,
            mediaStreams: null,
            observedAtUtc: DateTimeOffset.UtcNow,
            providerIds: new Dictionary<string, string> { ["Tmdb"] = "12345" });

        Assert.Null(snapshot.SeriesTmdbId);
        Assert.Null(snapshot.SeasonNumber);
        Assert.Null(snapshot.EpisodeNumber);
        Assert.Equal("12345", snapshot.TmdbId);
    }

    // ---- event source ----

    private sealed class RecordingSessionManager : ISessionPlaybackEventProvider
    {
        public event EventHandler<PlaybackProgressEventArgs>? PlaybackStart;
        public event EventHandler<PlaybackProgressEventArgs>? PlaybackProgress;
        public event EventHandler<PlaybackStopEventArgs>? PlaybackStopped;

        public void RaiseStart(PlaybackProgressEventArgs e) => PlaybackStart?.Invoke(this, e);
        public void RaiseProgress(PlaybackProgressEventArgs e) => PlaybackProgress?.Invoke(this, e);
        public void RaiseStop(PlaybackStopEventArgs e) => PlaybackStopped?.Invoke(this, e);
    }

    /// <summary>DispatchProxy-backed ILibraryManager fake (only GetItemById is used).</summary>
    public class FakeLibraryManagerProxy : DispatchProxy
    {
        public Dictionary<Guid, BaseItem> Items { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (targetMethod.Name == "GetItemById" && args is { Length: > 0 } && args[0] is Guid id)
            {
                return Items.TryGetValue(id, out var item) ? item : null;
            }

            if (targetMethod.ReturnType == typeof(void))
            {
                return null;
            }

            return targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private static (ILibraryManager Proxy, FakeLibraryManagerProxy Handler) CreateLibraryManager()
    {
        var proxy = DispatchProxy.Create<ILibraryManager, FakeLibraryManagerProxy>();
        var handler = (FakeLibraryManagerProxy)(object)proxy;
        return (proxy, handler);
    }

    private static Episode CreateEpisode(Guid episodeId, Guid seriesId, int season, int episodeNumber, string? ownTmdbId = "62085")
    {
        var episode = new Episode();
        SetProperty(episode, "Id", episodeId);
        SetProperty(episode, "SeriesId", seriesId);
        SetProperty(episode, "ParentIndexNumber", season);
        SetProperty(episode, "IndexNumber", episodeNumber);
        SetProperty(episode, "Name", "Pilot");
        SetProperty(episode, "RunTimeTicks", 3_480_000L * TimeSpan.TicksPerMillisecond);
        if (ownTmdbId is not null)
        {
            episode.ProviderIds["Tmdb"] = ownTmdbId;
        }

        return episode;
    }

    private static Series CreateSeries(Guid seriesId, string tmdbId)
    {
        var series = new Series();
        SetProperty(series, "Id", seriesId);
        series.ProviderIds["Tmdb"] = tmdbId;
        return series;
    }

    private static SessionInfo SessionWithItem(BaseItem item, string sessionId) => new(null!, NullLogger.Instance)
    {
        Id = sessionId,
        UserId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        FullNowPlayingItem = item
    };

    private static (JellyfinSessionEventSource Source, RecordingSessionManager Manager) CreateSource(ILibraryManager? libraryManager = null)
    {
        var manager = new RecordingSessionManager();
        var source = new JellyfinSessionEventSource(
            manager,
            NullLogger<JellyfinSessionEventSource>.Instance,
            libraryManager);
        return (source, manager);
    }

    [Fact]
    public void EpisodeEvent_PopulatesSeriesTmdbIdAndCoordinates_ViaLibraryManager()
    {
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = CreateSeries(seriesId, "1396");
        var episode = CreateEpisode(episodeId, seriesId, season: 1, episodeNumber: 2);

        var (proxy, handler) = CreateLibraryManager();
        handler.Items[seriesId] = series;

        var (source, manager) = CreateSource(proxy);
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        manager.RaiseStart(new PlaybackProgressEventArgs
        {
            Session = SessionWithItem(episode, "sess-ep"),
            PlaybackPositionTicks = 0,
            IsPaused = false,
            PlaySessionId = "play-1"
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Equal("1396", snapshot.SeriesTmdbId);
        Assert.Equal(1, snapshot.SeasonNumber);
        Assert.Equal(2, snapshot.EpisodeNumber);
        Assert.Equal("62085", snapshot.TmdbId); // episode's own TMDB id, not the series id
        Assert.Equal("Pilot", snapshot.Title);
        Assert.Equal(3_480_000, snapshot.RuntimeMs);
    }

    [Fact]
    public void EpisodeEvent_WithoutLibraryManager_PopulatesCoordinates_AndLeavesSeriesIdNull()
    {
        var episodeId = Guid.NewGuid();
        var episode = CreateEpisode(episodeId, Guid.NewGuid(), season: 2, episodeNumber: 5);

        var (source, manager) = CreateSource();
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        manager.RaiseStart(new PlaybackProgressEventArgs
        {
            Session = SessionWithItem(episode, "sess-ep"),
            PlaybackPositionTicks = 0,
            IsPaused = false
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Null(snapshot.SeriesTmdbId);
        Assert.Equal(2, snapshot.SeasonNumber);
        Assert.Equal(5, snapshot.EpisodeNumber);
    }

    [Fact]
    public void MovieEvent_LeavesSeriesFieldsNull()
    {
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie();
        movie.ProviderIds["Tmdb"] = "12345";
        SetProperty(movie, "Id", Guid.NewGuid());
        SetProperty(movie, "Name", "Test Movie");

        var (source, manager) = CreateSource();
        var snapshots = new List<SessionSnapshot>();
        source.SnapshotReceived += snapshots.Add;
        source.Start();

        manager.RaiseStart(new PlaybackProgressEventArgs
        {
            Session = SessionWithItem(movie, "sess-movie"),
            PlaybackPositionTicks = 0,
            IsPaused = false
        });

        var snapshot = Assert.Single(snapshots);
        Assert.Null(snapshot.SeriesTmdbId);
        Assert.Null(snapshot.SeasonNumber);
        Assert.Null(snapshot.EpisodeNumber);
        Assert.Equal("12345", snapshot.TmdbId);
    }
}
