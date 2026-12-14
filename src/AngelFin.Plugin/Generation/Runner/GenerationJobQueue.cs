using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Playback;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Queue + persistence for generation jobs (PLG-106, spec §6.1). One JSON
/// document at <c>&lt;directory&gt;/jobs.json</c> following the
/// <see cref="GenerationConfigStore"/> / <c>JsonUserPreferencesStore</c>
/// convention (PLG-030): atomic replace-on-save, corrupt or missing files
/// fall back to an empty queue with a warning, never throw.
///
/// <para>
/// Idempotency (spec: idempotent per media source + requested categories +
/// pipeline configuration): every job carries a <see cref="GenerationJob.DedupeKey"/>
/// derived from exactly those three inputs. Enqueuing the same job twice
/// while it is queued/running returns the existing job without duplicating
/// work; re-submitting a completed job is a no-op; only failed/cancelled
/// jobs may be re-enqueued (as a fresh attempt).
/// </para>
/// </summary>
public sealed class GenerationJobQueue
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly IGenerationConfigStore _configStore;
    private readonly ITimeProvider _time;
    private readonly Action<string>? _warn;
    private readonly object _sync = new();
    private List<GenerationJob> _jobs;

    public GenerationJobQueue(
        string directory,
        IGenerationConfigStore configStore,
        ITimeProvider? time = null,
        Action<string>? warn = null)
    {
        _filePath = Path.Combine(directory, "jobs.json");
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _time = time ?? SystemTimeProvider.Instance;
        _warn = warn;
        _jobs = Load();
    }

    /// <summary>Current queue snapshot (all jobs, oldest first).</summary>
    public IReadOnlyList<GenerationJob> Jobs
    {
        get
        {
            lock (_sync)
            {
                return _jobs.ToArray();
            }
        }
    }

    /// <summary>
    /// Queues a generation job. Returns <c>(job, true)</c> for a newly created
    /// job, <c>(existing, false)</c> when an identical job is already queued,
    /// running or completed (idempotent dedupe — spec §6.1), and
    /// <c>(null, false)</c> when generation is disabled in configuration.
    /// With <c>request.ForceRegenerate</c>, a COMPLETED job no longer blocks
    /// the enqueue (explicit regeneration of an existing filter); queued and
    /// running jobs still dedupe so a regenerate click can never double-run.
    /// </summary>
    public (GenerationJob? Job, bool Created) Enqueue(GenerationJobRequest request, string pipelineConfigurationFingerprint)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineConfigurationFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);

        if (!_configStore.Get().GenerationEnabled)
        {
            return (null, false);
        }

        var dedupeKey = ComputeDedupeKey(request, pipelineConfigurationFingerprint);
        lock (_sync)
        {
            // A completed job blocks re-enqueue UNLESS the caller explicitly
            // asked for regeneration (ForceRegenerate on the request) — that
            // is the "re-generate a filter that already exists" path. Queued
            // and running jobs always block, regenerate or not.
            var existing = _jobs.FirstOrDefault(j =>
                string.Equals(j.DedupeKey, dedupeKey, StringComparison.Ordinal) &&
                (request.ForceRegenerate
                    ? j.Status is GenerationJobStatus.Queued or GenerationJobStatus.Running
                    : j.Status is GenerationJobStatus.Queued or GenerationJobStatus.Running or GenerationJobStatus.Completed));
            if (existing is not null)
            {
                return (existing, false);
            }

            var now = _time.UtcNow;
            var job = new GenerationJob(
                // Deterministic prefix from the dedupe key plus a creation
                // timestamp: retries of a failed/cancelled job get a fresh id
                // even though the dedupe key is identical.
                JobId: $"gen-{dedupeKey[..12].ToLowerInvariant()}-{now:yyyyMMddHHmmssfff}",
                ItemId: request.ItemId,
                EditionInfo: request.EditionInfo,
                RequestedCategories: [.. request.RequestedCategories],
                DedupeKey: dedupeKey,
                Status: GenerationJobStatus.Queued,
                CreatedUtc: now,
                UpdatedUtc: now,
                Stages: [],
                DraftPath: null);

            _jobs.Add(job);
            Save();
            return (job, true);
        }
    }

    /// <summary>
    /// Takes the oldest queued job, marks it running and persists. Returns
    /// null when nothing is queued.
    /// </summary>
    public GenerationJob? DequeueNext()
    {
        lock (_sync)
        {
            var job = _jobs.FirstOrDefault(j => j.Status == GenerationJobStatus.Queued);
            if (job is null)
            {
                return null;
            }

            var running = job with
            {
                Status = GenerationJobStatus.Running,
                UpdatedUtc = _time.UtcNow
            };
            Replace(running);
            Save();
            return running;
        }
    }

    /// <summary>
    /// Re-queues every job currently persisted as <see cref="GenerationJobStatus.Running"/>
    /// (PLG-106 follow-up). The runner task is serialized (concurrency 1) and
    /// this is only called at the start of a runner tick, so a Running job at
    /// that moment has NO active runner — it was stranded by an unclean
    /// shutdown (process kill between stages) or a cancellation observed
    /// between stages, and would otherwise never be dequeued again. Stage
    /// state is preserved, so the next dequeue resumes from the first
    /// incomplete stage. Returns the number of jobs re-queued.
    /// </summary>
    public int RequeueRunningJobs()
    {
        lock (_sync)
        {
            var requeued = 0;
            for (var i = 0; i < _jobs.Count; i++)
            {
                if (_jobs[i].Status != GenerationJobStatus.Running)
                {
                    continue;
                }

                _jobs[i] = _jobs[i] with { Status = GenerationJobStatus.Queued, UpdatedUtc = _time.UtcNow };
                requeued++;
            }

            if (requeued > 0)
            {
                Save();
            }

            return requeued;
        }
    }

    /// <summary>Persists an updated job (status and/or stage state).</summary>
    public void Update(GenerationJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        lock (_sync)
        {
            Replace(job);
            Save();
        }
    }

    /// <summary>
    /// Dedupe key for a job request: SHA-256 over media source (item id +
    /// edition info) + requested categories (order-independent) + the
    /// pipeline configuration fingerprint.
    /// </summary>
    public static string ComputeDedupeKey(GenerationJobRequest request, string pipelineConfigurationFingerprint)
    {
        var categories = string.Join(",", request.RequestedCategories
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .OrderBy(c => c, StringComparer.Ordinal));
        var payload = string.Join('\u001f',
            request.ItemId.Trim(),
            request.EditionInfo?.Trim() ?? string.Empty,
            categories,
            pipelineConfigurationFingerprint.Trim());

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private void Replace(GenerationJob job)
    {
        for (var i = 0; i < _jobs.Count; i++)
        {
            if (string.Equals(_jobs[i].JobId, job.JobId, StringComparison.Ordinal))
            {
                _jobs[i] = job;
                return;
            }
        }

        _jobs.Add(job);
    }

    private List<GenerationJob> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return [];
            }

            var json = File.ReadAllText(_filePath);
            var jobs = JsonSerializer.Deserialize<List<GenerationJob>>(json, SerializerOptions);
            return jobs ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _warn?.Invoke($"generation-jobs: unreadable queue file {_filePath}, starting empty ({ex.GetType().Name}: {ex.Message})");
            return [];
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tempPath = _filePath + ".tmp";
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, _jobs, SerializerOptions);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Persistence failures are logged, never thrown: the queue keeps
            // working in memory and the next successful save recovers.
            _warn?.Invoke($"generation-jobs: could not persist {_filePath} ({ex.GetType().Name}: {ex.Message})");
        }
    }
}
