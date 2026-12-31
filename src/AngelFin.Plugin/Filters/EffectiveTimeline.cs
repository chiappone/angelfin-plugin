using System.Collections.Generic;

namespace AngelFin.Plugin.Filters;

/// <summary>
/// Pure helper that projects a schema-v3 series document + matched episode block
/// onto a movie-shaped <see cref="FilterDocument"/> for enforcement
/// (series filters contract §1.2). The result keeps the series identity
/// (FilterId/RevisionId/Revision/Work/Meta) and takes Edition/Coverage/Entries
/// from the episode; Episodes is null so downstream compilers treat it as a
/// plain timeline.
/// </summary>
public static class EffectiveTimeline
{
    /// <summary>v3 series document + matched episode block -> a movie-shaped FilterDocument.</summary>
    public static FilterDocument ForEpisode(FilterDocument document, FilterEpisode episode) => new()
    {
        SchemaVersion = document.SchemaVersion,
        FilterId = document.FilterId,
        RevisionId = document.RevisionId,
        Revision = document.Revision,
        Work = document.Work,
        Edition = episode.Edition ?? new EditionInfo(),
        Coverage = episode.Coverage,
        Entries = episode.Entries ?? new List<FilterEntry>(),
        Episodes = null,
        // Wave 4: per-episode synchronization fingerprint rides on the episode
        // block; project it onto the movie-shaped timeline Meta (new FilterMeta,
        // never mutating the series document's Meta).
        Meta = episode.Synchronization is null
            ? document.Meta
            : CloneMetaWithSynchronization(document.Meta, episode.Synchronization)
    };

    private static FilterMeta CloneMetaWithSynchronization(
        FilterMeta? source, FilterSynchronizationFingerprint synchronization) => new()
    {
        Label = source?.Label,
        Description = source?.Description,
        Language = source?.Language,
        License = source?.License,
        Counts = source?.Counts,
        Method = source?.Method,
        FilteredContentSummary = source?.FilteredContentSummary,
        GeneratedBy = source?.GeneratedBy,
        Analysis = source?.Analysis,
        Synchronization = synchronization
    };

    /// <summary>True when the document is a v3 series document carrying at least one episode block.</summary>
    public static bool IsSeriesDocument(FilterDocument document) =>
        document is not null && document.Episodes is { Count: > 0 };
}
