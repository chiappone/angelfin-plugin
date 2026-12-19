using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Lifecycle of a series generation batch (series filters wave 1). A batch
/// fans out one standard per-episode pipeline job per in-scope library
/// episode; its status is a roll-up of those child jobs.
/// </summary>
public enum SeriesBatchStatus
{
    /// <summary>At least one child job is queued (no child running yet).</summary>
    Queued,

    /// <summary>At least one child job is running.</summary>
    Running,

    /// <summary>Every child job completed.</summary>
    Completed,

    /// <summary>At least one child job completed and at least one did not.</summary>
    Partial,

    /// <summary>No child job completed (failed/cancelled/missing children).</summary>
    Failed
}

/// <summary>
/// One episode entry in a <see cref="SeriesGenerationBatch"/>: the library
/// episode it covers and the per-episode pipeline job that was enqueued (or
/// reused) for it.
/// </summary>
public sealed record SeriesBatchEpisode(
    string EpisodeItemId,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeTitle,
    string JobId,
    bool Reused);

/// <summary>
/// A series generation batch: one series, its discovered in-scope episodes
/// and the per-episode generation jobs fanned out for them. Fields after
/// <see cref="Episodes"/> are reserved for Wave-2 batch assembly/deploy/
/// publish and stay null in Wave 1.
/// </summary>
public sealed record SeriesGenerationBatch(
    string BatchId,
    string SeriesItemId,
    string SeriesTitle,
    long? SeriesTmdbId,
    int? SeriesYear,
    IReadOnlyList<int>? SeasonScope,
    SeriesBatchStatus Status,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? UpdatedUtc,
    IReadOnlyList<SeriesBatchEpisode> Episodes,
    string? SeriesDraftPath = null,
    string? LocalFilterId = null,
    string? LocalDeployError = null,
    string? CommunityFilterId = null,
    string? CommunityRevisionId = null,
    int? CommunityRevision = null,
    string? CommunityStatus = null,
    string? CommunityIngestError = null,
    string? CommunityEvidenceError = null,
    string? AssemblyError = null);
