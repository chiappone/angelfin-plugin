using System;
using System.Collections.Generic;
using System.Globalization;
using AngelFin.Plugin.Generation.Pipeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// Jellyfin adapter for <see cref="IGenerationItemProvisioner"/>: resolves a
/// generation job's item id against <c>ILibraryManager</c> and maps the fields
/// the pipeline needs. Item ids are the "N" GUID format used by
/// LibraryInventory/JellyfinLibrarySource.
/// </summary>
public sealed class JellyfinGenerationItemProvisioner : IGenerationItemProvisioner
{
    private readonly ILibraryManager _libraryManager;

    public JellyfinGenerationItemProvisioner(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
    }

    public GenerationItemInfo? Resolve(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParseExact(itemId, "N", out var guid))
        {
            // Tolerate dashed/full GUID form too.
            if (!Guid.TryParse(itemId, out guid))
            {
                return null;
            }
        }

        var item = _libraryManager.GetItemById(guid) as BaseItem;
        if (item is null)
        {
            return null;
        }

        string? seriesTitle = null;
        long? seriesTmdbId = null;
        int? seriesYear = null;
        int? seasonNumber = null;
        int? episodeNumber = null;
        string? seriesImdbId = null;

        if (item is Episode ep)
        {
            seasonNumber = ep.ParentIndexNumber;
            episodeNumber = ep.IndexNumber;

            try
            {
                Series? series = null;
                if (ep.SeriesId != Guid.Empty)
                {
                    series = _libraryManager.GetItemById(ep.SeriesId) as Series;
                }

                series ??= ep.Series;
                if (series is not null)
                {
                    seriesTitle = series.Name;
                    seriesYear = series.ProductionYear;
                    seriesTmdbId = ParsePositiveLong(LookupProviderId(series.ProviderIds, "Tmdb", "TmdbId"));
                    seriesImdbId = LookupProviderId(series.ProviderIds, "Imdb");
                }
            }
            catch
            {
                // Series resolution is best-effort: an episode still produces a
                // valid item info with its own coordinates when the series item
                // cannot be resolved.
            }
        }
        else
        {
            // Non-episode (movie) items leave every series/episode field null.
            seasonNumber = null;
            episodeNumber = null;
        }

        return new GenerationItemInfo(
            ItemId: item.Id.ToString("N"),
            Title: item.Name ?? string.Empty,
            Year: item.ProductionYear,
            // Jellyfin Series entities report MediaType.Unknown (not "Series"),
            // so map them to the logical type name the Series guard expects.
            MediaType: item is Series ? "Series" : item.MediaType.ToString(),
            RuntimeMs: item.RunTimeTicks is { } ticks ? ticks / TimeSpan.TicksPerMillisecond : null,
            ProviderIds: item.ProviderIds is { } ids
                ? new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                    new System.Collections.Generic.Dictionary<string, string>(ids))
                : null,
            SeriesTitle: seriesTitle,
            SeriesTmdbId: seriesTmdbId,
            SeriesYear: seriesYear,
            SeasonNumber: seasonNumber,
            EpisodeNumber: episodeNumber,
            SeriesImdbId: seriesImdbId);
    }

    private static string? LookupProviderId(IReadOnlyDictionary<string, string>? ids, params string[] keys)
    {
        if (ids is null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            foreach (var pair in ids)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(pair.Value))
                {
                    return pair.Value.Trim();
                }
            }
        }

        return null;
    }

    private static long? ParsePositiveLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
}
