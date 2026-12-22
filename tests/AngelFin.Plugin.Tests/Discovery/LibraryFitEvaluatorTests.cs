using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using Xunit;

namespace AngelFin.Plugin.Tests.Discovery;

public sealed class LibraryFitEvaluatorTests
{
    private static FilterDocument MovieDoc(long? tmdbId, long runtimeMs, string editionName = "Streaming cut") => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_test",
        Work = new WorkInfo { TmdbId = tmdbId, Title = "Test Movie", Year = 2000, MediaType = "movie" },
        Edition = new EditionInfo { Name = editionName, RuntimeMs = runtimeMs },
        Entries = new List<FilterEntry>()
    };

    private static FilterDocument SeriesDoc(
        long? tmdbId,
        params (int? Season, int? Episode, long RuntimeMs)[] episodes) => new()
    {
        SchemaVersion = 3,
        FilterId = "flt_series",
        Work = new WorkInfo { TmdbId = tmdbId, Title = "Test Series", Year = 2008, MediaType = "series" },
        Episodes = episodes.Select(e => new FilterEpisode
        {
            SeasonNumber = e.Season,
            EpisodeNumber = e.Episode,
            Edition = new EditionInfo { Name = "theatrical", RuntimeMs = e.RuntimeMs },
            Entries = new List<FilterEntry>()
        }).ToList()
    };

    private static LibraryItemInfo Movie(
        string guid, string? tmdb, long? runtimeMs, string mediaType = "Movie") => new()
    {
        ItemGuid = guid,
        ProviderIds = tmdb is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["Tmdb"] = tmdb },
        RuntimeMs = runtimeMs,
        Title = "Test Movie",
        Year = 2000,
        MediaType = mediaType
    };

    private static LibraryItemInfo Episode(
        string guid, string? seriesTmdb, int? season, int? episode, long? runtimeMs) => new()
    {
        ItemGuid = guid,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "episode-tmdb" },
        RuntimeMs = runtimeMs,
        Title = $"Episode {episode}",
        MediaType = "Episode",
        SeriesTmdbId = seriesTmdb,
        SeasonNumber = season,
        EpisodeNumber = episode
    };

    private static LibraryInventorySnapshot Snapshot(params LibraryItemInfo[] items) => new()
    {
        Items = items.ToDictionary(i => i.ItemGuid)
    };

    // ---- Movie (v1/v2) ----

    [Fact]
    public void Movie_Fits_WhenTmdbAndRuntimeWithinTolerance()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 8_950_000);
        var inventory = Snapshot(Movie("g1", "98", 9_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Fits, result.State);
        Assert.False(result.IsSeries);
        Assert.Equal(9_000_000, result.MatchedRuntimeMs);
        Assert.Equal(1, result.MatchedCandidateCount);
        Assert.Equal("file 2 h 30 m", result.Detail);
    }

    [Fact]
    public void Movie_Fits_AcceptsExactToleranceBoundary()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 8_950_000);
        var inventory = Snapshot(Movie("g1", "98", 8_950_000 + 60_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Fits, result.State);
    }

    [Fact]
    public void Movie_RuntimeMismatch_ReportsClosestRuntimeDeltaAndDirection()
    {
        // Live Gladiator numbers: library 10,258,912 ms vs filter 8,924,000 ms.
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 8_924_000);
        var inventory = Snapshot(Movie("g1", "98", 10_258_912));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.RuntimeMismatch, result.State);
        Assert.Equal(10_258_912, result.ClosestRuntimeMs);
        Assert.Equal(8_924_000, result.FilterRuntimeMs);
        Assert.Equal(1_334_912, result.DeltaMs);
        Assert.True(result.LibraryLonger);
        Assert.Equal("library 2 h 51 m vs filter 2 h 29 m (Δ 22 m)", result.Detail);
    }

    [Fact]
    public void Movie_RuntimeMismatch_ShorterLibraryFile_ClassifiedShorter()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 8_924_000);
        var inventory = Snapshot(Movie("g1", "98", 7_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.RuntimeMismatch, result.State);
        Assert.Equal(7_000_000, result.ClosestRuntimeMs);
        Assert.Equal(-1_924_000, result.DeltaMs);
        Assert.False(result.LibraryLonger);
        Assert.Equal("library 1 h 57 m vs filter 2 h 29 m (Δ 32 m)", result.Detail);
    }

    [Fact]
    public void Movie_PicksClosestCandidate_WhenMultipleMismatchesExist()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);
        var inventory = Snapshot(
            Movie("far", "98", 7_000_000),
            Movie("near", "98", 9_500_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.RuntimeMismatch, result.State);
        Assert.Equal(9_500_000, result.ClosestRuntimeMs);
        Assert.Equal(500_000, result.DeltaMs);
    }

    [Fact]
    public void Movie_RecordsMatchedCandidateCount_WhenMultipleFilesFit()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);
        var inventory = Snapshot(
            Movie("a", "98", 9_010_000),
            Movie("b", "98", 8_990_000),
            Movie("c", "98", 7_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Fits, result.State);
        Assert.Equal(2, result.MatchedCandidateCount);
    }

    [Fact]
    public void Movie_IgnoresEpisodeItems_EvenWithMatchingTmdbId()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);
        var inventory = Snapshot(Movie("ep", "98", 9_000_000, mediaType: "Episode"));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.NoLibraryFile, result.State);
        Assert.Equal("no library file", result.Detail);
    }

    [Fact]
    public void Movie_NoLibraryFile_WhenNoCandidateMatchesTmdb()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);
        var inventory = Snapshot(Movie("other", "999", 9_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.NoLibraryFile, result.State);
        Assert.Equal("no library file", result.Detail);
    }

    [Fact]
    public void Movie_NoWorkId_WhenDocumentHasNoTmdbId()
    {
        var doc = MovieDoc(tmdbId: null, runtimeMs: 9_000_000);
        var inventory = Snapshot(Movie("g1", "98", 9_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.NoWorkId, result.State);
        Assert.Equal("no TMDB id", result.Detail);
    }

    [Fact]
    public void Unknown_WhenInventoryNull()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);

        var result = LibraryFitEvaluator.Evaluate(doc, inventory: null);

        Assert.Equal(LibraryFitState.Unknown, result.State);
        Assert.Contains("not scanned", result.Detail);
    }

    [Fact]
    public void Unknown_WhenInventoryEmpty()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);

        var result = LibraryFitEvaluator.Evaluate(doc, LibraryInventorySnapshot.Empty);

        Assert.Equal(LibraryFitState.Unknown, result.State);
    }

    [Fact]
    public void Movie_Unknown_WhenOnlyCandidateHasNoRuntime()
    {
        var doc = MovieDoc(tmdbId: 98, runtimeMs: 9_000_000);
        var inventory = Snapshot(Movie("g1", "98", null));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Unknown, result.State);
        Assert.Contains("runtime missing", result.Detail);
    }

    // ---- Series (v3) ----

    [Fact]
    public void Series_Fits_WhenAllEpisodeBlocksMatchWithinTolerance()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000), (1, 2, 3_000_000));
        var inventory = Snapshot(
            Episode("e1", "1396", 1, 1, 3_500_000),
            Episode("e2", "1396", 1, 2, 2_980_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Fits, result.State);
        Assert.True(result.IsSeries);
        Assert.Equal(2, result.FittingEpisodes);
        Assert.Equal(2, result.TotalEpisodes);
        Assert.Equal("compatible 2 of 2 episodes", result.Detail);
        Assert.Empty(result.MismatchedEpisodes);
    }

    [Fact]
    public void Series_Partial_ReportsFittingCountAndMismatchingEpisodeWithDelta()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000), (1, 2, 3_000_000), (1, 3, 3_000_000));
        var inventory = Snapshot(
            Episode("e1", "1396", 1, 1, 3_480_000),
            Episode("e2", "1396", 1, 2, 3_660_000),
            Episode("e3", "1396", 1, 3, 3_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.RuntimeMismatch, result.State);
        Assert.True(result.IsSeries);
        Assert.Equal(2, result.FittingEpisodes);
        Assert.Equal(3, result.TotalEpisodes);
        var mismatch = Assert.Single(result.MismatchedEpisodes);
        Assert.Equal(1, mismatch.SeasonNumber);
        Assert.Equal(2, mismatch.EpisodeNumber);
        Assert.Equal(3_660_000, mismatch.LibraryRuntimeMs);
        Assert.Equal(3_000_000, mismatch.FilterRuntimeMs);
        Assert.Equal(660_000, mismatch.DeltaMs);
        Assert.True(mismatch.LibraryLonger);
        Assert.Equal("S01E02 library 1 h 1 m vs filter 50 m (Δ 11 m)", result.MismatchSummary);
        Assert.StartsWith("compatible 2 of 3 episodes;", result.Detail);
    }

    [Fact]
    public void Series_Partial_ListsEpisodesMissingFromLibrary()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000), (1, 2, 3_000_000));
        var inventory = Snapshot(Episode("e1", "1396", 1, 1, 3_480_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.RuntimeMismatch, result.State);
        Assert.Equal(1, result.FittingEpisodes);
        Assert.Equal(2, result.TotalEpisodes);
        var mismatch = Assert.Single(result.MismatchedEpisodes);
        Assert.Equal("not in library", mismatch.Reason);
        Assert.Contains("S01E02 not in library", result.MismatchSummary);
    }

    [Fact]
    public void Series_UnknownWhenSnapshotHasEpisodesWithoutCoordinates()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000));
        var inventory = Snapshot(
            Episode("old", seriesTmdb: null, season: null, episode: null, runtimeMs: 3_480_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Unknown, result.State);
        Assert.True(result.IsSeries);
        Assert.Contains("episode coordinates", result.Detail);
    }

    [Fact]
    public void Series_Unknown_WhenNoCoordinatedEpisodeItemsExistInSnapshot()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000));
        var inventory = Snapshot(Movie("m1", "98", 9_000_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.Unknown, result.State);
        Assert.True(result.IsSeries);
        Assert.Contains("episode coordinates", result.Detail);
    }

    [Fact]
    public void Series_NoLibraryFile_WhenNoEpisodeCarriesThisSeriesId()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000));
        var inventory = Snapshot(Episode("other", "9999", 1, 1, 3_480_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.NoLibraryFile, result.State);
    }

    [Fact]
    public void Series_NoWorkId_WhenSeriesDocumentHasNoTmdbId()
    {
        var doc = SeriesDoc(tmdbId: null, (1, 1, 3_480_000));
        var inventory = Snapshot(Episode("e1", "1396", 1, 1, 3_480_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory);

        Assert.Equal(LibraryFitState.NoWorkId, result.State);
        Assert.True(result.IsSeries);
    }

    [Fact]
    public void Series_Unknown_WhenInventoryNull()
    {
        var doc = SeriesDoc(1396, (1, 1, 3_480_000));

        var result = LibraryFitEvaluator.Evaluate(doc, inventory: null);

        Assert.Equal(LibraryFitState.Unknown, result.State);
        Assert.True(result.IsSeries);
    }
}
