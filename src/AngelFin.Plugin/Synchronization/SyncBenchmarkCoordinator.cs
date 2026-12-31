using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>One planned benchmark candidate (key fields only — never a media path).</summary>
public sealed class SyncBenchmarkJobItem
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("filterId")]
    public string FilterId { get; set; } = string.Empty;

    [JsonPropertyName("mediaItemId")]
    public string MediaItemId { get; set; } = string.Empty;

    [JsonPropertyName("mediaSourceId")]
    public string MediaSourceId { get; set; } = string.Empty;

    [JsonPropertyName("episodeKey")]
    public string EpisodeKey { get; set; } = string.Empty;

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    [JsonPropertyName("runtimeMs")]
    public long? RuntimeMs { get; set; }

    [JsonPropertyName("groundTruthOffsetMs")]
    public long? GroundTruthOffsetMs { get; set; }

    [JsonPropertyName("groundTruthScale")]
    public double? GroundTruthScale { get; set; }

    [JsonPropertyName("pathHash")]
    public string? PathHash { get; set; }

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("offsetMs")]
    public long OffsetMs { get; set; }

    [JsonPropertyName("scaleFactor")]
    public double ScaleFactor { get; set; } = 1.0;

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonPropertyName("requiresReview")]
    public bool RequiresReview { get; set; }

    [JsonPropertyName("processingMs")]
    public long ProcessingMs { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>Persisted benchmark job state (no media paths).</summary>
public sealed class SyncBenchmarkJob
{
    [JsonPropertyName("benchmarkId")]
    public string BenchmarkId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Queued";

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; set; }

    [JsonPropertyName("finishedAtUtc")]
    public DateTimeOffset? FinishedAtUtc { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; }

    [JsonPropertyName("totalItems")]
    public int TotalItems { get; set; }

    [JsonPropertyName("completedItems")]
    public int CompletedItems { get; set; }

    [JsonPropertyName("startedWorkingSetBytes")]
    public long? StartedWorkingSetBytes { get; set; }

    [JsonPropertyName("reportFile")]
    public string? ReportFile { get; set; }

    [JsonPropertyName("summary")]
    public SyncBenchmarkMetrics? Summary { get; set; }

    [JsonPropertyName("items")]
    public List<SyncBenchmarkJobItem> Items { get; set; } = new();
}

/// <summary>
/// Wave 5 benchmark job coordinator: persists job files under
/// <c>DataPath/angelfin/synchronization/benchmark/jobs/</c>, records per-item
/// outcomes reported by the scheduled analysis task (benchmark queue entries),
/// and writes the final bounded report to
/// <c>DataPath/angelfin/synchronization/benchmark/benchmark-&lt;utc-timestamp&gt;.json</c>.
/// Never touches playback, manual records or live cached results. Tolerant
/// load/atomic write, never throws into request handling.
/// </summary>
public sealed class SyncBenchmarkCoordinator
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _directory;
    private readonly string _jobsDirectory;
    private readonly Action<string>? _warn;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<long?> _workingSetBytes;
    private readonly object _sync = new();

    public SyncBenchmarkCoordinator(
        string directory,
        Action<string>? warn = null,
        Func<DateTimeOffset>? clock = null,
        Func<long?>? workingSetBytes = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("benchmark directory is required", nameof(directory));
        }

        _directory = directory;
        _jobsDirectory = Path.Combine(directory, "jobs");
        _warn = warn;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _workingSetBytes = workingSetBytes ?? TryWorkingSetBytes;
    }

    public string Directory => _directory;

    public static bool IsSafeJobId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        foreach (var ch in id)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public SyncBenchmarkJob CreateJob(IReadOnlyList<SyncBenchmarkJobItem>? items, int limit)
    {
        var now = _clock();
        var id = "benchmark-"
            + now.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture)
            + "-"
            + Guid.NewGuid().ToString("N").Substring(0, 8);
        var job = new SyncBenchmarkJob
        {
            BenchmarkId = id,
            Status = "Queued",
            CreatedAtUtc = now,
            Limit = Math.Clamp(limit, 1, SyncBenchmarkRunner.MaxLimit),
            TotalItems = items?.Count ?? 0,
            CompletedItems = 0,
            StartedWorkingSetBytes = TryReadWorkingSet(),
            Items = items is null ? new List<SyncBenchmarkJobItem>() : new List<SyncBenchmarkJobItem>(items)
        };
        SaveJob(job);
        return job;
    }

    public SyncBenchmarkJob? GetJob(string? benchmarkId)
    {
        if (!IsSafeJobId(benchmarkId))
        {
            return null;
        }

        lock (_sync)
        {
            return LoadJob(benchmarkId!);
        }
    }

    public SyncBenchmarkJob? RecordResult(
        string? benchmarkId,
        SynchronizationKey? key,
        SynchronizationResult? result,
        long processingMs,
        string? error = null)
    {
        if (!IsSafeJobId(benchmarkId) || key is null)
        {
            return null;
        }

        try
        {
            lock (_sync)
            {
                var job = LoadJob(benchmarkId!);
                if (job is null)
                {
                    return null;
                }

                var item = FindItem(job, key);
                if (item is null || item.Completed)
                {
                    return job;
                }

                var status = result?.Status ?? SynchronizationState.Failed;
                item.Completed = true;
                item.Status = status.ToString();
                item.Method = (result?.Method ?? SynchronizationMethod.None).ToString();
                item.OffsetMs = result?.OffsetMs ?? 0;
                item.ScaleFactor = result?.ScaleFactor ?? 1.0;
                item.Confidence = result?.Confidence ?? 0;
                item.RequiresReview = result?.RequiresReview ?? true;
                item.ProcessingMs = Math.Max(0, processingMs);
                item.Error = Truncate(error ?? (status == SynchronizationState.Failed ? result?.ReviewReason : null), 300);
                job.CompletedItems = job.Items.Count(i => i.Completed);
                if (job.CompletedItems >= job.TotalItems && job.TotalItems > 0)
                {
                    FinalizeLocked(job);
                }

                SaveJob(job);
                return job;
            }
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization benchmark: record failed ({ex.GetType().Name})");
            return null;
        }
    }

    private void FinalizeLocked(SyncBenchmarkJob job)
    {
        try
        {
            var rows = new List<SyncBenchmarkRow>(job.Items.Count);
            var groundTruths = new Dictionary<string, SyncBenchmarkGroundTruth>(StringComparer.Ordinal);
            foreach (var item in job.Items)
            {
                if (!item.Completed)
                {
                    continue;
                }

                rows.Add(new SyncBenchmarkRow
                {
                    Key = item.Key,
                    FilterId = item.FilterId,
                    MediaItemId = item.MediaItemId,
                    MediaSourceId = item.MediaSourceId,
                    EpisodeKey = item.EpisodeKey,
                    RevisionId = item.RevisionId,
                    RuntimeMs = item.RuntimeMs,
                    Status = item.Status ?? SynchronizationState.Failed.ToString(),
                    Method = item.Method ?? SynchronizationMethod.None.ToString(),
                    OffsetMs = item.OffsetMs,
                    ScaleFactor = item.ScaleFactor,
                    Confidence = item.Confidence,
                    RequiresReview = item.RequiresReview,
                    ProcessingMs = item.ProcessingMs,
                    PathHash = item.PathHash,
                    Error = item.Error
                });

                if (item.GroundTruthOffsetMs is not null || item.GroundTruthScale is not null)
                {
                    groundTruths[item.Key] = new SyncBenchmarkGroundTruth(
                        item.GroundTruthOffsetMs, item.GroundTruthScale);
                }
            }

            double? peakDeltaMb = null;
            if (job.StartedWorkingSetBytes is long start)
            {
                var now = TryReadWorkingSet();
                if (now is long current)
                {
                    var delta = current - start;
                    peakDeltaMb = Math.Round(Math.Max(0, delta) / (1024.0 * 1024.0), 2);
                }
            }

            var nowUtc = _clock();
            var report = SyncBenchmarkRunner.BuildReport(
                job.BenchmarkId, nowUtc, rows, groundTruths, peakDeltaMb);
            var json = SyncBenchmarkRunner.SerializeReport(report);
            var fileName = "benchmark-"
                + nowUtc.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)
                + ".json";
            var reportPath = Path.Combine(_directory, fileName);
            System.IO.Directory.CreateDirectory(_directory);
            var tempPath = reportPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, reportPath, overwrite: true);

            job.ReportFile = fileName;
            job.Summary = report.Metrics;
            job.Status = "Completed";
            job.FinishedAtUtc = nowUtc;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization benchmark: finalize failed ({ex.GetType().Name})");
            job.Status = "Failed";
            job.FinishedAtUtc = _clock();
        }
    }

    private static SyncBenchmarkJobItem? FindItem(SyncBenchmarkJob job, SynchronizationKey key)
    {
        var itemId = key.MediaItemId.ToString("D");
        foreach (var item in job.Items)
        {
            if (string.Equals(item.MediaItemId, itemId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.MediaSourceId ?? string.Empty, key.MediaSourceId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(item.EpisodeKey ?? string.Empty, key.EpisodeKey ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.FilterId ?? string.Empty, key.FilterId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(item.RevisionId ?? string.Empty, key.RevisionId ?? string.Empty, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }

    private string JobPath(string benchmarkId) => Path.Combine(_jobsDirectory, benchmarkId + ".json");

    private void SaveJob(SyncBenchmarkJob job)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_jobsDirectory);
            var path = JobPath(job.BenchmarkId);
            var tempPath = path + ".tmp";
            var json = JsonSerializer.Serialize(job, SerializerOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _warn?.Invoke($"synchronization benchmark: failed to write job ({ex.GetType().Name})");
        }
    }

    private SyncBenchmarkJob? LoadJob(string benchmarkId)
    {
        try
        {
            var path = JobPath(benchmarkId);
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<SyncBenchmarkJob>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke($"synchronization benchmark: corrupt job file ({ex.GetType().Name})");
            return null;
        }
    }

    private long? TryReadWorkingSet()
    {
        try
        {
            return _workingSetBytes();
        }
        catch
        {
            return null;
        }
    }

    private static long? TryWorkingSetBytes()
    {
        try
        {
            return Process.GetCurrentProcess().WorkingSet64;
        }
        catch
        {
            return null;
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed.Substring(0, maxLength);
    }
}
