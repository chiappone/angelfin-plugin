using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Pipeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Series filters wave 2a: JellyfinGenerationItemProvisioner maps episode
/// items to series facts (SeriesTitle/SeriesTmdbId/SeriesYear/SeriesImdbId +
/// SeasonNumber/EpisodeNumber) resolved through SeriesId or the Episode.Series
/// fallback, never throws, and leaves every new field null for movies.
/// </summary>
public sealed class JellyfinGenerationItemProvisionerSeriesTests
{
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

    private static (JellyfinGenerationItemProvisioner Provisioner, FakeLibraryManagerProxy Library) NewProvisioner()
    {
        var manager = DispatchProxy.Create<ILibraryManager, FakeLibraryManagerProxy>();
        var proxy = (FakeLibraryManagerProxy)(object)manager;
        return (new JellyfinGenerationItemProvisioner(manager), proxy);
    }

    private static void SetProperty(object target, string name, object? value)
    {
        var type = target.GetType();
        while (type is not null)
        {
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop is not null)
            {
                var setter = prop.GetSetMethod(nonPublic: true);
                if (setter is not null)
                {
                    setter.Invoke(target, new[] { value });
                    return;
                }

                var backing = type.GetField($"<{name}>k__BackingField",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (backing is not null)
                {
                    backing.SetValue(target, value);
                    return;
                }

                throw new InvalidOperationException(
                    $"Property {name} on {target.GetType().Name} has no setter or backing field.");
            }

            type = type.BaseType;
        }

        throw new InvalidOperationException($"Property {name} not found on {target.GetType().Name}");
    }

    private static Series NewSeries(Guid id, string name = "Breaking Bad", int? year = 2008, string? tmdb = "1396", string? imdb = "tt0903747")
    {
        var series = new Series { Id = id, Name = name, ProductionYear = year };
        if (tmdb is not null)
        {
            series.ProviderIds["Tmdb"] = tmdb;
        }

        if (imdb is not null)
        {
            series.ProviderIds["Imdb"] = imdb;
        }

        return series;
    }

    private static Episode NewEpisode(Guid id, string name = "Pilot", int? season = 1, int? episode = 1)
    {
        var ep = new Episode { Id = id, Name = name, ParentIndexNumber = season, IndexNumber = episode };
        return ep;
    }

    [Fact]
    public void Episode_MapsSeriesFields_ViaSeriesIdLookup()
    {
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = NewSeries(seriesId);
        var episode = NewEpisode(episodeId, "Cat's in the Bag", season: 1, episode: 2);
        SetProperty(episode, "SeriesId", seriesId);
        episode.RunTimeTicks = TimeSpan.FromMinutes(48).Ticks;

        var (provisioner, library) = NewProvisioner();
        library.Items[seriesId] = series;
        library.Items[episodeId] = episode;

        var info = provisioner.Resolve(episodeId.ToString("N"));

        Assert.NotNull(info);
        Assert.Equal(episodeId.ToString("N"), info!.ItemId);
        Assert.Equal("Cat's in the Bag", info.Title);
        Assert.Equal("Video", info.MediaType);
        Assert.Equal(1, info.SeasonNumber);
        Assert.Equal(2, info.EpisodeNumber);
        Assert.Equal("Breaking Bad", info.SeriesTitle);
        Assert.Equal(1396L, info.SeriesTmdbId);
        Assert.Equal(2008, info.SeriesYear);
        Assert.Equal("tt0903747", info.SeriesImdbId);
    }

    [Fact]
    public void Episode_FallsBackToEpisodeSeriesProperty_WhenSeriesIdMissing()
    {
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = NewSeries(seriesId, "Better Call Saul", 2015, tmdb: "60059", imdb: "tt3032476");
        var episode = NewEpisode(episodeId, "Uno", season: 1, episode: 1);
        SetProperty(episode, "SeriesId", seriesId);

        // Primary lookup misses the series; Episode.Series resolves through the
        // static BaseItem.LibraryManager (Jellyfin's entity-level lookup).
        var (provisioner, library) = NewProvisioner();
        library.Items[episodeId] = episode;

        var staticLibrary = DispatchProxy.Create<ILibraryManager, FakeLibraryManagerProxy>();
        var staticProxy = (FakeLibraryManagerProxy)(object)staticLibrary;
        staticProxy.Items[seriesId] = series;

        var baseItemType = typeof(BaseItem);
        var prop = baseItemType.GetProperty("LibraryManager",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var setter = prop.GetSetMethod(nonPublic: true)!;
        var previous = prop.GetValue(null);
        setter.Invoke(null, new object?[] { staticLibrary });
        try
        {
            var info = provisioner.Resolve(episodeId.ToString("N"));

            Assert.NotNull(info);
            Assert.Equal(1, info!.SeasonNumber);
            Assert.Equal(1, info.EpisodeNumber);
            Assert.Equal("Better Call Saul", info.SeriesTitle);
            Assert.Equal(60059L, info.SeriesTmdbId);
            Assert.Equal(2015, info.SeriesYear);
            Assert.Equal("tt3032476", info.SeriesImdbId);
        }
        finally
        {
            setter.Invoke(null, new[] { previous });
        }
    }

    [Fact]
    public void Episode_MissingSeries_LeavesSeriesFieldsNull_AndDoesNotThrow()
    {
        var episodeId = Guid.NewGuid();
        var episode = NewEpisode(episodeId, "Pilot", season: 2, episode: 5);
        SetProperty(episode, "SeriesId", Guid.NewGuid()); // not present in library

        var (provisioner, library) = NewProvisioner();
        library.Items[episodeId] = episode;

        var info = provisioner.Resolve(episodeId.ToString("N"));

        Assert.NotNull(info);
        Assert.Equal(2, info!.SeasonNumber);
        Assert.Equal(5, info.EpisodeNumber);
        Assert.Null(info.SeriesTitle);
        Assert.Null(info.SeriesTmdbId);
        Assert.Null(info.SeriesYear);
        Assert.Null(info.SeriesImdbId);
    }

    [Fact]
    public void Episode_TolerantProviderIdLookup_HandlesTmdbIdKeyAndCase()
    {
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Show", ProductionYear = 2020 };
        series.ProviderIds["tmdbid"] = "12345";
        series.ProviderIds["imdb"] = "tt0000123";
        var episode = NewEpisode(episodeId);
        SetProperty(episode, "SeriesId", seriesId);

        var (provisioner, library) = NewProvisioner();
        library.Items[seriesId] = series;
        library.Items[episodeId] = episode;

        var info = provisioner.Resolve(episodeId.ToString("N"));

        Assert.NotNull(info);
        Assert.Equal(12345L, info!.SeriesTmdbId);
        Assert.Equal("tt0000123", info.SeriesImdbId);
    }

    [Fact]
    public void Series_ResolvesAsMediaTypeSeries_PreservingMetadata()
    {
        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "The Bear", ProductionYear = 2022 };
        series.ProviderIds["Tmdb"] = "136315";
        series.ProviderIds["Imdb"] = "tt14452776";

        var (provisioner, library) = NewProvisioner();
        library.Items[seriesId] = series;

        var info = provisioner.Resolve(seriesId.ToString("N"));

        Assert.NotNull(info);
        Assert.Equal(seriesId.ToString("N"), info!.ItemId);
        Assert.Equal("The Bear", info.Title);
        Assert.Equal(2022, info.Year);
        Assert.Equal("Series", info.MediaType);
        Assert.Equal("136315", info.ProviderIds!["Tmdb"]);
        Assert.Equal("tt14452776", info.ProviderIds!["Imdb"]);
    }

    [Fact]
    public void Movie_NewFieldsRemainNull()
    {
        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Fight Club", ProductionYear = 1999 };
        movie.ProviderIds["Tmdb"] = "550";
        movie.RunTimeTicks = TimeSpan.FromMinutes(139).Ticks;

        var (provisioner, library) = NewProvisioner();
        library.Items[movieId] = movie;

        var info = provisioner.Resolve(movieId.ToString("N"));

        Assert.NotNull(info);
        Assert.Equal("Fight Club", info!.Title);
        Assert.Equal(1999, info.Year);
        Assert.Equal("Video", info.MediaType);
        Assert.Equal("550", info.ProviderIds!["Tmdb"]);
        Assert.Null(info.SeriesTitle);
        Assert.Null(info.SeriesTmdbId);
        Assert.Null(info.SeriesYear);
        Assert.Null(info.SeasonNumber);
        Assert.Null(info.EpisodeNumber);
        Assert.Null(info.SeriesImdbId);
    }
}
