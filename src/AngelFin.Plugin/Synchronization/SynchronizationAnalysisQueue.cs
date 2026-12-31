using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Persisted state of one scheduled-analysis queue entry.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SynchronizationQueueState
{
    Queued,
    Running,
    Done,
    Failed,
    Canceled
}

/// <summary>One persistent synchronization-analysis queue entry (key fields only — no media paths).</summary>
public sealed class SynchronizationQueueEntry
{
    [JsonPropertyName("mediaItemId")]
    public string MediaItemId { get; set; } = string.Empty;

    [JsonPropertyName("mediaSourceId")]
    public string MediaSourceId { get; set; } = string.Empty;

    [JsonPropertyName("episodeKey")]
    public string EpisodeKey { get; set; } = string.Empty;

    [JsonPropertyName("filterId")]
    public string FilterId { get; set; } = string.Empty;

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    [JsonPropertyName("state")]
    public SynchronizationQueueState State { get; set; } = SynchronizationQueueState.Queued;

    [JsonPropertyName("enqueuedAtUtc")]
    public DateTimeOffset EnqueuedAtUtc { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset? StartedAtUtc { get; set; }

    [JsonPropertyName("finishedAtUtc")]
    public DateTimeOffset? FinishedAtUtc { get; set; }

    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    /// <summary>Wave 5: benchmark job id for benchmark-mode entries (null for normal analysis).</summary>
    [JsonPropertyName("benchmarkId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BenchmarkId { get; set; }

    public SynchronizationKey ToKey()
    {
        Guid.TryParse(MediaItemId, out var id);
        return new SynchronizationKey(
            id,
            MediaSourceId ?? string.Empty,
            EpisodeKey ?? string.Empty,
            FilterId ?? string.Empty,
            RevisionId);
    }

    internal SynchronizationQueueEntry Clone() => new()
    {
        MediaItemId = MediaItemId,
        MediaSourceId = MediaSourceId,
        EpisodeKey = EpisodeKey,
        FilterId = FilterId,
        RevisionId = RevisionId,
        State = State,
        EnqueuedAtUtc = EnqueuedAtUtc,
        StartedAtUtc = StartedAtUtc,
        FinishedAtUtc = FinishedAtUtc,
        Attempts = Attempts,
        LastError = LastError,
        Reason = Reason,
        BenchmarkId = BenchmarkId
    };
}

/// <summary>Queue counts surfaced to the dashboard/API.</summary>
public sealed record SynchronizationQueueCounts(
    int Queued,
    int Running,
    int Done,
    int Failed,
    int Canceled,
    int Total);

/// <summary>
/// Persistent, resumable, cancellable analysis queue (spec §16) at
/// <c>DataPath/angelfin/synchronization/analysis-queue.json</c>. Writes are
/// atomic (temp + overwrite move); loading is tolerant (corrupt/unreadable
/// files are treated as an empty queue + warning). Only key fields and short
/// error/reason text are stored — never media paths or subtitle text.
/// </summary>
public sealed class SynchronizationAnalysisQueue
{
    private const int MaxTextLength = 300;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;
    private readonly Action<string>? _warn;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly List<SynchronizationQueueEntry> _entries = new();
    private bool _paused;

    public SynchronizationAnalysisQueue(
        string directory,
        Action<string>? warn = null,
        Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("synchronization directory is required", nameof(directory));
        }

        _filePath = Path.Combine(directory, "analysis-queue.json");
        _warn = warn;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    public string FilePath => _filePath;

    /// <summary>Persisted pause flag (queue paused = task drains nothing).</summary>
    public bool Paused
    {
        get
        {
            lock (_sync)
            {
                return _paused;
            }
        }
        set
        {
            lock (_sync)
            {
                _paused = value;
                SaveLocked();
            }
        }
    }

    private sealed class QueueDocument
    {
        [JsonPropertyName("paused")]
        public bool Paused { get; set; }

        [JsonPropertyName("entries")]
        public List<SynchronizationQueueEntry> Entries { get; set; } = new();
    }

    /// <summary>Reloads the queue from disk (tolerant); returns a snapshot.</summary>
    public IReadOnlyList<SynchronizationQueueEntry> Load()
    {
        lock (_sync)
        {
            LoadLocked();
            return SnapshotLocked();
        }
    }

    /// <summary>Persists the current in-memory queue.</summary>
    public void Save()
    {
        lock (_sync)
        {
            SaveLocked();
        }
    }

    /// <summary>
    /// Enqueues a key unless already queued/running (dedupe by key). Failed
    /// entries may be re-queued until the 3-attempt cap; once the cap is
    /// reached only an explicit reanalyze re-queues them. Done entries are
    /// re-queued only on explicit reanalyze.
    /// </summary>
    public bool Enqueue(
        SynchronizationKey key,
        string? reason = null,
        bool explicitReanalyze = false,
        string? benchmarkId = null)
    {
        if (key is null)
        {
            return false;
        }

        var cleanBenchmarkId = Clean(benchmarkId);
        lock (_sync)
        {
            var existing = FindLocked(key, cleanBenchmarkId);
            var now = _clock();
            if (existing is not null)
            {
                switch (existing.State)
                {
                    case SynchronizationQueueState.Queued:
                    case SynchronizationQueueState.Running:
                        return false;
                    case SynchronizationQueueState.Failed:
                        if (existing.Attempts >= 3 && !explicitReanalyze)
                        {
                            return false;
                        }

                        if (explicitReanalyze)
                        {
                            existing.Attempts = 0;
                        }

                        existing.State = SynchronizationQueueState.Queued;
                        existing.EnqueuedAtUtc = now;
                        existing.StartedAtUtc = null;
                        existing.FinishedAtUtc = null;
                        existing.LastError = null;
                        existing.Reason = Clean(reason) ?? existing.Reason;
                        SaveLocked();
                        return true;
                    case SynchronizationQueueState.Done:
                        if (!explicitReanalyze)
                        {
                            return false;
                        }

                        existing.State = SynchronizationQueueState.Queued;
                        existing.Attempts = 0;
                        existing.EnqueuedAtUtc = now;
                        existing.StartedAtUtc = null;
                        existing.FinishedAtUtc = null;
                        existing.LastError = null;
                        existing.Reason = Clean(reason) ?? existing.Reason;
                        SaveLocked();
                        return true;
                    case SynchronizationQueueState.Canceled:
                        existing.State = SynchronizationQueueState.Queued;
                        existing.Attempts = 0;
                        existing.EnqueuedAtUtc = now;
                        existing.StartedAtUtc = null;
                        existing.FinishedAtUtc = null;
                        existing.LastError = null;
                        existing.Reason = Clean(reason) ?? existing.Reason;
                        SaveLocked();
                        return true;
                }
            }

            var entry = new SynchronizationQueueEntry
            {
                MediaItemId = key.MediaItemId.ToString("D"),
                MediaSourceId = key.MediaSourceId ?? string.Empty,
                EpisodeKey = key.EpisodeKey ?? string.Empty,
                FilterId = key.FilterId ?? string.Empty,
                RevisionId = key.RevisionId,
                State = SynchronizationQueueState.Queued,
                EnqueuedAtUtc = now,
                Attempts = 0,
                Reason = Clean(reason),
                BenchmarkId = cleanBenchmarkId
            };
            _entries.Add(entry);
            SaveLocked();
            return true;
        }
    }

    /// <summary>Atomically claims the oldest queued entry (state → Running) or null.</summary>
    public SynchronizationQueueEntry? DequeueNext()
    {
        lock (_sync)
        {
            SynchronizationQueueEntry? next = null;
            foreach (var entry in _entries)
            {
                if (entry.State != SynchronizationQueueState.Queued)
                {
                    continue;
                }

                if (next is null
                    || entry.EnqueuedAtUtc < next.EnqueuedAtUtc
                    || (entry.EnqueuedAtUtc == next.EnqueuedAtUtc
                        && string.CompareOrdinal(entry.FilterId, next.FilterId) < 0))
                {
                    next = entry;
                }
            }

            if (next is null)
            {
                return null;
            }

            next.State = SynchronizationQueueState.Running;
            next.StartedAtUtc = _clock();
            SaveLocked();
            return next.Clone();
        }
    }

    public bool Complete(SynchronizationKey key, string? benchmarkId = null)
    {
        lock (_sync)
        {
            var entry = FindLocked(key, Clean(benchmarkId));
            if (entry is null || entry.State != SynchronizationQueueState.Running)
            {
                return false;
            }

            entry.State = SynchronizationQueueState.Done;
            entry.FinishedAtUtc = _clock();
            entry.LastError = null;
            SaveLocked();
            return true;
        }
    }

    public bool Fail(SynchronizationKey key, string? error, string? benchmarkId = null)
    {
        lock (_sync)
        {
            var entry = FindLocked(key, Clean(benchmarkId));
            if (entry is null || entry.State != SynchronizationQueueState.Running)
            {
                return false;
            }

            entry.State = SynchronizationQueueState.Failed;
            entry.FinishedAtUtc = _clock();
            entry.Attempts++;
            entry.LastError = Clean(error);
            SaveLocked();
            return true;
        }
    }

    /// <summary>Cancellation path: claimed Running entry returns to Queued without counting an attempt.</summary>
    public bool Requeue(SynchronizationKey key, string? benchmarkId = null)
    {
        lock (_sync)
        {
            var entry = FindLocked(key, Clean(benchmarkId));
            if (entry is null || entry.State != SynchronizationQueueState.Running)
            {
                return false;
            }

            entry.State = SynchronizationQueueState.Queued;
            entry.StartedAtUtc = null;
            SaveLocked();
            return true;
        }
    }

    /// <summary>Cancels processing: clears ALL pending Queued entries (marks Canceled).</summary>
    public int CancelAll()
    {
        lock (_sync)
        {
            var canceled = 0;
            var now = _clock();
            foreach (var entry in _entries)
            {
                if (entry.State != SynchronizationQueueState.Queued)
                {
                    continue;
                }

                entry.State = SynchronizationQueueState.Canceled;
                entry.FinishedAtUtc = now;
                canceled++;
            }

            if (canceled > 0)
            {
                SaveLocked();
            }

            return canceled;
        }
    }

    /// <summary>Turns Running entries left by a crash back into Queued (attempts NOT incremented).</summary>
    public int RequireResumeAfterRestart()
    {
        lock (_sync)
        {
            var resumed = 0;
            foreach (var entry in _entries)
            {
                if (entry.State != SynchronizationQueueState.Running)
                {
                    continue;
                }

                entry.State = SynchronizationQueueState.Queued;
                entry.StartedAtUtc = null;
                resumed++;
            }

            if (resumed > 0)
            {
                SaveLocked();
            }

            return resumed;
        }
    }

    public bool HasEntry(SynchronizationKey key, string? benchmarkId = null)
    {
        if (key is null)
        {
            return false;
        }

        lock (_sync)
        {
            return FindLocked(key, Clean(benchmarkId)) is not null;
        }
    }

    public SynchronizationQueueCounts Counts()
    {
        lock (_sync)
        {
            return CountsLocked();
        }
    }

    private SynchronizationQueueCounts CountsLocked()
    {
        int queued = 0, running = 0, done = 0, failed = 0, canceled = 0;
        foreach (var entry in _entries)
        {
            switch (entry.State)
            {
                case SynchronizationQueueState.Queued:
                    queued++;
                    break;
                case SynchronizationQueueState.Running:
                    running++;
                    break;
                case SynchronizationQueueState.Done:
                    done++;
                    break;
                case SynchronizationQueueState.Failed:
                    failed++;
                    break;
                case SynchronizationQueueState.Canceled:
                    canceled++;
                    break;
            }
        }

        return new SynchronizationQueueCounts(queued, running, done, failed, canceled, _entries.Count);
    }

    private SynchronizationQueueEntry? FindLocked(SynchronizationKey key, string? benchmarkId = null)
    {
        var itemId = key.MediaItemId.ToString("D");
        var targetBenchmark = benchmarkId ?? string.Empty;
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.MediaItemId, itemId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.MediaSourceId ?? string.Empty, key.MediaSourceId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(entry.EpisodeKey ?? string.Empty, key.EpisodeKey ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.FilterId ?? string.Empty, key.FilterId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(entry.RevisionId ?? string.Empty, key.RevisionId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(entry.BenchmarkId ?? string.Empty, targetBenchmark, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    private List<SynchronizationQueueEntry> SnapshotLocked()
    {
        var snapshot = new List<SynchronizationQueueEntry>(_entries.Count);
        foreach (var entry in _entries)
        {
            snapshot.Add(entry.Clone());
        }

        return snapshot;
    }

    private void LoadLocked()
    {
        _entries.Clear();
        _paused = false;
        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var json = File.ReadAllText(_filePath);
            var document = JsonSerializer.Deserialize<QueueDocument>(json, SerializerOptions);
            if (document is null)
            {
                return;
            }

            _paused = document.Paused;
            if (document.Entries is not null)
            {
                foreach (var entry in document.Entries)
                {
                    if (entry is not null)
                    {
                        _entries.Add(entry);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization queue: corrupt or unreadable file {_filePath}, using empty queue ({ex.GetType().Name}: {ex.Message})");
            _entries.Clear();
            _paused = false;
        }
    }

    private void SaveLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var document = new QueueDocument
            {
                Paused = _paused,
                Entries = _entries
            };
            var tempPath = _filePath + ".tmp";
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization queue: failed to write {_filePath} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= MaxTextLength ? trimmed : trimmed.Substring(0, MaxTextLength);
    }
}

/// <summary>Per-run synchronization summary counters.</summary>
public sealed class SynchronizationAnalysisRunStats
{
    [JsonPropertyName("analyzed")]
    public int Analyzed { get; set; }

    [JsonPropertyName("aligned")]
    public int Aligned { get; set; }

    [JsonPropertyName("constantOffset")]
    public int ConstantOffset { get; set; }

    [JsonPropertyName("linearDrift")]
    public int LinearDrift { get; set; }

    [JsonPropertyName("needsReview")]
    public int NeedsReview { get; set; }

    [JsonPropertyName("insufficientEvidence")]
    public int InsufficientEvidence { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("medianResidualMs")]
    public long MedianResidualMs { get; set; }

    [JsonPropertyName("p95ResidualMs")]
    public long P95ResidualMs { get; set; }

    [JsonPropertyName("averageProcessingMs")]
    public long AverageProcessingMs { get; set; }

    [JsonPropertyName("peakWorkingSetMb")]
    public double? PeakWorkingSetMb { get; set; }
}

/// <summary>Persisted summary statistics (cumulative counters + last-run block).</summary>
public sealed class SynchronizationAnalysisStats
{
    [JsonPropertyName("lastRunAtUtc")]
    public DateTimeOffset? LastRunAtUtc { get; set; }

    [JsonPropertyName("analyzedTotal")]
    public int AnalyzedTotal { get; set; }

    [JsonPropertyName("aligned")]
    public int Aligned { get; set; }

    [JsonPropertyName("constantOffset")]
    public int ConstantOffset { get; set; }

    [JsonPropertyName("linearDrift")]
    public int LinearDrift { get; set; }

    [JsonPropertyName("needsReview")]
    public int NeedsReview { get; set; }

    [JsonPropertyName("insufficientEvidence")]
    public int InsufficientEvidence { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("medianResidualMs")]
    public long MedianResidualMs { get; set; }

    [JsonPropertyName("p95ResidualMs")]
    public long P95ResidualMs { get; set; }

    [JsonPropertyName("averageProcessingMs")]
    public long AverageProcessingMs { get; set; }

    [JsonPropertyName("peakWorkingSetMb")]
    public double? PeakWorkingSetMb { get; set; }

    [JsonPropertyName("lastRun")]
    public SynchronizationAnalysisRunStats? LastRun { get; set; }

    /// <summary>Adds a completed run's counters to the cumulative totals.</summary>
    public void ApplyRun(SynchronizationAnalysisRunStats run, DateTimeOffset runAtUtc)
    {
        ArgumentNullException.ThrowIfNull(run);
        LastRunAtUtc = runAtUtc;
        LastRun = run;
        AnalyzedTotal += run.Analyzed;
        Aligned += run.Aligned;
        ConstantOffset += run.ConstantOffset;
        LinearDrift += run.LinearDrift;
        NeedsReview += run.NeedsReview;
        InsufficientEvidence += run.InsufficientEvidence;
        Failed += run.Failed;
        MedianResidualMs = run.MedianResidualMs;
        P95ResidualMs = run.P95ResidualMs;
        AverageProcessingMs = run.AverageProcessingMs;
        PeakWorkingSetMb = run.PeakWorkingSetMb;
    }
}

/// <summary>
/// Tolerant JSON store for <see cref="SynchronizationAnalysisStats"/> at
/// <c>DataPath/angelfin/synchronization/analysis-stats.json</c>.
/// </summary>
public sealed class SynchronizationAnalysisStatsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly Action<string>? _warn;
    private readonly object _sync = new();

    public SynchronizationAnalysisStatsStore(string directory, Action<string>? warn = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("synchronization directory is required", nameof(directory));
        }

        _filePath = Path.Combine(directory, "analysis-stats.json");
        _warn = warn;
    }

    public string FilePath => _filePath;

    public SynchronizationAnalysisStats Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new SynchronizationAnalysisStats();
            }

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<SynchronizationAnalysisStats>(json, SerializerOptions)
                ?? new SynchronizationAnalysisStats();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization stats: corrupt or unreadable file {_filePath} ({ex.GetType().Name}: {ex.Message})");
            return new SynchronizationAnalysisStats();
        }
    }

    public void Save(SynchronizationAnalysisStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        lock (_sync)
        {
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = _filePath + ".tmp";
                using (var stream = File.Create(tempPath))
                {
                    JsonSerializer.Serialize(stream, stats, SerializerOptions);
                }

                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn?.Invoke(
                    $"synchronization stats: failed to write {_filePath} ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }

    /// <summary>Loads, applies one run and saves; returns the updated stats.</summary>
    public SynchronizationAnalysisStats RecordRun(SynchronizationAnalysisRunStats run, DateTimeOffset runAtUtc)
    {
        var stats = Load();
        stats.ApplyRun(run, runAtUtc);
        Save(stats);
        return stats;
    }
}
