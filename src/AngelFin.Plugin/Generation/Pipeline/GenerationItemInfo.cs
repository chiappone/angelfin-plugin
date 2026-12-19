using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// Jellyfin-resolved item facts the pipeline needs (title for subtitle
/// acquisition, year/media type/runtime for the draft, and the item id the
/// trickplay reader keys off). Adapter-implemented over ILibraryManager;
/// faked in tests.
/// </summary>
public sealed record GenerationItemInfo(
    string ItemId,
    string Title,
    int? Year,
    string MediaType,
    long? RuntimeMs,
    IReadOnlyDictionary<string, string>? ProviderIds = null,
    string? SeriesTitle = null,
    long? SeriesTmdbId = null,
    int? SeriesYear = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? SeriesImdbId = null);

/// <summary>
/// Resolves a generation job's item id into <see cref="GenerationItemInfo"/>.
/// Returns null when the item no longer exists (job fails with a clear
/// message rather than throwing).
/// </summary>
public interface IGenerationItemProvisioner
{
    GenerationItemInfo? Resolve(string itemId);
}
