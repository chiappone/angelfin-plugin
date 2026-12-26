using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Taglines;
using MediaBrowser.Controller.Entities;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>In-memory <see cref="ITaglineLibrary"/> for tagline indicator tests.</summary>
internal sealed class FakeTaglineLibrary : ITaglineLibrary
{
    private readonly Dictionary<string, TaglineItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string SeriesGuid, List<string> EpisodeGuids)> _series = new();

    public List<(string Guid, string? Tagline)> Updates { get; } = new();
    public HashSet<string> FailUpdateGuids { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Func<BaseItem, TaglineItem?>? DescribeHandler { get; set; }
    public bool ThrowOnDescribe { get; set; }
    public bool ThrowOnCandidates { get; set; }

    /// <summary>Hook fired at the start of <see cref="UpdateTagline"/> (before mutating).</summary>
    public Action<string>? OnUpdate { get; set; }

    public void AddMovie(TaglineItem movie) => _items[movie.ItemGuid] = movie;

    public void AddSeries(TaglineItem series, params TaglineItem[] episodes)
    {
        _items[series.ItemGuid] = series;
        foreach (var episode in episodes)
        {
            _items[episode.ItemGuid] = episode with
            {
                SeriesTmdbId = episode.SeriesTmdbId ?? series.TmdbId
            };
        }

        _series.Add((series.ItemGuid, episodes.Select(e => e.ItemGuid).ToList()));
    }

    public void RemoveItem(string guid)
    {
        _items.Remove(guid);
        _series.RemoveAll(s => string.Equals(s.SeriesGuid, guid, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Simulate a user editing the tagline outside the plugin.</summary>
    public void SetTaglineDirect(string guid, string? tagline)
    {
        if (_items.TryGetValue(guid, out var item))
        {
            _items[guid] = item with { Tagline = tagline };
        }
    }

    public TaglineItem? Current(string guid) =>
        _items.TryGetValue(guid, out var item) ? item : null;

    public IReadOnlyList<TaglineItem> GetMovieCandidates(IReadOnlyCollection<long> tmdbIds)
    {
        if (ThrowOnCandidates)
        {
            throw new InvalidOperationException("candidate lookup boom");
        }

        var wanted = new HashSet<string>(tmdbIds.Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
        return _items.Values
            .Where(i => i.Kind == TaglineItemKind.Movie
                && i.TmdbId is not null
                && wanted.Contains(i.TmdbId))
            .ToList();
    }

    public IReadOnlyList<TaglineSeriesCandidate> GetSeriesCandidates(IReadOnlyCollection<long> tmdbIds)
    {
        if (ThrowOnCandidates)
        {
            throw new InvalidOperationException("candidate lookup boom");
        }

        var wanted = new HashSet<string>(tmdbIds.Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
        var results = new List<TaglineSeriesCandidate>();
        foreach (var (seriesGuid, episodeGuids) in _series)
        {
            if (!_items.TryGetValue(seriesGuid, out var series)
                || series.TmdbId is null
                || !wanted.Contains(series.TmdbId))
            {
                continue;
            }

            var episodes = new List<TaglineItem>();
            foreach (var episodeGuid in episodeGuids)
            {
                if (_items.TryGetValue(episodeGuid, out var episode))
                {
                    episodes.Add(episode with { SeriesTmdbId = episode.SeriesTmdbId ?? series.TmdbId });
                }
            }

            results.Add(new TaglineSeriesCandidate(series, episodes));
        }

        return results;
    }

    public IReadOnlyList<TaglineItem> GetEpisodesOfSeries(string seriesItemGuid)
    {
        var entry = _series.FirstOrDefault(s =>
            string.Equals(s.SeriesGuid, seriesItemGuid, StringComparison.OrdinalIgnoreCase));
        if (entry.EpisodeGuids is null)
        {
            return Array.Empty<TaglineItem>();
        }

        var episodes = new List<TaglineItem>();
        foreach (var episodeGuid in entry.EpisodeGuids)
        {
            if (_items.TryGetValue(episodeGuid, out var episode))
            {
                episodes.Add(episode);
            }
        }

        return episodes;
    }

    public TaglineItem? GetItem(string itemGuid) => Current(itemGuid);

    public TaglineItem? Describe(BaseItem item)
    {
        if (ThrowOnDescribe)
        {
            throw new InvalidOperationException("describe boom");
        }

        if (DescribeHandler is not null)
        {
            return DescribeHandler(item);
        }

        return _items.TryGetValue(item.Id.ToString("N"), out var mapped)
            ? mapped with { Tagline = item.Tagline }
            : null;
    }

    public bool UpdateTagline(string itemGuid, string? tagline)
    {
        OnUpdate?.Invoke(itemGuid);
        Updates.Add((itemGuid, tagline));
        if (FailUpdateGuids.Contains(itemGuid))
        {
            return false;
        }

        if (!_items.TryGetValue(itemGuid, out var item))
        {
            return false;
        }

        _items[itemGuid] = item with { Tagline = tagline };
        return true;
    }
}

/// <summary>Shared fixtures for the tagline indicator tests.</summary>
internal static class TaglineTestData
{
    public const long MovieTmdb = 1316092;
    public const long SeriesTmdb = 136315;
    public const long MovieRuntime = 8_169_301;
    public const long EpisodeRuntime = 1_667_103;

    public const string SeriesGuid = "df334a279b6d2880b6a487f7a294df1b";
    public const string Episode1Guid = "0793bfca569307bb4381357e1d5c82c4";
    public const string Episode2Guid = "81cd47c3b1550c69e156d81279a91a32";

    public static FilterDocument MovieDocument(
        long tmdbId = MovieTmdb,
        long runtimeMs = MovieRuntime,
        string filterId = "flt_test_movie") => new()
    {
        SchemaVersion = 1,
        FilterId = filterId,
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = tmdbId, Title = "Wuthering Heights", Year = 2026, MediaType = "movie" },
        Edition = new EditionInfo { Name = "theatrical", RuntimeMs = runtimeMs },
        Entries = new List<FilterEntry>()
    };

    public static FilterDocument SeriesDocument(
        long tmdbId = SeriesTmdb,
        long ep1RuntimeMs = EpisodeRuntime,
        string filterId = "flt_the_bear_2022") => new()
    {
        SchemaVersion = 3,
        FilterId = filterId,
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = tmdbId, Title = "The Bear", Year = 2022, MediaType = "series" },
        Episodes = new List<FilterEpisode>
        {
            new()
            {
                SeasonNumber = 1,
                EpisodeNumber = 1,
                EpisodeTitle = "System",
                Edition = new EditionInfo { Name = "theatrical", RuntimeMs = ep1RuntimeMs },
                Entries = new List<FilterEntry>()
            }
        }
    };

    public static TaglineItem Movie(
        string guid = "290fed73cf9bb53cb387da3ed40523a2",
        long tmdbId = MovieTmdb,
        long? runtimeMs = MovieRuntime,
        string? tagline = "Come undone.",
        string? title = "Wuthering Heights",
        int? year = 2026) => new()
    {
        ItemGuid = guid,
        Kind = TaglineItemKind.Movie,
        ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tmdb"] = tmdbId.ToString()
        },
        RuntimeMs = runtimeMs,
        Title = title,
        ProductionYear = year,
        Tagline = tagline
    };

    public static TaglineItem Episode(
        string guid,
        string? seriesTmdbId = "136315",
        int? season = 1,
        int? episode = 1,
        long? runtimeMs = EpisodeRuntime,
        string? tagline = null,
        string? title = "System") => new()
    {
        ItemGuid = guid,
        Kind = TaglineItemKind.Episode,
        ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        SeriesTmdbId = seriesTmdbId,
        SeasonNumber = season,
        EpisodeNumber = episode,
        RuntimeMs = runtimeMs,
        Title = title,
        Tagline = tagline
    };

    public static TaglineItem SeriesItem(
        string guid = SeriesGuid,
        long tmdbId = SeriesTmdb,
        string? tagline = null) => new()
    {
        ItemGuid = guid,
        Kind = TaglineItemKind.Series,
        ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tmdb"] = tmdbId.ToString()
        },
        Title = "The Bear",
        Tagline = tagline
    };
}
