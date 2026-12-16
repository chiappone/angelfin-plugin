using System;
using System.Collections.Generic;
using AngelFin.Plugin.Generation.Config;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>Lifecycle of a generation job (spec §6.1).</summary>
public enum GenerationJobStatus
{
    /// <summary>Persisted, waiting for the runner task to pick it up.</summary>
    Queued,

    /// <summary>Currently being executed by the runner.</summary>
    Running,

    /// <summary>Pipeline finished and the draft was recorded. Re-submission of an identical job is a no-op.</summary>
    Completed,

    /// <summary>Explicitly cancelled; no draft was imported. Stage state stays persisted for resume.</summary>
    Cancelled,

    /// <summary>Pipeline failed; stage state stays persisted for diagnosis/retry.</summary>
    Failed
}

/// <summary>Status of one pipeline stage within a job.</summary>
public enum GenerationStageStatus
{
    Pending,

    /// <summary>Stage finished and its result was checkpointed — a restart resumes after this stage.</summary>
    Completed,

    Cancelled
}

/// <summary>
/// What the plugin queues when generation is enabled (spec §6.1 step 2): the
/// media source, its edition information and the requested categories.
/// <see cref="ForceRegenerate"/> bypasses the completed-job dedupe so a movie
/// that already has a filter can be re-generated (an explicit regeneration
/// request); queued/running jobs still dedupe either way.
/// </summary>
public sealed record GenerationJobRequest(
    string ItemId,
    string? EditionInfo,
    IReadOnlyList<string> RequestedCategories,
    bool ForceRegenerate = false);

/// <summary>Persisted state of one pipeline stage inside a job.</summary>
public sealed record GenerationStageState(
    string StageId,
    GenerationStageStatus Status,
    string? Detail,
    DateTimeOffset? UpdatedUtc);

/// <summary>
/// A queued/in-progress/finished generation job. The whole job — including
/// per-stage state — is persisted to <c>data/angelfin/generation/jobs.json</c>
/// after every stage so an interrupted job resumes from its last completed
/// stage after a Jellyfin restart (spec §6.1: "A Jellyfin restart resumes an
/// interrupted job from its persisted stage state").
/// </summary>
public sealed record GenerationJob(
    string JobId,
    string ItemId,
    string? EditionInfo,
    IReadOnlyList<string> RequestedCategories,

    /// <summary>Dedupe/idempotency key: hash of media source + categories + pipeline configuration fingerprint.</summary>
    string DedupeKey,
    GenerationJobStatus Status,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? UpdatedUtc,
    IReadOnlyList<GenerationStageState> Stages,

    /// <summary>Draft produced by the pipeline — set only when the final stage completed; never set for cancelled jobs.</summary>
    string? DraftPath,

    /// <summary>
    /// Community ingest (PLG-105, legacy): registry draft id returned by
    /// POST api/registry/v1/ingest — only set by the pre-auto-publish flow
    /// (jobs persisted before the flow changed). The current runner publishes
    /// instead of ingesting and leaves this null. Kept so persisted jobs.json
    /// entries still deserialize.
    /// </summary>
    string? CommunityDraftId = null,

    /// <summary>
    /// Community auto-publish: filter chain id created for the published
    /// draft (POST api/registry/v1/filters, via:"plugin" — lands
    /// PENDING_REVIEW). Null = not yet published / publish not attempted.
    /// </summary>
    string? CommunityFilterId = null,

    /// <summary>Community auto-publish: revision id of the published revision.</summary>
    string? CommunityRevisionId = null,

    /// <summary>Community auto-publish: revision number of the published revision.</summary>
    int? CommunityRevision = null,

    /// <summary>Community auto-publish: registry status of the publication (e.g. PENDING_REVIEW).</summary>
    string? CommunityStatus = null,

    /// <summary>
    /// Community auto-publish: non-null when publishing was attempted but
    /// failed — the generation job itself still completes (publish never
    /// fails a job); the manual Publish action can retry.
    /// </summary>
    string? CommunityIngestError = null,

    /// <summary>Community auto-publish: when the draft was successfully published (UTC).</summary>
    DateTimeOffset? CommunityIngestedUtc = null,

    /// <summary>
    /// Community reviewer evidence: non-null when uploading the cropped
    /// trickplay evidence frames failed. Evidence is best-effort — its upload
    /// never fails the job or the publication.
    /// </summary>
    string? CommunityEvidenceError = null,

    /// <summary>
    /// Local auto-deploy: filterId of the filter document written into the
    /// plugin's filter data directory when the job completed (the draft is
    /// published locally as a filter). Null when no deploy was attempted,
    /// e.g. local deploy is unavailable for the job.
    /// </summary>
    string? LocalFilterId = null,

    /// <summary>
    /// Local auto-deploy: non-null when the local deployment was attempted but
    /// failed — the generation job itself still completes (deploy never fails
    /// a job).
    /// </summary>
    string? LocalDeployError = null);

/// <summary>One stage of the generation pipeline, as described by the pipeline itself.</summary>
public sealed record GenerationStageDescriptor(string StageId, string DisplayName);

/// <summary>
/// Inputs handed to the pipeline for one stage execution. Completed stages
/// are surfaced so a resuming pipeline can rebuild in-memory state from
/// persisted stage results; the working directory is the job's private
/// scratch/draft area under the plugin data path.
/// </summary>
public sealed record GenerationStageContext(
    GenerationJob Job,
    GenerationConfig Config,
    GenerationStageDescriptor Stage,
    IReadOnlyDictionary<string, GenerationStageState> CompletedStages,
    string WorkingDirectory);

/// <summary>Result of one pipeline stage.</summary>
public sealed record GenerationStageOutcome(
    bool Succeeded,

    /// <summary>Human-readable stage detail (dashboard progress detail / failure reason).</summary>
    string? Detail = null,

    /// <summary>
    /// Path of the assembled draft. Only meaningful on the pipeline's final
    /// stage; the runner records it on the job (and marks the job completed)
    /// only after the final stage succeeds — so a cancelled job can never
    /// carry a partial draft.
    /// </summary>
    string? DraftPath = null);

/// <summary>
/// Narrow abstraction over the (future) generation pipeline port (PLG-100,
/// spec §6.1): the runner drives the pipeline stage by stage so it can
/// checkpoint state, resume after restarts, cancel cleanly and surface stage
/// progress on the dashboard — none of which the pipeline has to know about.
/// </summary>
public interface IGenerationPipeline
{
    /// <summary>
    /// Stable fingerprint of the pipeline *configuration* (enabled paths,
    /// toggles, category scope, model). Two jobs with different fingerprints
    /// are different jobs even for the same media source — idempotency is per
    /// media source + requested categories + pipeline configuration.
    /// </summary>
    string ConfigurationFingerprint { get; }

    /// <summary>Ordered stages the runner drives. Empty pipelines are rejected at job start.</summary>
    IReadOnlyList<GenerationStageDescriptor> Stages { get; }

    /// <summary>
    /// Executes one stage. Must honour <paramref name="cancellationToken"/>;
    /// an <see cref="OperationCanceledException"/> checkpoints the job for
    /// resume and never imports a draft.
    /// </summary>
    Task<GenerationStageOutcome> ExecuteStageAsync(
        GenerationStageContext context,
        CancellationToken cancellationToken);
}
