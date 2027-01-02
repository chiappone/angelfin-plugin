using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Security;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// PLG-106: the scheduled-task execution shell around the (future) generation
/// pipeline (spec §6.1). Drains the persisted
/// <see cref="GenerationJobQueue"/> and drives the registered
/// <see cref="IGenerationPipeline"/> stage by stage:
///
/// <list type="bullet">
/// <item><description>Serialized (concurrency 1) via the shared <see cref="PluginTaskSerializationGate"/>
/// and idle priority — both inherited from <see cref="ScheduledTaskAdapter"/>.</description></item>
/// <item><description>Resumable: every completed stage is checkpointed to the job store, so a
/// Jellyfin restart resumes from the persisted stage state.</description></item>
/// <item><description>Cancellable: cancellation propagates to the pipeline, stage state stays
/// persisted and no draft is ever imported for a cancelled job.</description></item>
/// <item><description>Self-healing: a job persisted as <see cref="GenerationJobStatus.Running"/>
/// with no active runner (an unclean shutdown or a cancellation observed
/// BETWEEN stages leaves it stranded that way in the job store) is re-queued
/// at the start of every tick and resumes from its checkpointed stage state.</description></item>
/// <item><description>Idempotent per media source + requested categories + pipeline configuration
/// (dedupe lives in <see cref="GenerationJobQueue"/>).</description></item>
/// <item><description>Stage progress (percent + stage detail) is surfaced through the
/// <see cref="PluginTaskProgressRegistry"/> (PLG-025 dashboard).</description></item>
/// </list>
///
/// The pipeline itself is ported separately (PLG-100); this task only drives
/// the <see cref="IGenerationPipeline"/> abstraction.
/// </summary>
public sealed class GenerationRunnerTask : IPluginScheduledTask
{
    public const string TaskKey = "AngelFinGenerationRunner";

    private readonly GenerationJobQueue _queue;
    private readonly IGenerationPipeline _pipeline;
    private readonly IGenerationConfigStore _configStore;
    private readonly ITimeProvider _time;
    private readonly PluginTaskProgressRegistry _progressRegistry;
    private readonly string _dataDirectory;
    private readonly ILogger _logger;

    /// <summary>
    /// PLG-105: resolves a Community draft client when the registry URL + token
    /// are configured, null in local-only mode (no outbound call is ever made).
    /// May be null entirely (e.g. tests) — same as local-only.
    /// </summary>
    private readonly Func<ICommunityDraftClient?>? _communityClientFactory;
    private readonly IGenerationItemProvisioner? _itemProvisioner;

    /// <summary>
    /// PLG-053-style publish scope gate for the auto-publish: resolves the
    /// configured device token (with its scope) when wired, null otherwise
    /// (tests) — a null resolver skips the gate, a wired resolver fails
    /// closed (no outbound call) on an absent or read-only token.
    /// </summary>
    private readonly Func<Security.DeviceToken?>? _publishTokenResolver;
    private readonly ICommunityPublicationStore? _publicationStore;

    /// <summary>
    /// Local auto-deploy: the plugin's filter data directory
    /// (<c>&lt;dataPath&gt;/angelfin/filters</c>) or null when unknown — a null
    /// directory skips local deployment entirely (draft stays in the job
    /// directory only).
    /// </summary>
    private readonly string? _filterDataDirectory;
    private readonly GenerationDraftDeployer _deployer;

    /// <summary>
    /// Series generation batch store (series filters wave 1): when present,
    /// completed jobs that are children of a series batch defer their
    /// per-job local deploy / Community publish / evidence upload to Wave-2
    /// batch assembly, and non-terminal batches are rolled up from the queue
    /// state after each completed job and at the end of every tick. Null
    /// (legacy wiring/tests) keeps the pre-series behavior unchanged.
    /// </summary>
    private readonly SeriesGenerationBatchStore? _seriesBatches;

    public GenerationRunnerTask(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        IGenerationConfigStore configStore,
        ITimeProvider time,
        PluginTaskProgressRegistry progressRegistry,
        string dataDirectory,
        ILogger<GenerationRunnerTask> logger,
        Func<ICommunityDraftClient?>? communityClientFactory = null,
        IGenerationItemProvisioner? itemProvisioner = null,
        string? filterDataDirectory = null,
        Func<Security.DeviceToken?>? publishTokenResolver = null,
        ICommunityPublicationStore? publicationStore = null,
        SeriesGenerationBatchStore? seriesBatches = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _progressRegistry = progressRegistry ?? throw new ArgumentNullException(nameof(progressRegistry));
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _communityClientFactory = communityClientFactory;
        _itemProvisioner = itemProvisioner;
        _publishTokenResolver = publishTokenResolver;
        _publicationStore = publicationStore;
        _filterDataDirectory = filterDataDirectory;
        _seriesBatches = seriesBatches;
        _deployer = new GenerationDraftDeployer(logger);
    }

    public string Name => "Run AngelFin generation jobs";
    public string Key => TaskKey;
    public string Description =>
        "Runs queued generation jobs (wordlist/LLM/vision pipeline) for the AngelFin plugin. " +
        "Serialized and idle priority; completed filters are auto-published to the Community registry for review.";
    public string Category => "AngelFin";

    /// <summary>Run shortly after startup (drains interrupted jobs) and then poll the queue.</summary>
    public IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; } =
    [
        new PluginTaskTrigger(PluginTaskTriggerType.Startup),
        PluginTaskTrigger.Every(TimeSpan.FromMinutes(15))
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        // PLG-106 follow-up: this task is serialized (concurrency 1), so any
        // job persisted as Running at tick start has no active runner — an
        // unclean shutdown between stages (or a cancellation observed between
        // stages) strands it as Running, and DequeueNext alone would never
        // pick it up. Re-queue so the loop below resumes it from its
        // checkpointed stage state (first incomplete stage). Stage state and
        // dedupe are untouched: an actively executing job is still matched by
        // GenerationJobQueue.Enqueue.
        var recovered = _queue.RequeueRunningJobs();
        if (recovered > 0)
        {
            _logger.LogInformation(
                "AngelFin generation runner recovered {Count} stranded Running job(s); resuming from persisted stage state.",
                recovered);
        }

        var jobsRun = 0;
        try
        {
            while (_queue.DequeueNext() is { } job)
            {
                cancellationToken.ThrowIfCancellationRequested();
                jobsRun++;
                await RunJobAsync(job, progress, cancellationToken).ConfigureAwait(false);
                await ReconcileBatchesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Roll up series batches and finalize completed/partial batches
            // after the drain loop (and after every completed child above),
            // including ticks that dequeued nothing.
            await ReconcileBatchesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (jobsRun == 0)
        {
            progress.Report(100);
        }
        else
        {
            _logger.LogInformation(
                "AngelFin generation runner processed {Count} job(s) this tick.",
                jobsRun);
        }
    }

    private async Task RunJobAsync(GenerationJob job, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var stages = _pipeline.Stages;
        if (stages.Count == 0)
        {
            Fail(job, "generation pipeline exposes no stages");
            return;
        }

        var workDir = Path.Combine(_dataDirectory, "jobs", job.JobId);
        var config = _configStore.Get();

        // Resume state: stages already checkpointed as Completed are skipped;
        // the job's persisted stage list is authoritative across restarts.
        // Persisted stage ids that no longer exist in the pipeline (pipeline
        // shape changed under a queued job) restart the job from stage 1.
        var persistedStages = job.Stages.ToDictionary(s => s.StageId, StringComparer.Ordinal);
        var completed = new List<GenerationStageState>();
        var current = job;
        var pipelineStageIds = stages.Select(s => s.StageId).ToList();

        if (persistedStages.Keys.Any(id => !pipelineStageIds.Contains(id)))
        {
            _logger.LogWarning(
                "AngelFin generation job {Job}: persisted stage state does not match pipeline stages; restarting job from stage 1.",
                job.JobId);
            persistedStages = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        }

        var resolvedTitle = _itemProvisioner?.Resolve(job.ItemId)?.Title ?? job.EditionInfo ?? job.ItemId;
        GenerationLiveStatus.Shared.StartJob(job.JobId, resolvedTitle, stages.Count);

        _logger.LogInformation(
            "AngelFin generation job {Job} for item {Item} starting at stage {Stage} of {Total} (pipeline {Fingerprint}).",
            job.JobId,
            job.ItemId,
            completed.Count + 1,
            stages.Count,
            _pipeline.ConfigurationFingerprint);

        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            cancellationToken.ThrowIfCancellationRequested();

            if (persistedStages.TryGetValue(stage.StageId, out var existing) &&
                existing.Status == GenerationStageStatus.Completed)
            {
                completed.Add(existing);
                ReportStageProgress(progress, completed.Count, stages.Count, $"{stage.DisplayName} (already complete)");
                continue;
            }

            GenerationLiveStatus.Shared.StartStage(i + 1, stage.StageId, stage.DisplayName);
            ReportStageProgress(progress, completed.Count, stages.Count, stage.DisplayName);

            GenerationStageOutcome outcome;
            try
            {
                outcome = await _pipeline.ExecuteStageAsync(
                    new GenerationStageContext(current, config, stage, CompletedDictionary(completed), workDir),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Caller cancelled (task shutdown / user cancel): checkpoint
                // the completed stages and re-queue the job so the next run
                // resumes from persisted stage state. An
                // OperationCanceledException that arrives while the caller
                // token is NOT cancelled is an internal stage abort (e.g. an
                // HTTP timeout) and falls through to the failure handler
                // below instead of re-queueing forever.
                var resumed = current with
                {
                    Status = GenerationJobStatus.Queued,
                    Stages = [.. completed],
                    DraftPath = null,
                    UpdatedUtc = _time.UtcNow
                };
                _queue.Update(resumed);
                GenerationLiveStatus.Shared.CompleteJob("cancelled", $"Cancelled at stage '{stage.DisplayName}' (will resume later).");
                _progressRegistry.Cancelled(Key, $"Job {job.JobId} cancelled at stage '{stage.StageId}'");
                ReportStageProgress(progress, completed.Count, stages.Count, $"{stage.DisplayName} (cancelled)");
                _logger.LogInformation(
                    "AngelFin generation job {Job} cancelled at stage '{Stage}' ({Done}/{Total} complete); state persisted for resume.",
                    job.JobId,
                    stage.StageId,
                    completed.Count,
                    stages.Count);
                throw;
            }
            catch (Exception ex)
            {
                var failed = current with
                {
                    Status = GenerationJobStatus.Failed,
                    Stages = [.. completed, new GenerationStageState(stage.StageId, GenerationStageStatus.Cancelled, ex.Message, _time.UtcNow)],
                    UpdatedUtc = _time.UtcNow
                };
                _queue.Update(failed);
                GenerationLiveStatus.Shared.CompleteJob("failed", $"Failed at '{stage.DisplayName}': {ex.Message}");
                _progressRegistry.Report(Key, Percent(completed.Count, stages.Count), $"Job {job.JobId} failed at '{stage.StageId}': {ex.Message}");
                _logger.LogError(ex, "AngelFin generation job {Job} failed at stage '{Stage}'.", job.JobId, stage.StageId);
                return;
            }

            if (!outcome.Succeeded)
            {
                var detail = outcome.Detail ?? "stage reported failure";
                var failed = current with
                {
                    Status = GenerationJobStatus.Failed,
                    Stages = [.. completed, new GenerationStageState(stage.StageId, GenerationStageStatus.Cancelled, detail, _time.UtcNow)],
                    UpdatedUtc = _time.UtcNow
                };
                _queue.Update(failed);
                GenerationLiveStatus.Shared.CompleteJob("failed", $"Failed at '{stage.DisplayName}': {detail}");
                _progressRegistry.Report(Key, Percent(completed.Count, stages.Count), $"Job {job.JobId} failed at '{stage.StageId}': {detail}");
                _logger.LogWarning("AngelFin generation job {Job} failed at stage '{Stage}': {Detail}", job.JobId, stage.StageId, detail);
                return;
            }

            completed.Add(new GenerationStageState(stage.StageId, GenerationStageStatus.Completed, outcome.Detail, _time.UtcNow));
            GenerationLiveStatus.Shared.Log($"{stage.DisplayName}: {outcome.Detail ?? "done"}");
            var isFinalStage = i == stages.Count - 1;

            // Checkpoint after every stage — this is what makes a restart
            // mid-job resume instead of re-running completed work.
            current = current with
            {
                Stages = [.. completed],
                UpdatedUtc = _time.UtcNow,
                Status = isFinalStage && outcome.DraftPath is not null
                    ? GenerationJobStatus.Completed
                    : GenerationJobStatus.Running,
                DraftPath = isFinalStage ? outcome.DraftPath : current.DraftPath
            };
            _queue.Update(current);

            if (isFinalStage)
            {
                if (outcome.DraftPath is null)
                {
                    Fail(current, "pipeline finished without producing a draft");
                    return;
                }

                ReportStageProgress(progress, stages.Count, stages.Count, "completed");
                GenerationLiveStatus.Shared.CompleteJob("completed", $"Completed: {outcome.Detail ?? "draft ready"}");
                _logger.LogInformation(
                    "AngelFin generation job {Job} completed; draft at {Draft}.",
                    job.JobId,
                    outcome.DraftPath);

                if (_seriesBatches?.FindByChildJobId(job.JobId) is not null)
                {
                    // Series batch child job: its draft is a per-episode
                    // intermediate consumed by Wave-2 batch assembly — skip the
                    // per-job local deploy, Community publish and evidence
                    // upload (assembly owns those for series batches).
                    _logger.LogInformation(
                        "AngelFin series batch child job {JobId} completed — deferring deploy/publish to batch assembly",
                        job.JobId);
                    return;
                }

                // Local auto-deploy: publish the finished draft into the
                // plugin's filter data directory so it appears in the Filters
                // list immediately. Never fails the job — failures are logged
                // and recorded on the job record.
                DeployDraftLocally(current, outcome.DraftPath);

                // Community auto-publish: the completed draft is published to
                // the Community registry for review (PENDING_REVIEW) as part
                // of the flow — publishing is not an optional extra step.
                // Never fails the job — failures are logged and recorded on
                // the job record so the manual Publish action can retry.
                await PublishDraftToCommunityAsync(current, config, outcome.DraftPath, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Rolls up every non-terminal series generation batch from the persisted
    /// queue job states, then runs the finalize gate: Completed/Partial batches
    /// that are not finalized yet are assembled/deployed/published into a
    /// series filter document; Failed batches that are not finalized get a
    /// terminal <see cref="SeriesGenerationBatch.AssemblyError"/> so a later
    /// tick never retries assembly. No-op when no batch store is wired.
    /// Best-effort: a reconciliation failure must never fail the runner tick.
    /// </summary>
    private async Task ReconcileBatchesAsync(CancellationToken cancellationToken)
    {
        if (_seriesBatches is null)
        {
            return;
        }

        try
        {
            var jobs = _queue.Jobs;
            foreach (var snapshot in _seriesBatches.Batches.ToList())
            {
                var batch = snapshot;
                if (batch.Status is not (SeriesBatchStatus.Completed or SeriesBatchStatus.Partial or SeriesBatchStatus.Failed))
                {
                    var rolled = SeriesGenerationBatchStore.RollUp(jobs, batch.Episodes, batch.BatchId);
                    if (rolled == batch.Status)
                    {
                        continue;
                    }

                    batch = batch with { Status = rolled, UpdatedUtc = _time.UtcNow };
                    _seriesBatches.Upsert(batch);
                    _logger.LogInformation(
                        "AngelFin series batch {BatchId} status -> {Status}",
                        batch.BatchId,
                        rolled);
                }

                if (batch.Status is SeriesBatchStatus.Completed or SeriesBatchStatus.Partial)
                {
                    if (!IsFinalized(batch))
                    {
                        await FinalizeBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (batch.Status == SeriesBatchStatus.Failed && !IsFinalized(batch))
                {
                    _seriesBatches.Upsert(batch with
                    {
                        AssemblyError = "no episode drafts completed",
                        UpdatedUtc = _time.UtcNow
                    });
                    _logger.LogInformation(
                        "AngelFin series batch {BatchId} failed with no usable episode drafts.",
                        batch.BatchId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin series batch reconciliation failed.");
        }
    }

    /// <summary>
    /// A batch is finalized (terminal, never retried automatically) once any
    /// assembly / deploy / publish outcome is recorded on it: a successful
    /// finalize always sets <see cref="SeriesGenerationBatch.SeriesDraftPath"/>
    /// (so it stays terminal) and a failed publish sets
    /// <see cref="SeriesGenerationBatch.CommunityIngestError"/>.
    /// <see cref="SeriesGenerationBatch.CommunityFilterId"/> is deliberately NOT
    /// part of this check: it lets an operator re-finalize a completed batch by
    /// clearing the draft/deploy/error fields while keeping the chain id, which
    /// republishes a REVISION to the SAME chain (see FinalizeBatchAsync).
    /// </summary>
    private static bool IsFinalized(SeriesGenerationBatch batch) =>
        batch.SeriesDraftPath is not null
        || batch.LocalFilterId is not null
        || batch.LocalDeployError is not null
        || batch.CommunityIngestError is not null
        || batch.AssemblyError is not null;

    /// <summary>
    /// Assembles a terminal (Completed/Partial) series batch into ONE
    /// schemaVersion 3 series document, writes it under
    /// <c>&lt;dataDirectory&gt;/series-drafts/{batchId}/series-draft.json</c>,
    /// optionally deploys it locally, publishes it to the Community registry
    /// (a REVISION of THIS batch's own chain when it already carries a
    /// CommunityFilterId — an operational re-finalize; otherwise a REVISION of
    /// the most recent other batch's chain of the same series; a NEW chain
    /// only when neither exists), and records every outcome on the batch.
    /// Never throws into the runner loop.
    /// </summary>
    private async Task FinalizeBatchAsync(SeriesGenerationBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            var all = _seriesBatches!.Batches
                .Where(b => b is not null && SeriesDraftAssembler.SameSeriesItemId(b.SeriesItemId, batch.SeriesItemId))
                .ToList();

            var res = SeriesDraftAssembler.Assemble(batch, all, _queue.Jobs, _itemProvisioner, _time.UtcNow);
            if (!res.Ok)
            {
                var detail = res.Error ?? "series draft assembly failed";
                _seriesBatches!.Upsert(batch with { AssemblyError = detail, UpdatedUtc = _time.UtcNow });
                _logger.LogWarning(
                    "AngelFin series batch {BatchId} assembly failed: {Detail}",
                    batch.BatchId,
                    detail);
                return;
            }

            if (res.Notes is { Count: > 0 })
            {
                foreach (var note in res.Notes)
                {
                    _logger.LogInformation(
                        "AngelFin series batch {BatchId}: {Note}",
                        batch.BatchId,
                        note);
                }
            }

            var draftDir = Path.Combine(_dataDirectory, "series-drafts", batch.BatchId);
            var draftPath = Path.Combine(draftDir, "series-draft.json");
            try
            {
                Directory.CreateDirectory(draftDir);
                File.WriteAllText(draftPath, res.DraftJson!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                var detail = $"could not write series draft: {ex.Message}";
                _seriesBatches!.Upsert(batch with { AssemblyError = detail, UpdatedUtc = _time.UtcNow });
                _logger.LogWarning(
                    "AngelFin series batch {BatchId} assembly failed: {Detail}",
                    batch.BatchId,
                    detail);
                return;
            }

            var seriesItem = _itemProvisioner?.Resolve(batch.SeriesItemId);

            // Local deploy: only when the filter data directory is configured
            // (a null directory skips deploy silently, like the movie path).
            string? localFilterId = null;
            string? localDeployError = null;
            if (_filterDataDirectory is not null)
            {
                var deploy = _deployer.DeploySeries(res.DraftJson!, _filterDataDirectory, seriesItem);
                if (deploy.Ok && deploy.FilterId is not null)
                {
                    localFilterId = deploy.FilterId;
                    localDeployError = null;
                    _logger.LogInformation(
                        "AngelFin series batch {BatchId}: series draft deployed locally as filter {FilterId} ({File}).",
                        batch.BatchId,
                        deploy.FilterId,
                        deploy.FileName);

                    // New series filter deployed: best-effort tagline reconcile.
                    Api.AngelFinRuntime.ReconcileTaglinesBestEffort();
                }
                else
                {
                    localDeployError = deploy.Error ?? "local deployment failed";
                    _logger.LogWarning(
                        "AngelFin series batch {BatchId}: local filter deployment failed ({Detail}); batch stays {Status} and the draft remains on disk.",
                        batch.BatchId,
                        localDeployError,
                        batch.Status);
                }
            }
            else
            {
                _logger.LogInformation(
                    "AngelFin series batch {BatchId}: series draft NOT deployed locally — no filter data directory configured.",
                    batch.BatchId);
            }

            string? communityFilterId = null;
            string? communityRevisionId = null;
            int? communityRevision = null;
            string? communityStatus = null;
            string? communityIngestError = null;
            string? communityEvidenceError = null;

            var client = _communityClientFactory?.Invoke();
            if (client is null)
            {
                communityIngestError = "community registry not configured (URL/token missing) — series filter not published";
                _logger.LogWarning(
                    "AngelFin series batch {BatchId}: series filter NOT published to Community ({Detail}); batch stays {Status}.",
                    batch.BatchId,
                    communityIngestError,
                    batch.Status);
            }
            else
            {
                var gateBlocked = false;
                if (_publishTokenResolver is not null)
                {
                    try
                    {
                        ScopeGate.Require(_publishTokenResolver.Invoke(), TokenScope.Publish);
                    }
                    catch (DeviceTokenUnauthorizedException ex)
                    {
                        communityIngestError = $"publish blocked (fail closed): {ex.Message} — no request was sent";
                        _logger.LogWarning(
                            "AngelFin series batch {BatchId}: Community publish skipped ({Detail}); batch stays {Status}.",
                            batch.BatchId,
                            communityIngestError,
                            batch.Status);
                        gateBlocked = true;
                    }
                }

                if (!gateBlocked)
                {
                    // One registry chain per series. A batch that ALREADY has
                    // a CommunityFilterId is being re-finalized (an operator
                    // cleared its draft/deploy/error fields while keeping the
                    // chain id): publish a REVISION to ITS OWN chain.
                    // Otherwise target the most recent OTHER batch of the
                    // same series with a chain id; only with no prior at all
                    // publish a NEW chain.
                    var prior = !string.IsNullOrWhiteSpace(batch.CommunityFilterId)
                        ? batch
                        : _seriesBatches!.Batches
                            .Where(b => b is not null
                                        && !string.Equals(b.BatchId, batch.BatchId, StringComparison.Ordinal)
                                        && SeriesDraftAssembler.SameSeriesItemId(b.SeriesItemId, batch.SeriesItemId)
                                        && !string.IsNullOrWhiteSpace(b.CommunityFilterId))
                            .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
                            .ThenByDescending(b => b.BatchId, StringComparer.Ordinal)
                            .FirstOrDefault();

                    if (!CommunityIngestMapper.TryBuildSeriesIngestDocument(
                            res.DraftJson!,
                            seriesItem,
                            out var publishJson,
                            out var mapError,
                            filterIdOverride: prior?.CommunityFilterId))
                    {
                        communityIngestError = mapError;
                        _logger.LogWarning(
                            "AngelFin series batch {BatchId}: Community publish skipped ({Detail}); batch stays {Status}.",
                            batch.BatchId,
                            mapError,
                            batch.Status);
                    }
                    else
                    {
                        try
                        {
                            var result = prior is not null
                                ? await client.PublishRevisionAsync(prior.CommunityFilterId!, publishJson, cancellationToken)
                                    .ConfigureAwait(false)
                                : await client.PublishFilterAsync(publishJson, cancellationToken)
                                    .ConfigureAwait(false);

                            // Same publication-store record as the movie path; a
                            // persistence failure never fails the publish itself.
                            if (!string.IsNullOrWhiteSpace(result.FilterId) || !string.IsNullOrWhiteSpace(result.RevisionId))
                            {
                                try
                                {
                                    _publicationStore?.Record(new CommunityPublication(
                                        result.FilterId ?? string.Empty,
                                        result.RevisionId,
                                        result.Revision,
                                        result.ETag,
                                        _time.UtcNow,
                                        result.Status));
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    _logger.LogWarning(
                                        ex,
                                        "AngelFin series batch {BatchId}: publication identity could not be recorded locally.",
                                        batch.BatchId);
                                }
                            }

                            communityFilterId = result.FilterId;
                            communityRevisionId = result.RevisionId;
                            communityRevision = result.Revision;
                            communityStatus = result.Status;
                            communityIngestError = null;
                            _logger.LogInformation(
                                "AngelFin series batch {BatchId}: series draft published to Community (filterId={FilterId}, revisionId={RevisionId}, status={Status}).",
                                batch.BatchId,
                                result.FilterId,
                                result.RevisionId,
                                result.Status);

                            // Reviewer evidence upload: only PENDING_REVIEW
                            // publications carry evidence. Series evidence is
                            // tagged with per-episode coordinates, so frames
                            // are gathered from each included episode's
                            // child-job work directory (jobs/<JobId>, the same
                            // convention RunJobAsync uses). Best-effort: an
                            // upload failure is recorded on the batch and
                            // logged, never undoing the publication fields.
                            if (string.Equals(result.Status, "PENDING_REVIEW", StringComparison.OrdinalIgnoreCase) &&
                                res.EpisodeSources is not null)
                            {
                                var evidenceItems = new List<CommunityEvidenceUploadItem>();
                                foreach (var source in res.EpisodeSources)
                                {
                                    var sourceWorkDir = Path.Combine(_dataDirectory, "jobs", source.JobId);
                                    evidenceItems.AddRange(CommunityEvidenceUploader.LoadItems(
                                        sourceWorkDir, source.SeasonNumber, source.EpisodeNumber));
                                }

                                if (evidenceItems.Count > 0)
                                {
                                    var (uploaded, evidenceError) = await CommunityEvidenceUploader
                                        .TryUploadItemsAsync(
                                            client,
                                            result.FilterId ?? string.Empty,
                                            result.RevisionId ?? string.Empty,
                                            evidenceItems,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                    if (evidenceError is not null)
                                    {
                                        communityEvidenceError = evidenceError;
                                        _logger.LogWarning(
                                            "AngelFin series batch {BatchId}: evidence frame upload failed ({Detail}); batch stays {Status} and the publication stays recorded.",
                                            batch.BatchId,
                                            evidenceError,
                                            batch.Status);
                                    }
                                    else
                                    {
                                        communityEvidenceError = null;
                                        if (uploaded is > 0)
                                        {
                                            _logger.LogInformation(
                                                "uploaded {Count} evidence frame(s) for series revision {RevisionId}",
                                                uploaded.Value,
                                                result.RevisionId);
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or InvalidOperationException or JsonException)
                        {
                            communityIngestError = $"{ex.GetType().Name}: {ex.Message}";
                            _logger.LogWarning(
                                ex,
                                "AngelFin series batch {BatchId}: Community publish failed ({Detail}); batch stays {Status} and the draft remains on disk.",
                                batch.BatchId,
                                communityIngestError,
                                batch.Status);
                        }
                    }
                }
            }

            // One final upsert carrying ALL recorded outcomes from the latest
            // persisted batch record (so nothing another step wrote is wiped).
            var latest = _seriesBatches!.Get(batch.BatchId) ?? batch;
            _seriesBatches.Upsert(latest with
            {
                SeriesDraftPath = draftPath,
                LocalFilterId = localFilterId,
                LocalDeployError = localDeployError,
                CommunityFilterId = communityFilterId,
                CommunityRevisionId = communityRevisionId,
                CommunityRevision = communityRevision,
                CommunityStatus = communityStatus,
                CommunityIngestError = communityIngestError,
                CommunityEvidenceError = communityEvidenceError,
                AssemblyError = latest.AssemblyError,
                UpdatedUtc = _time.UtcNow
            });
            _logger.LogInformation(
                "AngelFin series batch {BatchId} assembled {EpisodeCount} episode(s) (filterId={LocalFilterId}, communityFilterId={CommunityFilterId}, status={CommunityStatus})",
                batch.BatchId,
                res.EpisodeCount,
                localFilterId,
                communityFilterId,
                communityStatus);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin series batch {BatchId} finalization failed.", batch.BatchId);
        }
    }

    /// <summary>
    /// Local auto-deploy of the finished draft: writes it into the plugin's
    /// filter data directory as a filter document (validated through the same
    /// schema-v1 parser the Community fetch uses) so the filter appears in the
    /// Filters list immediately. Deploy failure never fails the completed job —
    /// it is logged and recorded in <see cref="GenerationJob.LocalDeployError"/>;
    /// success records <see cref="GenerationJob.LocalFilterId"/>. No filter data
    /// directory configured → deployment is skipped silently (local-only jobs
    /// without a filter directory behave exactly as before).
    /// </summary>
    private void DeployDraftLocally(GenerationJob job, string draftPath)
    {
        if (_filterDataDirectory is null)
        {
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft NOT deployed locally — no filter data directory configured.",
                job.JobId);
            return;
        }

        // Resolve the job's item so the deployer can stamp provider ids
        // (edition matching requires work.tmdbId; a draft deployed without
        // one can silently never match — found live 2026-12-14 with Fight
        // Club). The deployer fails closed with a clear error when the item
        // has no TMDB id; the failure is recorded on the job record.
        var item = _itemProvisioner?.Resolve(job.ItemId);
        var outcome = _deployer.Deploy(draftPath, _filterDataDirectory, item);
        if (outcome.Ok && outcome.FilterId is not null)
        {
            UpdateJob(job.JobId, j => j with
            {
                LocalFilterId = outcome.FilterId,
                LocalDeployError = null
            });
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft deployed locally as filter {FilterId} ({File}).",
                job.JobId,
                outcome.FilterId,
                outcome.FileName);

            // New filter deployed: best-effort tagline reconcile.
            Api.AngelFinRuntime.ReconcileTaglinesBestEffort();
        }
        else
        {
            var detail = outcome.Error ?? "local deployment failed";
            UpdateJob(job.JobId, j => j with { LocalDeployError = detail });
            _logger.LogWarning(
                "AngelFin generation job {Job}: local filter deployment failed ({Detail}); job stays completed and the draft remains on disk.",
                job.JobId,
                detail);
        }
    }

    /// <summary>
    /// Community auto-publish of the finished draft: publishes the mapped
    /// draft to the Community registry as a NEW filter chain
    /// (POST api/registry/v1/filters with <c>via:"plugin"</c>), which lands
    /// PENDING_REVIEW for community review. Publishing requires the registry
    /// to be configured (URL + token); the publish
    /// scope gate runs before any outbound call. Failure never fails the
    /// completed job — it is logged and recorded in
    /// <see cref="GenerationJob.CommunityIngestError"/>, and the manual
    /// Publish action can retry.
    /// </summary>
    private async Task PublishDraftToCommunityAsync(
        GenerationJob job, GenerationConfig config, string draftPath, CancellationToken cancellationToken)
    {
        var client = _communityClientFactory?.Invoke();
        if (client is null)
        {
            // Registry not configured (e.g. configuration changed mid-run):
            // disclosed on the job record, zero HTTP.
            var detail = "community registry not configured (URL/token missing) — draft not published";
            UpdateJob(job.JobId, j => j with { CommunityIngestError = detail });
            _logger.LogWarning(
                "AngelFin generation job {Job}: draft NOT published to Community ({Detail}); job stays completed.",
                job.JobId, detail);
            return;
        }

        // Publish-scope gate (PLG-053 semantics, same as the dashboard publish
        // action): a wired resolver fails closed on an absent or read-only
        // token BEFORE any outbound HTTP; a null resolver (tests) skips it.
        if (_publishTokenResolver is not null)
        {
            try
            {
                ScopeGate.Require(_publishTokenResolver.Invoke(), TokenScope.Publish);
            }
            catch (DeviceTokenUnauthorizedException ex)
            {
                var detail = $"publish blocked (fail closed): {ex.Message} — no request was sent";
                UpdateJob(job.JobId, j => j with { CommunityIngestError = detail });
                _logger.LogWarning(
                    "AngelFin generation job {Job}: Community publish skipped ({Detail}); job stays completed.",
                    job.JobId, detail);
                return;
            }
        }

        string documentJson;
        try
        {
            documentJson = await File.ReadAllTextAsync(draftPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var detail = $"draft file unreadable: {ex.Message}";
            UpdateJob(job.JobId, j => j with { CommunityIngestError = detail });
            _logger.LogWarning(
                "AngelFin generation job {Job}: Community publish skipped ({Detail}); job stays completed.",
                job.JobId, detail);
            return;
        }

        string? priorChainId = null;
        try
        {
            // Regenerated movie: target the existing Community chain as a
            // revision (same item AND work). First-time movies stay new-chain.
            priorChainId = CommunityRevisionTarget.FindPriorMovieChainId(_queue.Jobs, job, documentJson);

            // The registry's schema-v1 validator requires fields the assembled
            // draft intentionally lacks (filterId placeholder, work.tmdbId,
            // mediaType movie, edition.name) — map them from the item facts
            // (found live 2026-12-11: raw draft publish was rejected 400).
            var item = _itemProvisioner?.Resolve(job.ItemId);
            if (!CommunityIngestMapper.TryBuildIngestDocument(
                    documentJson, item, out var publishJson, out var mapError,
                    filterIdOverride: priorChainId))
            {
                UpdateJob(job.JobId, j => j with { CommunityIngestError = mapError });
                _logger.LogWarning(
                    "AngelFin generation job {Job}: Community publish skipped ({Detail}); job stays completed.",
                    job.JobId, mapError);
                return;
            }

            AngelFin.Plugin.Registry.CommunityPublishResult result = priorChainId is not null
                ? await client.PublishRevisionAsync(priorChainId, publishJson, cancellationToken).ConfigureAwait(false)
                : await client.PublishFilterAsync(publishJson, cancellationToken).ConfigureAwait(false);

            var publishedFilterId = result.FilterId ?? priorChainId;

            // PLG-053: persist the publication identity (filterId, revision,
            // etag, status) so it shows in the dashboard Filters section and
            // survives restarts — same record the manual publish action writes.
            // A persistence failure never fails the publish itself.
            if (!string.IsNullOrWhiteSpace(publishedFilterId) || !string.IsNullOrWhiteSpace(result.RevisionId))
            {
                try
                {
                    _publicationStore?.Record(new CommunityPublication(
                        publishedFilterId ?? string.Empty,
                        result.RevisionId,
                        result.Revision,
                        result.ETag,
                        _time.UtcNow,
                        result.Status));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(
                        ex,
                        "AngelFin generation job {Job}: publication identity could not be recorded locally.",
                        job.JobId);
                }
            }

            UpdateJob(job.JobId, j => j with
            {
                CommunityFilterId = publishedFilterId,
                CommunityRevisionId = result.RevisionId,
                CommunityRevision = result.Revision,
                CommunityStatus = result.Status,
                CommunityIngestError = null,
                CommunityIngestedUtc = _time.UtcNow
            });
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft published to Community (filterId={FilterId}, revisionId={RevisionId}, status={Status}).",
                job.JobId,
                publishedFilterId,
                result.RevisionId,
                result.Status);

            // Reviewer evidence: upload the cropped trickplay frames the
            // pipeline wrote next to the draft, tied to the fresh revision.
            // Best-effort — failure is recorded on the job and logged, but
            // never fails the completed job or the publication. (The registry
            // only accepts evidence while PENDING_REVIEW and serves it to
            // reviewers only; it deletes the frames on any review decision.)
            if (string.Equals(result.Status, "PENDING_REVIEW", StringComparison.OrdinalIgnoreCase))
            {
                var workDir = Path.GetDirectoryName(draftPath);
                var (uploaded, evidenceError) = await CommunityEvidenceUploader
                    .TryUploadAsync(client, publishedFilterId, result.RevisionId, workDir, cancellationToken)
                    .ConfigureAwait(false);
                if (evidenceError is not null)
                {
                    UpdateJob(job.JobId, j => j with { CommunityEvidenceError = evidenceError });
                    _logger.LogWarning(
                        "AngelFin generation job {Job}: evidence frame upload failed ({Detail}); job stays completed.",
                        job.JobId,
                        evidenceError);
                }
                else if (uploaded is > 0)
                {
                    UpdateJob(job.JobId, j => j with { CommunityEvidenceError = null });
                    _logger.LogInformation(
                        "AngelFin generation job {Job}: uploaded {Count} evidence frame(s) for revision {RevisionId}.",
                        job.JobId,
                        uploaded.Value,
                        result.RevisionId);
                }
            }
        }
        catch (RegistryClientException ex) when (priorChainId is not null)
        {
            var detail = CommunityRevisionTarget.DescribeRevisionFailure(priorChainId, ex.StatusCode, ex.Message, ex.ErrorCode);
            UpdateJob(job.JobId, j => j with { CommunityIngestError = detail });
            _logger.LogWarning(
                ex,
                "AngelFin generation job {Job}: Community revision publish failed ({Detail}); job stays completed and the draft remains on disk.",
                job.JobId,
                detail);
        }
        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or InvalidOperationException or JsonException)
        {
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            UpdateJob(job.JobId, j => j with { CommunityIngestError = detail });
            _logger.LogWarning(
                ex,
                "AngelFin generation job {Job}: Community publish failed ({Detail}); job stays completed and the draft remains on disk.",
                job.JobId,
                detail);
        }
    }

    /// <summary>
    /// Updates a job from its LATEST persisted record (not a possibly-stale
    /// local copy): local deploy and Community publish run back-to-back after
    /// completion and each must preserve the other's fields.
    /// </summary>
    private void UpdateJob(string jobId, Func<GenerationJob, GenerationJob> mutate)
    {
        var stored = _queue.Jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
        if (stored is null)
        {
            return; // job no longer in the store — nothing to update
        }

        _queue.Update(mutate(stored));
    }

    private void Fail(GenerationJob job, string detail)
    {
        _queue.Update(job with { Status = GenerationJobStatus.Failed, UpdatedUtc = _time.UtcNow });
        _progressRegistry.Report(Key, 0, $"Job {job.JobId} failed: {detail}");
        _logger.LogWarning("AngelFin generation job {Job} failed: {Detail}", job.JobId, detail);
    }

    private void ReportStageProgress(IProgress<double> progress, int done, int total, string stageLabel)
    {
        var percent = Percent(done, total);
        progress.Report(percent);
        _progressRegistry.Report(Key, percent, $"Stage {done}/{total}: {stageLabel}");
    }

    private static double Percent(int done, int total) => total == 0 ? 100 : 100.0 * done / total;

    private static IReadOnlyDictionary<string, GenerationStageState> CompletedDictionary(List<GenerationStageState> completed)
    {
        Dictionary<string, GenerationStageState> dict = new(StringComparer.Ordinal);
        foreach (var stage in completed)
        {
            dict[stage.StageId] = stage;
        }

        return dict;
    }
}
