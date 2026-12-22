using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Filters.Jcf;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Execution;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// End-to-end coordinator resolution for per-item JCF sidecars: sidecar when no
/// JSON filter confirms, JSON confirmed filter precedence, and v3 episode sidecar.
/// </summary>
public sealed class JcfSidecarCoordinatorTests : IDisposable
{
    private const long MovieRuntimeMs = 3_600_000;
    private const long EpisodeRuntimeMs = 2_880_000;
    private static readonly Guid ItemId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private static readonly FilterPreferences TestPrefs = new()
    {
        MuteLeadMs = 1500,
        MuteTailMs = 200,
        SkipLeadMs = 800,
        SkipLandingMs = 500,
        ClusterSkipGapMs = 60_000
    };

    private const string MovieSidecar = """
        WEBVTT JCF

        NOTE
        TITLE Sidecar Movie
        YEAR 2000
        IMDB tt0172495
        SOURCE https://example.test/sidecar

        00:00:10.000 --> 00:00:12.000
        category: Language.GeneralProfanity
        channel: audio
        action: mute
        description: bad word
        """;

    private const string EpisodeSidecar = """
        WEBVTT JCF

        NOTE
        TITLE Stranger Things - S01E01
        YEAR 2016
        IMDB tt4574334
        SOURCE local-test

        00:00:10.000 --> 00:00:12.000
        category: Language.GeneralProfanity
        channel: audio
        action: mute
        description: bad word
        """;

    private const string JsonFilter = """
        {
          "schemaVersion": 1,
          "filterId": "json-filter",
          "work": { "tmdbId": 98, "title": "JSON Movie", "year": 2000, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 3600000 },
          "entries": [
            { "startMs": 100000, "endMs": 102000, "recommendedAction": "mute", "category": "language", "severity": 3 }
          ]
        }
        """;

    private readonly string _rootDir;
    private readonly string _filterDir;
    private readonly string _bindingDir;
    private readonly string _mediaDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private readonly SessionClaimRegistry _claims = new();
    private long _lastProgressMs;

    public JcfSidecarCoordinatorTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "angelfin-jcf-coord-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_rootDir, "filters");
        _bindingDir = Path.Combine(_rootDir, "bindings");
        _mediaDir = Path.Combine(_rootDir, "media");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_mediaDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_rootDir, recursive: true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    private FilterLoader CreateFilterLoader() =>
        new(NullLogger<FilterLoader>.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });

    private SessionSnapshot MovieSnapshot(SessionEventType type, long? positionTicks = null) => new()
    {
        EventType = type,
        SessionId = "sess-1",
        ItemId = ItemId,
        PositionTicks = positionTicks,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = "98",
        ImdbId = "tt0172495",
        Title = "Sidecar Movie",
        ProductionYear = 2000,
        RuntimeMs = MovieRuntimeMs,
        ObservedAtUtc = _time.UtcNow
    };

    private SessionSnapshot EpisodeSnapshot(SessionEventType type, long? positionTicks = null) => new()
    {
        EventType = type,
        SessionId = "series-sess-1",
        ItemId = ItemId,
        PositionTicks = positionTicks,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = "62085",
        ImdbId = "tt4574334",
        SeriesTmdbId = "66732",
        SeasonNumber = 1,
        EpisodeNumber = 1,
        Title = "Chapter One",
        ProductionYear = 2016,
        RuntimeMs = EpisodeRuntimeMs,
        ObservedAtUtc = _time.UtcNow
    };

    private void ProgressMovie(long positionMs)
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(MovieSnapshot(SessionEventType.PlaybackProgress, positionMs * 10_000));
    }

    private void ProgressEpisode(long positionMs)
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(EpisodeSnapshot(SessionEventType.PlaybackProgress, positionMs * 10_000));
    }

    [Fact]
    public void MovieSidecar_WithNoJsonFilter_ResolvesConfirmsAndEnforces()
    {
        var mediaPath = Path.Combine(_mediaDir, "movie.mkv");
        File.WriteAllText(mediaPath, "media");
        var sidecarPath = Path.Combine(_mediaDir, "movie.jcf");
        File.WriteAllText(sidecarPath, MovieSidecar);

        var loader = CreateFilterLoader();
        var resolver = new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance);
        var logger = new CapturingCoordinatorLogger();
        using var coordinator = new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs, logger, _time,
            new JsonBindingStore(_bindingDir), _claims,
            jcfSidecarProvider: resolver);

        var snapshot = MovieSnapshot(SessionEventType.PlaybackStart, 0);

        // Matching level: snapshot TMDB id + runtime + sidecar yields Confirmed.
        var resolved = resolver.Resolve(snapshot);
        Assert.NotNull(resolved);
        var decision = EditionMatchService.Decide(snapshot, resolved!.Document);
        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);

        coordinator.Start();
        _source.Raise(snapshot);

        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
        Assert.True(_claims.IsClaimed("sess-1"));
        Assert.Contains(logger.Messages, message =>
            message.Contains("JCF sidecar filter matched", StringComparison.Ordinal)
            && message.Contains(resolved.Document.FilterId, StringComparison.Ordinal)
            && message.Contains(sidecarPath, StringComparison.Ordinal)
            && message.Contains("1 entries", StringComparison.Ordinal));

        ProgressMovie(8600); // inside mute lead window (10000 - 1500)
        Assert.Single(_adapter.Mutes);
    }

    [Fact]
    public void JsonConfirmedFilter_WinsOverSidecar()
    {
        File.WriteAllText(Path.Combine(_filterDir, "json-filter.json"), JsonFilter);
        var mediaPath = Path.Combine(_mediaDir, "movie.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_mediaDir, "movie.jcf"), MovieSidecar);

        var loader = CreateFilterLoader();
        var counting = new CountingSidecarProvider(
            new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance));
        using var coordinator = new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(_bindingDir), _claims,
            jcfSidecarProvider: counting);

        var snapshot = MovieSnapshot(SessionEventType.PlaybackStart, 0);
        coordinator.Start();
        _source.Raise(snapshot);

        // JSON confirmed match returned before the sidecar provider was consulted.
        Assert.Equal(0, counting.Calls);
        var binding = new JsonBindingStore(_bindingDir).Get(ItemId, string.Empty);
        Assert.NotNull(binding);
        Assert.Equal("json-filter", binding!.FilterId);
        Assert.Equal(MatchOutcome.Confirmed, binding.MatchOutcome);

        // JSON mute interval is 100s–102s; the sidecar's 10s–12s mute must not fire.
        ProgressMovie(8600);
        Assert.Empty(_adapter.Mutes);
        ProgressMovie(98_600);
        Assert.Single(_adapter.Mutes);
    }

    [Fact]
    public void EpisodeSidecar_ResolvesV3Document_ConfirmsAndEnforces()
    {
        var mediaPath = Path.Combine(_mediaDir, "episode.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_mediaDir, "episode.jcf"), EpisodeSidecar);

        var loader = CreateFilterLoader();
        var resolver = new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance);
        using var coordinator = new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(_bindingDir), _claims,
            jcfSidecarProvider: resolver);

        var snapshot = EpisodeSnapshot(SessionEventType.PlaybackStart, 0);
        var resolved = resolver.Resolve(snapshot);
        Assert.NotNull(resolved);
        var doc = resolved!.Document;
        Assert.Equal(3, doc.SchemaVersion);
        Assert.Single(doc.Episodes!);
        var decision = EditionMatchService.Decide(snapshot, doc);
        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.NotNull(decision.Episode);

        coordinator.Start();
        _source.Raise(snapshot);

        Assert.Equal(new[] { "series-sess-1" }, coordinator.ActiveSessions);
        ProgressEpisode(8600);
        Assert.Single(_adapter.Mutes);
    }

    [Fact]
    public void SidecarWithoutSnapshotTmdbId_IsIgnored_NoEnforcementState()
    {
        var mediaPath = Path.Combine(_mediaDir, "no-tmdb.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_mediaDir, "no-tmdb.jcf"), MovieSidecar);

        var loader = CreateFilterLoader();
        var resolver = new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance);
        using var coordinator = new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(_bindingDir), _claims,
            jcfSidecarProvider: resolver);

        var snapshot = MovieSnapshot(SessionEventType.PlaybackStart, 0) with
        {
            TmdbId = null,
            ProviderIds = new Dictionary<string, string>(),
            Title = "Sidecar Movie",
            ProductionYear = 2000
        };

        coordinator.Start();
        _source.Raise(snapshot);

        Assert.Empty(coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Seeks);
    }

    private sealed class CountingSidecarProvider : IJcfSidecarProvider
    {
        private readonly IJcfSidecarProvider _inner;

        public CountingSidecarProvider(IJcfSidecarProvider inner) => _inner = inner;

        public int Calls { get; private set; }

        public JcfSidecarMatch? Resolve(SessionSnapshot snapshot)
        {
            Calls++;
            return _inner.Resolve(snapshot);
        }
    }

    private sealed class CapturingCoordinatorLogger : ILogger<PlaybackEnforcementCoordinator>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
