using System;
using System.Collections.Generic;
using System.Threading;
using AngelFin.Plugin.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin-backed <see cref="IJellyfinLibrarySource"/> (PLG-043/PLG-044):
/// enumerates non-folder, non-virtual items from <c>ILibraryManager</c> and
/// maps them onto <see cref="LibraryItemInfo"/>. This is the adapter half of
/// the discovery layer — the inventory logic itself stays Jellyfin-agnostic.
/// </summary>
public sealed class JellyfinLibrarySource : IJellyfinLibrarySource
{
    private readonly ILibraryManager _libraryManager;

    public JellyfinLibrarySource(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
    }

    public IReadOnlyList<LibraryItemInfo> GetLibraryItems(IReadOnlyCollection<string>? libraryIds = null)
    {
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IsFolder = false,
            IsVirtualItem = false
        };

        var items = _libraryManager.GetItemList(query);
        var result = new List<LibraryItemInfo>(items.Count);
        foreach (var item in items)
        {
            var info = MapItem(item);
            if (info is not null)
            {
                result.Add(info);
            }
        }

        return result;
    }

    private LibraryItemInfo? MapItem(BaseItem item)
    {
        var guid = item.Id.ToString("N");
        if (string.IsNullOrEmpty(guid))
        {
            return null;
        }

        string? seriesTmdbId = null;
        int? seasonNumber = null;
        int? episodeNumber = null;
        var mediaType = item is Episode ? "Episode" : item.MediaType.ToString();
        if (item is Episode episode)
        {
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;
            seriesTmdbId = TryGetSeriesTmdbId(episode);
        }

        return new LibraryItemInfo
        {
            ItemGuid = guid,
            Title = item.Name,
            Year = item.ProductionYear,
            MediaType = mediaType,
            RuntimeMs = item.RunTimeTicks is { } ticks ? ticks / TimeSpan.TicksPerMillisecond : null,
            ProviderIds = item.ProviderIds is { Count: > 0 }
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            SeriesTmdbId = seriesTmdbId,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber
        };
    }

    /// <summary>
    /// Series TMDB id for an episode. Jellyfin 12.4 exposes no
    /// <c>Episode.SeriesProviderIds</c> on the entity (it lives on
    /// <see cref="EpisodeInfo"/>), so resolve the series item via
    /// <c>episode.SeriesId</c> + <see cref="ILibraryManager"/>, with
    /// lookup-info / <c>Episode.Series</c> fallbacks. Never throws — a missing
    /// series leaves the id null (the fit evaluator then reports NoLibraryFile).
    /// </summary>
    private string? TryGetSeriesTmdbId(Episode episode)
    {
        try
        {
            var seriesId = episode.SeriesId;
            if (seriesId != Guid.Empty)
            {
                var series = _libraryManager.GetItemById(seriesId);
                if (TryGetTmdb(series?.ProviderIds, out var tmdb))
                {
                    return tmdb;
                }
            }
        }
        catch
        {
            // Best-effort series resolution.
        }

        try
        {
            if (episode.GetLookupInfo() is EpisodeInfo info
                && TryGetTmdb(info.SeriesProviderIds, out var tmdb))
            {
                return tmdb;
            }
        }
        catch
        {
            // Best-effort series resolution.
        }

        try
        {
            if (TryGetTmdb(episode.Series?.ProviderIds, out var tmdb))
            {
                return tmdb;
            }
        }
        catch
        {
            // Best-effort series resolution.
        }

        return null;
    }

    private static bool TryGetTmdb(IEnumerable<KeyValuePair<string, string>>? ids, out string? tmdb)
    {
        if (ids is not null)
        {
            foreach (var pair in ids)
            {
                if (string.Equals(pair.Key, "Tmdb", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    tmdb = pair.Value;
                    return true;
                }
            }
        }

        tmdb = null;
        return false;
    }
}
