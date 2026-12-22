using System;
using System.IO;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Filters.Jcf;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Filters.Jcf;

public sealed class JcfSidecarResolverTests : IDisposable
{
    private const long MovieRuntimeMs = 3_600_000;
    private const long EpisodeRuntimeMs = 2_880_000;
    private static readonly Guid ItemId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private readonly string _rootDir;
    private readonly string _mediaDir;

    public JcfSidecarResolverTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "angelfin-jcf-resolver-tests", Guid.NewGuid().ToString("N"));
        _mediaDir = Path.Combine(_rootDir, "media");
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

    private static FilterLoader CreateLoader() =>
        new(NullLogger.Instance, new FilterLoadOptions());

    private static SessionSnapshot MovieSnapshot() => new()
    {
        EventType = SessionEventType.PlaybackStart,
        SessionId = "sess-movie",
        ItemId = ItemId,
        TmdbId = "98",
        ImdbId = "tt0172495",
        Title = "Test Movie",
        ProductionYear = 2000,
        RuntimeMs = MovieRuntimeMs,
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    private static SessionSnapshot EpisodeSnapshot() => new()
    {
        EventType = SessionEventType.PlaybackStart,
        SessionId = "sess-episode",
        ItemId = ItemId,
        TmdbId = "62085",
        ImdbId = "tt4574334",
        SeriesTmdbId = "66732",
        SeasonNumber = 1,
        EpisodeNumber = 1,
        Title = "Chapter One",
        ProductionYear = 2016,
        RuntimeMs = EpisodeRuntimeMs,
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    private const string MovieSidecar = """
        WEBVTT JCF

        NOTE
        TITLE Test Movie
        YEAR 2000
        IMDB tt0172495
        SOURCE https://example.test/jcf-source

        00:00:10.000 --> 00:00:12.000
        category: Language.GeneralProfanity
        channel: audio
        action: mute
        description: d*mn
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
        description: d*mn
        """;

    private string WriteMediaFile(string name) => Path.Combine(_mediaDir, name);

    [Fact]
    public void Resolve_FindsSidecar_ConvertsFromSnapshot_AndCaches()
    {
        var mediaPath = WriteMediaFile("movie.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());
        var sidecarPath = Path.Combine(_mediaDir, "movie.jcf");
        File.WriteAllText(sidecarPath, MovieSidecar);

        var loader = CreateLoader();
        var resolver = new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance);
        var snapshot = MovieSnapshot();

        var first = resolver.Resolve(snapshot);
        Assert.NotNull(first);
        Assert.Equal(sidecarPath, first!.SidecarPath);
        var doc = first.Document;
        Assert.Equal("jcf_" + ItemId.ToString("N"), doc.FilterId);
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal(1, doc.Revision);
        Assert.Null(doc.RevisionId);
        Assert.Equal(98, doc.Work.TmdbId);
        Assert.Equal("Test Movie", doc.Work.Title);
        Assert.Equal(2000, doc.Work.Year);
        Assert.Equal("jcf", doc.Edition.Name);
        Assert.Equal(MovieRuntimeMs, doc.Edition.RuntimeMs);
        var entry = Assert.Single(doc.Entries);
        Assert.Equal("language", entry.Category);
        Assert.Equal("general-profanity", entry.Subcategory);
        Assert.Equal("mute", entry.RecommendedAction);
        Assert.Equal("d*mn", entry.Label);
        Assert.Contains("example.test/jcf-source", doc.Meta!.Description);
        Assert.Empty(loader.Validate(doc));

        var second = resolver.Resolve(snapshot);
        Assert.NotNull(second);
        Assert.Same(doc, second!.Document);

        // Changed length invalidates the cache fingerprint.
        File.WriteAllText(sidecarPath, MovieSidecar + "\n\n00:00:20.000 --> 00:00:21.000\n" +
            "category: Violence.Mild\nchannel: video\naction: skip\ndescription: second\n");
        var third = resolver.Resolve(snapshot);
        Assert.NotNull(third);
        Assert.NotSame(doc, third!.Document);
        Assert.Equal(2, third.Document.Entries.Count);
    }

    [Fact]
    public void Resolve_FindsUppercaseJcfVariant()
    {
        var mediaPath = WriteMediaFile("uppercase.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());
        var sidecarPath = Path.Combine(_mediaDir, "uppercase.JCF");
        File.WriteAllText(sidecarPath, MovieSidecar);

        var resolver = new JcfSidecarResolver(_ => mediaPath, CreateLoader(), NullLogger.Instance);

        var result = resolver.Resolve(MovieSnapshot());

        Assert.NotNull(result);
        Assert.Equal(sidecarPath, result!.SidecarPath);
    }

    [Fact]
    public void Resolve_IgnoresMissingSidecar_AndMissingMediaPath()
    {
        var mediaPath = WriteMediaFile("no-sidecar.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());

        var resolver = new JcfSidecarResolver(_ => mediaPath, CreateLoader(), NullLogger.Instance);

        Assert.Null(resolver.Resolve(MovieSnapshot()));

        var missingMediaResolver = new JcfSidecarResolver(_ => null, CreateLoader(), NullLogger.Instance);
        Assert.Null(missingMediaResolver.Resolve(MovieSnapshot()));
    }

    [Fact]
    public void Resolve_InvalidSidecar_ReturnsNull_AndLogsWarningOnce()
    {
        var mediaPath = WriteMediaFile("broken.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());
        File.WriteAllText(Path.Combine(_mediaDir, "broken.jcf"), "this is not a JCF sidecar");

        var logger = new RecordingLogger();
        var resolver = new JcfSidecarResolver(_ => mediaPath, CreateLoader(), logger);

        Assert.Null(resolver.Resolve(MovieSnapshot()));
        Assert.Null(resolver.Resolve(MovieSnapshot()));
        Assert.Equal(1, logger.WarningCount);
    }

    [Fact]
    public void Resolve_SnapshotWithoutTmdbId_ReturnsNull()
    {
        var mediaPath = WriteMediaFile("no-tmdb.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());
        File.WriteAllText(Path.Combine(_mediaDir, "no-tmdb.jcf"), MovieSidecar);
        var logger = new RecordingLogger();
        var resolver = new JcfSidecarResolver(_ => mediaPath, CreateLoader(), logger);

        var snapshot = MovieSnapshot() with { TmdbId = null };

        Assert.Null(resolver.Resolve(snapshot));
        Assert.True(logger.WarningCount >= 1);
    }

    [Fact]
    public void Resolve_EpisodeSnapshot_ProducesValidV3SidecarDocument()
    {
        var mediaPath = WriteMediaFile("episode.mkv");
        File.WriteAllBytes(mediaPath, Array.Empty<byte>());
        File.WriteAllText(Path.Combine(_mediaDir, "episode.jcf"), EpisodeSidecar);
        var loader = CreateLoader();
        var resolver = new JcfSidecarResolver(_ => mediaPath, loader, NullLogger.Instance);
        var snapshot = EpisodeSnapshot();

        var result = resolver.Resolve(snapshot);

        Assert.NotNull(result);
        var doc = result!.Document;
        Assert.Equal(3, doc.SchemaVersion);
        Assert.Equal("series", doc.Work.MediaType);
        Assert.Equal(66732, doc.Work.TmdbId);
        var episode = Assert.Single(doc.Episodes!);
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(1, episode.EpisodeNumber);
        Assert.Equal("jcf", episode.Edition.Name);
        Assert.Equal(EpisodeRuntimeMs, episode.Edition.RuntimeMs);
        Assert.Single(episode.Entries);
        Assert.Empty(loader.Validate(doc));
        var decision = EditionMatchService.Decide(snapshot, doc);
        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.NotNull(decision.Episode);
    }

    private sealed class RecordingLogger : ILogger
    {
        public int WarningCount { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                WarningCount++;
            }
        }
    }
}
