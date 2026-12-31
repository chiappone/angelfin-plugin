using System;
using System.Collections.Generic;
using System.Globalization;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace AngelFin.Plugin.Api;

/// <summary>One local media candidate the synchronization panel/analyzer can target (local-only).</summary>
public sealed record SynchronizationMediaCandidate(
    Guid ItemId,
    string MediaSourceId,
    string EpisodeKey,
    string Path,
    long? RuntimeMs,
    string Name);

/// <summary>
/// Shared local-media candidate resolution for filter synchronization: movies
/// match the filter work by TMDB id, v3 series documents match one row per
/// episode block against local episodes, and every media source of a matched
/// item yields a candidate. Bounded (default 50 rows); degrades to an empty
/// list when no library manager/inventory is available. Never sends paths off
/// the server.
/// </summary>
public static class SynchronizationMediaCandidates
{
    public const int MaxCandidates = 50;

    public static List<SynchronizationMediaCandidate> Resolve(
        FilterDocument? doc,
        LibraryInventorySnapshot? inventory,
        ILibraryManager? libraryManager,
        int max = MaxCandidates)
    {
        var result = new List<SynchronizationMediaCandidate>();
        if (doc is null || inventory?.Items is null || inventory.Items.Count == 0)
        {
            return result;
        }

        var limit = Math.Clamp(max, 1, MaxCandidates);
        try
        {
            var tmdb = doc.Work?.TmdbId?.ToString(CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(tmdb))
            {
                return result;
            }

            if (doc.SchemaVersion == 3 || doc.Episodes is { Count: > 0 })
            {
                var blocks = doc.Episodes ?? new List<FilterEpisode>();
                var episodes = new List<LibraryItemInfo>();
                foreach (var item in inventory.Items.Values)
                {
                    if (item is not null
                        && string.Equals(item.SeriesTmdbId?.Trim(), tmdb, StringComparison.OrdinalIgnoreCase)
                        && item.SeasonNumber is not null
                        && item.EpisodeNumber is not null)
                    {
                        episodes.Add(item);
                    }
                }

                foreach (var block in blocks)
                {
                    if (block is null || block.SeasonNumber is not int season || block.EpisodeNumber is not int episode)
                    {
                        continue;
                    }

                    var key = $"S{season:00}E{episode:00}";
                    foreach (var item in episodes)
                    {
                        if (item.SeasonNumber != season || item.EpisodeNumber != episode)
                        {
                            continue;
                        }

                        if (!Guid.TryParse(item.ItemGuid, out var itemGuid))
                        {
                            continue;
                        }

                        if (libraryManager is null)
                        {
                            AddInventoryCandidate(result, itemGuid, key, item, limit);
                        }
                        else
                        {
                            AddCandidates(result, libraryManager, itemGuid, key, item.Title, item.RuntimeMs, limit);
                        }

                        if (result.Count >= limit)
                        {
                            return result;
                        }
                    }
                }

                return result;
            }

            var movies = new List<LibraryItemInfo>();
            foreach (var item in inventory.Items.Values)
            {
                if (item is not null && IsMovieItem(item)
                    && string.Equals(item.TmdbId?.Trim(), tmdb, StringComparison.OrdinalIgnoreCase))
                {
                    movies.Add(item);
                }
            }

            foreach (var item in movies)
            {
                if (!Guid.TryParse(item.ItemGuid, out var itemGuid))
                {
                    continue;
                }

                if (libraryManager is null)
                {
                    AddInventoryCandidate(result, itemGuid, string.Empty, item, limit);
                }
                else
                {
                    AddCandidates(result, libraryManager, itemGuid, string.Empty, item.Title, item.RuntimeMs, limit);
                }

                if (result.Count >= limit)
                {
                    return result;
                }
            }
        }
        catch
        {
            // Degrade to empty list.
        }

        return result;
    }

    private static bool IsMovieItem(LibraryItemInfo item) =>
        !string.Equals(item.MediaType, "Episode", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase)
        && item.SeasonNumber is null
        && item.EpisodeNumber is null
        && string.IsNullOrWhiteSpace(item.SeriesTmdbId);

    private static void AddInventoryCandidate(
        List<SynchronizationMediaCandidate> result,
        Guid itemGuid,
        string episodeKey,
        LibraryItemInfo item,
        int limit)
    {
        if (result.Count >= limit)
        {
            return;
        }

        result.Add(new SynchronizationMediaCandidate(
            itemGuid,
            string.Empty,
            episodeKey,
            string.Empty,
            item.RuntimeMs,
            item.Title ?? string.Empty));
    }

    private static void AddCandidates(
        List<SynchronizationMediaCandidate> result,
        ILibraryManager libraryManager,
        Guid itemGuid,
        string episodeKey,
        string? fallbackName,
        long? fallbackRuntimeMs,
        int limit)
    {
        try
        {
            var item = libraryManager.GetItemById(itemGuid);
            if (item is null)
            {
                return;
            }

            var name = fallbackName ?? item.Name ?? string.Empty;
            if (item is IHasMediaSources hasSources)
            {
                var sources = hasSources.GetMediaSources(false);
                if (sources is not null)
                {
                    foreach (var source in sources)
                    {
                        if (source is null)
                        {
                            continue;
                        }

                        var runtime = source.RunTimeTicks is long ticks && ticks > 0
                            ? ticks / TimeSpan.TicksPerMillisecond
                            : fallbackRuntimeMs;
                        var path = source.Path ?? item.Path ?? string.Empty;
                        var mediaSourceId = string.IsNullOrWhiteSpace(source.Id)
                            ? itemGuid.ToString("D")
                            : source.Id;
                        var displayName = string.IsNullOrWhiteSpace(source.Name) ? name : source.Name;
                        result.Add(new SynchronizationMediaCandidate(
                            itemGuid, mediaSourceId, episodeKey, path, runtime, displayName));
                        if (result.Count >= limit)
                        {
                            return;
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort media source lookup.
        }
    }
}
