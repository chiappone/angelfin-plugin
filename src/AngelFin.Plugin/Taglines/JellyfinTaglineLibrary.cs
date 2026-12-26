using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Discovery;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// Jellyfin adapter for the tagline indicator: maps live <c>BaseItem</c>s onto
/// <see cref="TaglineItem"/>, discovers filter-scoped candidates (TMDB-keyed
/// through the library inventory snapshot when available, live queries as the
/// fallback) and persists tagline writes via
/// <see cref="ILibraryManager.UpdateItemAsync"/>. Every failure is logged and
/// swallowed — the tagline bookkeeping never breaks metadata refresh or the
/// caller.
/// </summary>
public sealed class JellyfinTaglineLibrary : ITaglineLibrary
{
    private readonly ILibraryManager _libraryManager;
    private readonly LibraryInventoryService? _inventory;
    private readonly ILogger? _logger;

    public JellyfinTaglineLibrary(
        ILibraryManager libraryManager,
        LibraryInventoryService? inventory = null,
        ILogger? logger = null)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _inventory = inventory;
        _logger = logger;
    }

    public IReadOnlyList<TaglineItem> GetMovieCandidates(IReadOnlyCollection<long> tmdbIds)
    {
        if (tmdbIds is null || tmdbIds.Count == 0)
        {
            return Array.Empty<TaglineItem>();
        }

        try
        {
            var wanted = ToTmdbSet(tmdbIds);
            var snapshot = _inventory?.Current;
            var results = new List<TaglineItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (snapshot is { Items.Count: > 0 })
            {
                foreach (var info in snapshot.Items.Values)
                {
                    if (info is null || IsEpisodeInfo(info))
                    {
                        continue;
                    }

                    var tmdb = info.TmdbId;
                    if (string.IsNullOrWhiteSpace(tmdb) || !wanted.Contains(tmdb))
                    {
                        continue;
                    }

                    if (seen.Contains(info.ItemGuid))
                    {
                        continue;
                    }

                    var live = LoadLive(info.ItemGuid) as Movie;
                    if (live is null)
                    {
                        continue;
                    }

                    var mapped = MapItem(live, TaglineItemKind.Movie, seriesTmdbId: null);
                    if (string.IsNullOrWhiteSpace(mapped.TmdbId) || !wanted.Contains(mapped.TmdbId!))
                    {
                        continue;
                    }

                    if (seen.Add(mapped.ItemGuid))
                    {
                        results.Add(mapped);
                    }
                }

                return results;
            }

            // Fallback when no inventory snapshot exists yet: one live query for
            // TMDB-bearing movies, filtered in memory by the wanted id set.
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                Recursive = true,
                IsVirtualItem = false,
                HasTmdbId = true
            });
            foreach (var item in items)
            {
                if (item is not Movie movie)
                {
                    continue;
                }

                var mapped = MapItem(movie, TaglineItemKind.Movie, seriesTmdbId: null);
                if (string.IsNullOrWhiteSpace(mapped.TmdbId) || !wanted.Contains(mapped.TmdbId!))
                {
                    continue;
                }

                if (seen.Add(mapped.ItemGuid))
                {
                    results.Add(mapped);
                }
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator: movie candidate lookup failed");
            return Array.Empty<TaglineItem>();
        }
    }

    public IReadOnlyList<TaglineSeriesCandidate> GetSeriesCandidates(IReadOnlyCollection<long> tmdbIds)
    {
        if (tmdbIds is null || tmdbIds.Count == 0)
        {
            return Array.Empty<TaglineSeriesCandidate>();
        }

        try
        {
            var wanted = ToTmdbSet(tmdbIds);
            var snapshot = _inventory?.Current;
            if (snapshot is { Items.Count: > 0 })
            {
                return GetSeriesCandidatesFromInventory(snapshot, wanted);
            }

            return GetSeriesCandidatesLive(wanted);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator: series candidate lookup failed");
            return Array.Empty<TaglineSeriesCandidate>();
        }
    }

    public IReadOnlyList<TaglineItem> GetEpisodesOfSeries(string seriesItemGuid)
    {
        try
        {
            if (!TryParseGuid(seriesItemGuid, out var seriesId))
            {
                return Array.Empty<TaglineItem>();
            }

            var series = _libraryManager.GetItemById(seriesId) as Series;
            if (series is null)
            {
                return Array.Empty<TaglineItem>();
            }

            return LoadEpisodesOf(series);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator: episode lookup failed for series {SeriesId}", seriesItemGuid);
            return Array.Empty<TaglineItem>();
        }
    }

    public TaglineItem? GetItem(string itemGuid)
    {
        try
        {
            var item = LoadLive(itemGuid);
            return item is null ? null : DescribeOrNull(item);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: failed to load item {ItemId}", itemGuid);
            return null;
        }
    }

    public TaglineItem? Describe(BaseItem item)
    {
        try
        {
            return item is null ? null : DescribeOrNull(item);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: failed to describe item");
            return null;
        }
    }

    public bool UpdateTagline(string itemGuid, string? tagline)
    {
        try
        {
            if (!TryParseGuid(itemGuid, out var itemId))
            {
                return false;
            }

            var item = _libraryManager.GetItemById(itemId);
            if (item is null)
            {
                return false;
            }

            if (string.Equals(item.Tagline, tagline, StringComparison.Ordinal))
            {
                return true;
            }

            item.Tagline = tagline;

            BaseItem? parent = null;
            try
            {
                parent = item.GetParent();
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "AngelFin tagline indicator: parent lookup failed for item {ItemId}", itemGuid);
            }

            if (parent is not null)
            {
                try
                {
                    _libraryManager
                        .UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    return true;
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "AngelFin tagline indicator: UpdateItemAsync failed for item {ItemId}; falling back to repository save", itemGuid);
                }
            }

            item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator: failed to update tagline for item {ItemId}", itemGuid);
            return false;
        }
    }

    // ---- candidate discovery helpers ----

    private IReadOnlyList<TaglineSeriesCandidate> GetSeriesCandidatesFromInventory(
        LibraryInventorySnapshot snapshot, HashSet<string> wanted)
    {
        var seriesByKey = new Dictionary<string, (Series Series, string? ResolvedTmdbId)>(
            StringComparer.OrdinalIgnoreCase);
        var seenEpisodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The inventory snapshot only supplies candidate keys (episode guids
        // for a series TMDB id); every candidate and its full episode list are
        // then loaded live so readiness never trusts stale inventory data.
        foreach (var info in snapshot.Items.Values)
        {
            if (info is null)
            {
                continue;
            }

            var seriesTmdb = info.SeriesTmdbId;
            if (string.IsNullOrWhiteSpace(seriesTmdb) || !wanted.Contains(seriesTmdb)
                || info.SeasonNumber is null || info.EpisodeNumber is null)
            {
                continue;
            }

            if (!seenEpisodes.Add(info.ItemGuid))
            {
                continue;
            }

            var live = LoadLive(info.ItemGuid) as Episode;
            if (live is null)
            {
                continue;
            }

            var series = ResolveSeries(live);
            if (series is null)
            {
                continue;
            }

            var resolvedTmdb = TryGetSeriesTmdbId(live) ?? TryGetProviderIdText(series.ProviderIds, "Tmdb");
            if (string.IsNullOrWhiteSpace(resolvedTmdb) || !wanted.Contains(resolvedTmdb!))
            {
                continue;
            }

            var seriesKey = series.Id.ToString("N");
            if (!seriesByKey.ContainsKey(seriesKey))
            {
                seriesByKey[seriesKey] = (series, resolvedTmdb);
            }
        }

        var results = new List<TaglineSeriesCandidate>(seriesByKey.Count);
        foreach (var pair in seriesByKey.Values)
        {
            var mappedSeries = MapSeries(pair.Series, pair.ResolvedTmdbId);
            results.Add(new TaglineSeriesCandidate(mappedSeries, LoadEpisodesOf(pair.Series)));
        }

        return results;
    }

    private IReadOnlyList<TaglineSeriesCandidate> GetSeriesCandidatesLive(HashSet<string> wanted)
    {
        var results = new List<TaglineSeriesCandidate>();
        var seriesItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            Recursive = true,
            IsVirtualItem = false,
            HasTmdbId = true
        });

        foreach (var item in seriesItems)
        {
            if (item is not Series series)
            {
                continue;
            }

            var tmdb = TryGetProviderIdText(series.ProviderIds, "Tmdb");
            if (string.IsNullOrWhiteSpace(tmdb) || !wanted.Contains(tmdb!))
            {
                continue;
            }

            var episodes = LoadEpisodesOf(series);
            results.Add(new TaglineSeriesCandidate(MapSeries(series, tmdb!), episodes));
        }

        return results;
    }

    private IReadOnlyList<TaglineItem> LoadEpisodesOf(Series series)
    {
        var resolvedTmdb = TryGetProviderIdText(series.ProviderIds, "Tmdb");
        var episodes = new List<TaglineItem>();
        try
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { series.Id },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true
            });
            foreach (var item in items)
            {
                if (item is not Episode episode)
                {
                    continue;
                }

                var seriesTmdb = TryGetSeriesTmdbId(episode) ?? resolvedTmdb;
                episodes.Add(MapItem(episode, TaglineItemKind.Episode, seriesTmdb));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: failed to load episodes for series {SeriesId}", series.Id);
        }

        return episodes;
    }

    private Series? ResolveSeries(Episode episode)
    {
        try
        {
            var seriesId = episode.SeriesId;
            if (seriesId != Guid.Empty)
            {
                if (_libraryManager.GetItemById(seriesId) is Series byId)
                {
                    return byId;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: series lookup by id failed for episode {ItemId}", episode.Id);
        }

        try
        {
            if (episode.Series is { } byNav)
            {
                return byNav;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: series navigation failed for episode {ItemId}", episode.Id);
        }

        return null;
    }

    /// <summary>
    /// Series TMDB id for an episode (same resolution as the playback snapshot
    /// mapper: <c>episode.SeriesId</c> → series ProviderIds, lookup-info
    /// fallback, <c>Episode.Series</c> fallback; Jellyfin 12.4 has no
    /// <c>Episode.SeriesProviderIds</c>).
    /// </summary>
    private string? TryGetSeriesTmdbId(Episode episode)
    {
        try
        {
            var series = ResolveSeries(episode);
            var tmdb = TryGetProviderIdText(series?.ProviderIds, "Tmdb");
            if (!string.IsNullOrWhiteSpace(tmdb))
            {
                return tmdb;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: series provider ids lookup failed for episode {ItemId}", episode.Id);
        }

        try
        {
            if (episode.GetLookupInfo() is EpisodeInfo info)
            {
                var tmdb = TryGetProviderIdText(info.SeriesProviderIds, "Tmdb");
                if (!string.IsNullOrWhiteSpace(tmdb))
                {
                    return tmdb;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: episode lookup info failed for episode {ItemId}", episode.Id);
        }

        try
        {
            var tmdb = TryGetProviderIdText(episode.Series?.ProviderIds, "Tmdb");
            if (!string.IsNullOrWhiteSpace(tmdb))
            {
                return tmdb;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: episode series navigation failed for episode {ItemId}", episode.Id);
        }

        return null;
    }

    // ---- mapping helpers ----

    private TaglineItem? DescribeOrNull(BaseItem item) => item switch
    {
        Episode episode => MapItem(episode, TaglineItemKind.Episode, TryGetSeriesTmdbId(episode)),
        Series series => MapSeries(series, TryGetProviderIdText(series.ProviderIds, "Tmdb")),
        Movie movie => MapItem(movie, TaglineItemKind.Movie, seriesTmdbId: null),
        _ => null
    };

    private TaglineItem MapSeries(Series series, string? resolvedTmdbId)
    {
        var providerIds = CopyProviderIds(series.ProviderIds);
        if (!string.IsNullOrWhiteSpace(resolvedTmdbId)
            && TaglineItem.TryGetProviderId(providerIds, "Tmdb") is null)
        {
            providerIds["Tmdb"] = resolvedTmdbId!;
        }

        return new TaglineItem
        {
            ItemGuid = series.Id.ToString("N"),
            Kind = TaglineItemKind.Series,
            ProviderIds = providerIds,
            RuntimeMs = null,
            Title = series.Name,
            ProductionYear = series.ProductionYear,
            Tagline = series.Tagline
        };
    }

    private static TaglineItem MapItem(BaseItem item, TaglineItemKind kind, string? seriesTmdbId)
    {
        int? seasonNumber = null;
        int? episodeNumber = null;
        if (item is Episode episode)
        {
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;
        }

        var runtimeMs = item.RunTimeTicks is { } ticks && ticks > 0
            ? ticks / TimeSpan.TicksPerMillisecond
            : (long?)null;

        return new TaglineItem
        {
            ItemGuid = item.Id.ToString("N"),
            Kind = kind,
            ProviderIds = CopyProviderIds(item.ProviderIds),
            SeriesTmdbId = seriesTmdbId,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            RuntimeMs = runtimeMs,
            Title = item.Name,
            ProductionYear = item.ProductionYear,
            Tagline = item.Tagline
        };
    }

    private static Dictionary<string, string> CopyProviderIds(
        IEnumerable<KeyValuePair<string, string>>? providerIds)
    {
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (providerIds is not null)
        {
            foreach (var pair in providerIds)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    copy[pair.Key] = pair.Value;
                }
            }
        }

        return copy;
    }

    private static string? TryGetProviderIdText(
        IEnumerable<KeyValuePair<string, string>>? providerIds, string key) =>
        TaglineItem.TryGetProviderId(providerIds, key);

    private BaseItem? LoadLive(string itemGuid) =>
        TryParseGuid(itemGuid, out var itemId) ? _libraryManager.GetItemById(itemId) : null;

    private static bool TryParseGuid(string? value, out Guid guid)
    {
        guid = Guid.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (Guid.TryParseExact(trimmed, "N", out guid))
        {
            return true;
        }

        return Guid.TryParse(trimmed, out guid);
    }

    private static HashSet<string> ToTmdbSet(IEnumerable<long> tmdbIds) =>
        new(tmdbIds.Select(id => id.ToString(CultureInfo.InvariantCulture)), StringComparer.OrdinalIgnoreCase);

    private static bool IsEpisodeInfo(LibraryItemInfo info) =>
        string.Equals(info.MediaType, "Episode", StringComparison.OrdinalIgnoreCase)
        || info.SeasonNumber is not null
        || info.EpisodeNumber is not null
        || !string.IsNullOrWhiteSpace(info.SeriesTmdbId);
}
