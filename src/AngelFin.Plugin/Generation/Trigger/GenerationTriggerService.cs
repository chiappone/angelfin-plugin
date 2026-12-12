using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Playback;

namespace AngelFin.Plugin.Generation.Trigger;

/// <summary>
/// Playback-side trigger for local filter generation (PLG-110, spec §6.1
/// step 2 / §5.2): when playback resolves NO acceptable filter for a playing
/// movie and generation is enabled (with external-inference consent), the
/// plugin queues a local generation job for that item.
///
/// <para>
/// Jellyfin-agnostic by design — the session-side adapter (the enforcement
/// coordinator) owns the "no acceptable filter" decision and calls
/// <see cref="IGenerationTrigger.TryEnqueueForUncoveredItem"/>; everything
/// here works on plain ids/strings so it stays testable without Jellyfin.
/// </para>
/// </summary>
public interface IGenerationTrigger
{
    /// <summary>
    /// Attempts to queue a generation job for an item playback found no
    /// acceptable filter for. Returns <c>true</c> when a job is queued (newly
    /// or via the queue's dedupe), <c>false</c> when gated off (generation
    /// disabled / consent missing / no categories), inside the retry cooldown,
    /// or when the enqueue failed. NEVER throws — an enqueue failure must
    /// never break playback (fail-open, spec §5.2).
    /// </summary>
    bool TryEnqueueForUncoveredItem(string itemId, string? editionInfo, IReadOnlyList<string> requestedCategories);
}

/// <summary>
/// Default <see cref="IGenerationTrigger"/> over the persisted
/// <see cref="GenerationJobQueue"/>. Idempotence is layered:
///
/// <list type="number">
/// <item>The queue's own dedupe (media source + requested categories +
/// pipeline configuration fingerprint) makes repeated calls while the job is
/// queued/running/completed no-ops.</item>
/// <item>A re-enqueue guard derived from the queue's PERSISTED job state
/// (jobs.json — no new store): when the latest job for a dedupe key is
/// Failed/Cancelled within the retry cooldown, playback restarts of an
/// unfilterable movie do not spam fresh attempts.</item>
/// </list>
/// </summary>
public sealed class GenerationTriggerService : IGenerationTrigger
{
    /// <summary>How long a Failed/Cancelled job suppresses playback-side re-enqueue attempts.</summary>
    public static readonly TimeSpan DefaultRetryCooldown = TimeSpan.FromHours(24);

    private readonly GenerationJobQueue _queue;
    private readonly IGenerationPipeline _pipeline;
    private readonly IGenerationConfigStore _configStore;
    private readonly ITimeProvider _time;
    private readonly TimeSpan _retryCooldown;
    private readonly Action<string>? _warn;
    private readonly Action<string>? _info;

    public GenerationTriggerService(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        IGenerationConfigStore configStore,
        ITimeProvider? time = null,
        Action<string>? warn = null,
        Action<string>? info = null,
        TimeSpan? retryCooldown = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _time = time ?? SystemTimeProvider.Instance;
        _retryCooldown = retryCooldown ?? DefaultRetryCooldown;
        _warn = warn;
        _info = info;
    }

    /// <inheritdoc />
    public bool TryEnqueueForUncoveredItem(string itemId, string? editionInfo, IReadOnlyList<string> requestedCategories)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(itemId))
            {
                return false;
            }

            var categories = (requestedCategories ?? Array.Empty<string>())
                .Select(c => c.Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (categories.Count == 0)
            {
                _info?.Invoke($"generation-trigger: no requested categories for item {itemId.Trim()} — no job queued");
                return false;
            }

            // Enable/consent gates (spec §6.4): consent gates the toggle and
            // Clamp() enforces that invariant, so a "generationEnabled": true
            // without consent arrives here already clamped to disabled. Both
            // are checked explicitly — a missing consent must never enqueue.
            var config = _configStore.Get();
            if (!config.GenerationEnabled || !config.ExternalInferenceConsent)
            {
                _info?.Invoke($"generation-trigger: generation disabled or consent missing — no job queued for item {itemId.Trim()}");
                return false;
            }

            var request = new GenerationJobRequest(itemId.Trim(), editionInfo, categories);
            var fingerprint = _pipeline.ConfigurationFingerprint;
            var dedupeKey = GenerationJobQueue.ComputeDedupeKey(request, fingerprint);

            // Re-enqueue guard: for a Failed/Cancelled job the queue would
            // create a fresh attempt on every call. Reuse the persisted job
            // state (jobs.json) as the cooldown source — no new store.
            var latest = _queue.Jobs
                .Where(j => string.Equals(j.DedupeKey, dedupeKey, StringComparison.Ordinal))
                .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
                .FirstOrDefault();
            if (latest is not null
                && latest.Status is GenerationJobStatus.Failed or GenerationJobStatus.Cancelled
                && _time.UtcNow - (latest.UpdatedUtc ?? latest.CreatedUtc) < _retryCooldown)
            {
                _info?.Invoke(
                    $"generation-trigger: job for item {itemId.Trim()} is {latest.Status.ToString().ToLowerInvariant()} " +
                    $"(at {latest.UpdatedUtc ?? latest.CreatedUtc:O}) — retry cooldown active, not re-enqueueing");
                return false;
            }

            var (job, created) = _queue.Enqueue(request, fingerprint);
            if (job is null)
            {
                // Defence in depth: the queue's own generation-disabled gate.
                return false;
            }

            _info?.Invoke(created
                ? $"generation-trigger: queued generation job {job.JobId} for item {job.ItemId} " +
                  $"(categories: {string.Join(",", categories)})"
                : $"generation-trigger: generation job {job.JobId} already exists ({job.Status}) for item {job.ItemId} — dedupe");
            return true;
        }
        catch (Exception ex)
        {
            // Fail-open (spec §5.2): generation triggering must never break
            // playback — log and report as not-enqueued.
            _warn?.Invoke($"generation-trigger: failed to enqueue generation job for item {itemId} " +
                          $"({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }
}
