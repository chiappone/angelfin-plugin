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
    /// Local auto-deploy: the plugin's filter data directory
    /// (<c>&lt;dataPath&gt;/angelfin/filters</c>) or null when unknown — a null
    /// directory skips local deployment entirely (draft stays in the job
    /// directory only).
    /// </summary>
    private readonly string? _filterDataDirectory;
    private readonly GenerationDraftDeployer _deployer;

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
        string? filterDataDirectory = null)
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
        _filterDataDirectory = filterDataDirectory;
        _deployer = new GenerationDraftDeployer(logger);
    }

    public string Name => "Run AngelFin generation jobs";
    public string Key => TaskKey;
    public string Description =>
        "Runs queued generation jobs (wordlist/LLM/vision pipeline) for the AngelFin plugin. " +
        "Serialized and idle priority; stays on this server — never uploaded.";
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
        while (_queue.DequeueNext() is { } job)
        {
            cancellationToken.ThrowIfCancellationRequested();
            jobsRun++;
            await RunJobAsync(job, progress, cancellationToken).ConfigureAwait(false);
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

            ReportStageProgress(progress, completed.Count, stages.Count, stage.DisplayName);

            GenerationStageOutcome outcome;
            try
            {
                outcome = await _pipeline.ExecuteStageAsync(
                    new GenerationStageContext(current, config, stage, CompletedDictionary(completed), workDir),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancellation checkpoints the completed stages and re-queues
                // the job: the next run resumes from persisted stage state and
                // no draft is ever recorded for the interrupted attempt.
                var resumed = current with
                {
                    Status = GenerationJobStatus.Queued,
                    Stages = [.. completed],
                    DraftPath = null,
                    UpdatedUtc = _time.UtcNow
                };
                _queue.Update(resumed);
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
                _progressRegistry.Report(Key, Percent(completed.Count, stages.Count), $"Job {job.JobId} failed at '{stage.StageId}': {detail}");
                _logger.LogWarning("AngelFin generation job {Job} failed at stage '{Stage}': {Detail}", job.JobId, stage.StageId, detail);
                return;
            }

            completed.Add(new GenerationStageState(stage.StageId, GenerationStageStatus.Completed, outcome.Detail, _time.UtcNow));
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
                _logger.LogInformation(
                    "AngelFin generation job {Job} completed; draft at {Draft}.",
                    job.JobId,
                    outcome.DraftPath);

                // Local auto-deploy: publish the finished draft into the
                // plugin's filter data directory so it appears in the Filters
                // list immediately. Never fails the job — failures are logged
                // and recorded on the job record.
                DeployDraftLocally(current, outcome.DraftPath);

                // PLG-105: Community ingest of the finished draft. Never fails
                // the job — failures are logged and recorded on the job record;
                // local-only mode (registry not configured / no consent) makes
                // zero outbound calls and the draft stays on disk as-is.
                await IngestDraftToCommunityAsync(current, config, outcome.DraftPath, cancellationToken)
                    .ConfigureAwait(false);
            }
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
            _queue.Update(job with
            {
                LocalFilterId = outcome.FilterId,
                LocalDeployError = null
            });
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft deployed locally as filter {FilterId} ({File}).",
                job.JobId,
                outcome.FilterId,
                outcome.FileName);
        }
        else
        {
            var detail = outcome.Error ?? "local deployment failed";
            _queue.Update(job with { LocalDeployError = detail });
            _logger.LogWarning(
                "AngelFin generation job {Job}: local filter deployment failed ({Detail}); job stays completed and the draft remains on disk.",
                job.JobId,
                detail);
        }
    }

    /// <summary>
    /// PLG-105: when the Community registry is configured (URL + token) and
    /// generation consent is on, ingests the finished draft and records the
    /// returned draftId/filterId on the job record. Ingest failure never fails
    /// the completed job — it is logged and recorded in
    /// <see cref="GenerationJob.CommunityIngestError"/>.
    /// </summary>
    private async Task IngestDraftToCommunityAsync(
        GenerationJob job, GenerationConfig config, string draftPath, CancellationToken cancellationToken)
    {
        var client = _communityClientFactory?.Invoke();
        if (client is null)
        {
            // Local-only mode: draft stays on disk exactly as before — no HTTP.
            return;
        }

        if (!config.ExternalInferenceConsent)
        {
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft NOT ingested to Community — external-inference consent is off.",
                job.JobId);
            return;
        }

        string documentJson;
        try
        {
            documentJson = await File.ReadAllTextAsync(draftPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var detail = $"draft file unreadable: {ex.Message}";
            _queue.Update(job with { CommunityIngestError = detail });
            _logger.LogWarning(
                "AngelFin generation job {Job}: Community ingest skipped ({Detail}); job stays completed.",
                job.JobId, detail);
            return;
        }

        try
        {
            // The registry's schema-v1 validator requires fields the assembled
            // draft intentionally lacks (filterId placeholder, work.tmdbId,
            // mediaType movie, edition.name) — map them from the item facts
            // (found live 2026-12-11: raw draft ingest was rejected 400).
            var item = _itemProvisioner?.Resolve(job.ItemId);
            if (!CommunityIngestMapper.TryBuildIngestDocument(
                    documentJson, item, out var ingestJson, out var mapError))
            {
                _queue.Update(job with { CommunityIngestError = mapError });
                _logger.LogWarning(
                    "AngelFin generation job {Job}: Community ingest skipped ({Detail}); job stays completed.",
                    job.JobId, mapError);
                return;
            }

            var result = await client.IngestDraftAsync(ingestJson, cancellationToken).ConfigureAwait(false);
            _queue.Update(job with
            {
                CommunityDraftId = result.DraftId,
                CommunityFilterId = result.FilterId,
                CommunityIngestError = null,
                CommunityIngestedUtc = _time.UtcNow
            });
            _logger.LogInformation(
                "AngelFin generation job {Job}: draft ingested to Community (draftId={DraftId}, filterId={FilterId}).",
                job.JobId,
                result.DraftId,
                result.FilterId);
        }
        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or InvalidOperationException or JsonException)
        {
            var detail = $"{ex.GetType().Name}: {ex.Message}";
            _queue.Update(job with { CommunityIngestError = detail });
            _logger.LogWarning(
                ex,
                "AngelFin generation job {Job}: Community ingest failed ({Detail}); job stays completed and the draft remains on disk.",
                job.JobId,
                detail);
        }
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
