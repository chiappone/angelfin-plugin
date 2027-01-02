using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>Immutable snapshot of the active (or most recent) generation job for live UI feedback.</summary>
public sealed record GenerationLiveSnapshot
{
    [JsonPropertyName("active")]
    public bool Active { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = "idle";

    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("itemTitle")]
    public string? ItemTitle { get; init; }

    [JsonPropertyName("stageIndex")]
    public int StageIndex { get; init; }

    [JsonPropertyName("totalStages")]
    public int TotalStages { get; init; }

    [JsonPropertyName("stageId")]
    public string? StageId { get; init; }

    [JsonPropertyName("stageDisplayName")]
    public string? StageDisplayName { get; init; }

    [JsonPropertyName("unitLabel")]
    public string UnitLabel { get; init; } = string.Empty;

    [JsonPropertyName("unitCurrent")]
    public int UnitCurrent { get; init; }

    [JsonPropertyName("unitTotal")]
    public int UnitTotal { get; init; }

    [JsonPropertyName("percent")]
    public double Percent { get; init; }

    [JsonPropertyName("subDetail")]
    public string? SubDetail { get; init; }

    [JsonPropertyName("hitsFound")]
    public int HitsFound { get; init; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset? StartedAtUtc { get; init; }

    [JsonPropertyName("stageStartedAtUtc")]
    public DateTimeOffset? StageStartedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset? UpdatedAtUtc { get; init; }

    [JsonPropertyName("elapsedSeconds")]
    public double ElapsedSeconds { get; init; }

    [JsonPropertyName("avgSecondsPerUnit")]
    public double? AvgSecondsPerUnit { get; init; }

    [JsonPropertyName("estimatedRemainingSeconds")]
    public double? EstimatedRemainingSeconds { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("recentLogs")]
    public IReadOnlyList<string> RecentLogs { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Thread-safe in-memory progress tracker surfaced by <c>GET /AngelFin/generation-live</c>
/// so the Generation UI can display live sheet/chunk progress, elapsed time,
/// seconds per sheet, ETA, hits found, and a rolling log tail.
/// </summary>
public sealed class GenerationLiveStatus
{
    public const int MaxLogLines = 40;

    public static GenerationLiveStatus Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Queue<string> _logs = new(MaxLogLines);

    private bool _active;
    private string _status = "idle";
    private string? _jobId;
    private string? _itemTitle;
    private int _stageIndex;
    private int _totalStages;
    private string? _stageId;
    private string? _stageDisplayName;
    private string _unitLabel = string.Empty;
    private int _unitCurrent;
    private int _unitTotal;
    private double _percent;
    private string? _subDetail;
    private int _hitsFound;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _stageStartedAtUtc;
    private DateTimeOffset? _updatedAtUtc;
    private string? _summary;

    public GenerationLiveStatus(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public void StartJob(string jobId, string? itemTitle, int totalStages)
    {
        lock (_lock)
        {
            var now = _utcNow();
            _active = true;
            _status = "running";
            _jobId = jobId;
            _itemTitle = string.IsNullOrWhiteSpace(itemTitle) ? jobId : itemTitle.Trim();
            _stageIndex = 0;
            _totalStages = Math.Max(0, totalStages);
            _stageId = null;
            _stageDisplayName = "Starting…";
            _unitLabel = string.Empty;
            _unitCurrent = 0;
            _unitTotal = 0;
            _percent = 0;
            _subDetail = null;
            _hitsFound = 0;
            _startedAtUtc = now;
            _stageStartedAtUtc = now;
            _updatedAtUtc = now;
            _summary = null;
            _logs.Clear();
            AppendLogLocked(now, $"Started generation for {_itemTitle}");
        }
    }

    public void StartStage(int stageIndex, string stageId, string stageDisplayName)
    {
        lock (_lock)
        {
            var now = _utcNow();
            _active = true;
            _status = "running";
            _stageIndex = Math.Max(1, stageIndex);
            _stageId = stageId;
            _stageDisplayName = stageDisplayName;
            _unitLabel = string.Empty;
            _unitCurrent = 0;
            _unitTotal = 0;
            _subDetail = null;
            _stageStartedAtUtc = now;
            _updatedAtUtc = now;
            if (_totalStages > 0)
            {
                _percent = Math.Clamp((_stageIndex - 1) * 100.0 / _totalStages, 0, 99.0);
            }

            AppendLogLocked(now, $"Stage {_stageIndex}/{Math.Max(_stageIndex, _totalStages)}: {stageDisplayName}");
        }
    }

    public void ReportUnit(
        string unitLabel,
        int current,
        int total,
        string? subDetail,
        int? hitsFound = null,
        string? logLine = null)
    {
        lock (_lock)
        {
            var now = _utcNow();
            _unitLabel = unitLabel ?? string.Empty;
            _unitCurrent = Math.Max(0, current);
            _unitTotal = Math.Max(0, total);
            _subDetail = subDetail;
            if (hitsFound is int h)
            {
                _hitsFound = Math.Max(0, h);
            }

            _updatedAtUtc = now;

            if (_totalStages > 0 && _unitTotal > 0)
            {
                var stageFraction = Math.Clamp((double)_unitCurrent / _unitTotal, 0, 1);
                var basePct = (_stageIndex - 1) * 100.0 / _totalStages;
                var spanPct = 100.0 / _totalStages;
                _percent = Math.Clamp(basePct + (stageFraction * spanPct), 0, 99.9);
            }

            if (!string.IsNullOrWhiteSpace(logLine))
            {
                AppendLogLocked(now, logLine);
            }
        }
    }

    public void Log(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        lock (_lock)
        {
            var now = _utcNow();
            _updatedAtUtc = now;
            AppendLogLocked(now, message);
        }
    }

    public void CompleteJob(string status, string? summary = null)
    {
        lock (_lock)
        {
            var now = _utcNow();
            _active = false;
            _status = string.IsNullOrWhiteSpace(status) ? "completed" : status;
            _summary = summary;
            _updatedAtUtc = now;
            if (string.Equals(_status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                _percent = 100.0;
            }

            if (!string.IsNullOrWhiteSpace(summary))
            {
                AppendLogLocked(now, summary);
            }
        }
    }

    public GenerationLiveSnapshot Snapshot()
    {
        lock (_lock)
        {
            var now = _active ? _utcNow() : (_updatedAtUtc ?? _utcNow());
            var elapsed = _startedAtUtc is DateTimeOffset s
                ? Math.Max(0, (now - s).TotalSeconds)
                : 0;

            double? avgPerUnit = null;
            double? etaSeconds = null;
            if (_active && _unitCurrent > 0 && _unitTotal > 0 && _stageStartedAtUtc is DateTimeOffset ss)
            {
                var stageElapsed = Math.Max(0, (now - ss).TotalSeconds);
                avgPerUnit = stageElapsed / _unitCurrent;
                var remaining = Math.Max(0, _unitTotal - _unitCurrent);
                etaSeconds = avgPerUnit.Value * remaining;
            }

            return new GenerationLiveSnapshot
            {
                Active = _active,
                Status = _status,
                JobId = _jobId,
                ItemTitle = _itemTitle,
                StageIndex = _stageIndex,
                TotalStages = _totalStages,
                StageId = _stageId,
                StageDisplayName = _stageDisplayName,
                UnitLabel = _unitLabel,
                UnitCurrent = _unitCurrent,
                UnitTotal = _unitTotal,
                Percent = Math.Round(_percent, 1),
                SubDetail = _subDetail,
                HitsFound = _hitsFound,
                StartedAtUtc = _startedAtUtc,
                StageStartedAtUtc = _stageStartedAtUtc,
                UpdatedAtUtc = _updatedAtUtc,
                ElapsedSeconds = Math.Round(elapsed, 1),
                AvgSecondsPerUnit = avgPerUnit is double a ? Math.Round(a, 1) : null,
                EstimatedRemainingSeconds = etaSeconds is double e ? Math.Round(e, 1) : null,
                Summary = _summary,
                RecentLogs = _logs.ToArray()
            };
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _active = false;
            _status = "idle";
            _jobId = null;
            _itemTitle = null;
            _stageIndex = 0;
            _totalStages = 0;
            _stageId = null;
            _stageDisplayName = null;
            _unitLabel = string.Empty;
            _unitCurrent = 0;
            _unitTotal = 0;
            _percent = 0;
            _subDetail = null;
            _hitsFound = 0;
            _startedAtUtc = null;
            _stageStartedAtUtc = null;
            _updatedAtUtc = null;
            _summary = null;
            _logs.Clear();
        }
    }

    private void AppendLogLocked(DateTimeOffset now, string line)
    {
        var stamp = now.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (_logs.Count >= MaxLogLines)
        {
            _logs.Dequeue();
        }

        _logs.Enqueue($"[{stamp}] {line}");
    }
}
