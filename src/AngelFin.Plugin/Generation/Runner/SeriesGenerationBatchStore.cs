using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Playback;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Persistence for series generation batches (series filters wave 1). One
/// JSON document at <c>&lt;directory&gt;/series-batches.json</c> following the
/// same conventions as <see cref="GenerationJobQueue"/> (WriteIndented,
/// JsonStringEnumConverter, WhenWritingNull, atomic temp-file replace-on-save,
/// corrupt or missing files fall back to an empty store with a warning, never
/// throw).
/// </summary>
public sealed class SeriesGenerationBatchStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly Action<string>? _warn;
    private readonly object _sync = new();
    private List<SeriesGenerationBatch> _batches;

    public SeriesGenerationBatchStore(string directory, ITimeProvider? time = null, Action<string>? warn = null)
    {
        _ = time; // reserved for future stamping; persistence stores the record as given
        _filePath = Path.Combine(directory, "series-batches.json");
        _warn = warn;
        _batches = Load();
    }

    /// <summary>Current batch snapshot (all batches, oldest first).</summary>
    public IReadOnlyList<SeriesGenerationBatch> Batches
    {
        get
        {
            lock (_sync)
            {
                return _batches.ToArray();
            }
        }
    }

    /// <summary>Looks up a batch by its batch id (exact match), null when absent.</summary>
    public SeriesGenerationBatch? Get(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return null;
        }

        lock (_sync)
        {
            return _batches.FirstOrDefault(b => string.Equals(b.BatchId, batchId, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// The first batch containing an episode whose child job id equals
    /// <paramref name="jobId"/> — used by the runner to detect batch child
    /// jobs and defer their deploy/publish to batch assembly.
    /// </summary>
    public SeriesGenerationBatch? FindByChildJobId(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return null;
        }

        lock (_sync)
        {
            return _batches.FirstOrDefault(b =>
                b.Episodes is not null &&
                b.Episodes.Any(e => string.Equals(e.JobId, jobId, StringComparison.Ordinal)));
        }
    }

    /// <summary>Adds a batch or replaces the existing record with the same batch id, then persists.</summary>
    public void Upsert(SeriesGenerationBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_sync)
        {
            for (var i = 0; i < _batches.Count; i++)
            {
                if (string.Equals(_batches[i].BatchId, batch.BatchId, StringComparison.Ordinal))
                {
                    _batches[i] = batch;
                    Save();
                    return;
                }
            }

            _batches.Add(batch);
            Save();
        }
    }

    /// <summary>
    /// Rolls the child job states up into a batch status. Maps each episode's
    /// <see cref="SeriesBatchEpisode.JobId"/> to its job status in
    /// <paramref name="jobs"/> (a missing job counts as failed):
    /// <list type="bullet">
    /// <item><description>any child Running -> Running</description></item>
    /// <item><description>else any child Queued -> Queued</description></item>
    /// <item><description>else all children Completed -> Completed</description></item>
    /// <item><description>else none Completed -> Failed</description></item>
    /// <item><description>else -> Partial</description></item>
    /// </list>
    /// Canceled counts as not completed.
    /// </summary>
    public static SeriesBatchStatus RollUp(
        IReadOnlyList<GenerationJob> jobs,
        IReadOnlyList<SeriesBatchEpisode> episodes,
        string batchId = "")
    {
        _ = batchId; // accepted for logging/correlation by the caller
        if (episodes is null || episodes.Count == 0)
        {
            return SeriesBatchStatus.Failed;
        }

        var byJobId = new Dictionary<string, GenerationJob>(StringComparer.Ordinal);
        if (jobs is not null)
        {
            foreach (var job in jobs)
            {
                if (job is not null)
                {
                    byJobId[job.JobId] = job;
                }
            }
        }

        var statuses = new List<GenerationJobStatus?>(episodes.Count);
        foreach (var episode in episodes)
        {
            statuses.Add(byJobId.TryGetValue(episode.JobId, out var job)
                ? job.Status
                : null);
        }

        if (statuses.Any(s => s == GenerationJobStatus.Running))
        {
            return SeriesBatchStatus.Running;
        }

        if (statuses.Any(s => s == GenerationJobStatus.Queued))
        {
            return SeriesBatchStatus.Queued;
        }

        var completed = statuses.Count(s => s == GenerationJobStatus.Completed);
        if (completed == statuses.Count)
        {
            return SeriesBatchStatus.Completed;
        }

        if (completed == 0)
        {
            return SeriesBatchStatus.Failed;
        }

        return SeriesBatchStatus.Partial;
    }

    private List<SeriesGenerationBatch> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return [];
            }

            var json = File.ReadAllText(_filePath);
            var batches = JsonSerializer.Deserialize<List<SeriesGenerationBatch>>(json, SerializerOptions);
            return batches ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _warn?.Invoke(
                $"generation-series-batches: unreadable batch file {_filePath}, starting empty ({ex.GetType().Name}: {ex.Message})");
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
                JsonSerializer.Serialize(stream, _batches, SerializerOptions);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Persistence failures are logged, never thrown: the store keeps
            // working in memory and the next successful save recovers.
            _warn?.Invoke($"generation-series-batches: could not persist {_filePath} ({ex.GetType().Name}: {ex.Message})");
        }
    }
}
