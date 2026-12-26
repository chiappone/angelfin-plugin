using System.Collections.Generic;
using AngelFin.Plugin.Taglines;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// Readiness matrix: an item is ready only when the existing matching path
/// (EditionMatchService.Decide) returns MatchOutcome.Confirmed.
/// </summary>
public sealed class TaglineReadinessTests
{
    [Fact]
    public void IndicatorText_IsExactSingleLinePlainText()
    {
        Assert.Equal("AngelFin filter ready", TaglineIndicator.AppliedText);
        Assert.DoesNotContain("\n", TaglineIndicator.AppliedText);
        Assert.DoesNotContain("\r", TaglineIndicator.AppliedText);
        Assert.Equal(TaglineIndicator.AppliedText, TaglineIndicator.AppliedText.Trim());
    }

    [Fact]
    public void Movie_Confirmed_IsReady()
    {
        var movie = TaglineTestData.Movie();
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.MovieDocument() };

        Assert.True(TaglineReadiness.IsMovieReady(movie, docs));
    }

    [Fact]
    public void Movie_RuntimeWithinTolerance_IsReady_AtBoundary()
    {
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.MovieDocument() };
        var atBoundary = TaglineTestData.Movie(runtimeMs: TaglineTestData.MovieRuntime + 60_000);
        var beyond = TaglineTestData.Movie(runtimeMs: TaglineTestData.MovieRuntime + 61_000);

        Assert.True(TaglineReadiness.IsMovieReady(atBoundary, docs));
        Assert.False(TaglineReadiness.IsMovieReady(beyond, docs));
    }

    [Fact]
    public void Movie_RuntimeMismatch_IsNotReady()
    {
        var movie = TaglineTestData.Movie(runtimeMs: TaglineTestData.MovieRuntime + 120_000);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.MovieDocument() };

        Assert.False(TaglineReadiness.IsMovieReady(movie, docs));
    }

    [Fact]
    public void Movie_NoFilter_IsNotReady()
    {
        var movie = TaglineTestData.Movie();

        Assert.False(TaglineReadiness.IsMovieReady(movie, new List<AngelFin.Plugin.Filters.FilterDocument>()));
    }

    [Fact]
    public void Movie_NoTmdbId_IsNotReady()
    {
        var movie = TaglineTestData.Movie() with
        {
            ProviderIds = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
            {
                ["Imdb"] = "tt32897959"
            }
        };
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.MovieDocument() };

        Assert.False(TaglineReadiness.IsMovieReady(movie, docs));
    }

    [Fact]
    public void Movie_DifferentTmdb_IsNotReady()
    {
        var movie = TaglineTestData.Movie(tmdbId: 999999);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.MovieDocument() };

        Assert.False(TaglineReadiness.IsMovieReady(movie, docs));
    }

    [Fact]
    public void Movie_V3SeriesDocument_DoesNotMakeMovieReady()
    {
        var movie = TaglineTestData.Movie(tmdbId: TaglineTestData.SeriesTmdb);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsMovieReady(movie, docs));
    }

    [Fact]
    public void Episode_V3Confirmed_IsReady()
    {
        var episode = TaglineTestData.Episode(TaglineTestData.Episode1Guid);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.True(TaglineReadiness.IsEpisodeReady(episode, docs));
    }

    [Fact]
    public void Episode_V3RuntimeMismatch_IsNotReady()
    {
        var episode = TaglineTestData.Episode(
            TaglineTestData.Episode1Guid,
            runtimeMs: TaglineTestData.EpisodeRuntime + 120_000);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsEpisodeReady(episode, docs));
    }

    [Fact]
    public void Episode_NotCoveredByEpisodeBlock_IsNotReady()
    {
        var episode = TaglineTestData.Episode(TaglineTestData.Episode2Guid, season: 1, episode: 2);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsEpisodeReady(episode, docs));
    }

    [Fact]
    public void Episode_MovieDocumentOnly_IsNotReady()
    {
        var episode = TaglineTestData.Episode(TaglineTestData.Episode1Guid);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument>
        {
            TaglineTestData.MovieDocument(tmdbId: TaglineTestData.SeriesTmdb)
        };

        Assert.False(TaglineReadiness.IsEpisodeReady(episode, docs));
    }

    [Fact]
    public void Episode_MissingSeriesTmdbId_IsNotReady()
    {
        var episode = TaglineTestData.Episode(TaglineTestData.Episode1Guid, seriesTmdbId: null);
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsEpisodeReady(episode, docs));
    }

    [Fact]
    public void Series_WithOneReadyEpisode_IsReady()
    {
        var series = TaglineTestData.SeriesItem();
        var episodes = new List<TaglineItem>
        {
            TaglineTestData.Episode(TaglineTestData.Episode1Guid),
            TaglineTestData.Episode(TaglineTestData.Episode2Guid, episode: 2, runtimeMs: 1_879_807)
        };
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.True(TaglineReadiness.IsSeriesReady(series, episodes, docs));
    }

    [Fact]
    public void Series_NoReadyEpisode_IsNotReady()
    {
        var series = TaglineTestData.SeriesItem();
        var episodes = new List<TaglineItem>
        {
            TaglineTestData.Episode(TaglineTestData.Episode2Guid, episode: 2, runtimeMs: 1_879_807)
        };
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsSeriesReady(series, episodes, docs));
    }

    [Fact]
    public void Series_NoEpisodes_IsNotReady()
    {
        var series = TaglineTestData.SeriesItem();
        var docs = new List<AngelFin.Plugin.Filters.FilterDocument> { TaglineTestData.SeriesDocument() };

        Assert.False(TaglineReadiness.IsSeriesReady(series, new List<TaglineItem>(), docs));
    }
}
