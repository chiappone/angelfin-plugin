using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Optional caller-supplied ground truth for one benchmark item.</summary>
public sealed record SyncBenchmarkGroundTruth(long? OffsetMs, double? Scale);

/// <summary>One diagnostic benchmark row (key/status/timing only — no media paths).</summary>
public sealed class SyncBenchmarkRow
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("filterId")]
    public string? FilterId { get; set; }

    [JsonPropertyName("mediaItemId")]
    public string? MediaItemId { get; set; }

    [JsonPropertyName("mediaSourceId")]
    public string? MediaSourceId { get; set; }

    [JsonPropertyName("episodeKey")]
    public string? EpisodeKey { get; set; }

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    [JsonPropertyName("runtimeMs")]
    public long? RuntimeMs { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = SynchronizationState.NotAnalyzed.ToString();

    [JsonPropertyName("method")]
    public string Method { get; set; } = SynchronizationMethod.None.ToString();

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

    [JsonPropertyName("pathHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PathHash { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
}

/// <summary>Aggregated benchmark metrics (no fabricated numbers: null when not measurable).</summary>
public sealed class SyncBenchmarkMetrics
{
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("analyzed")]
    public int Analyzed { get; set; }

    [JsonPropertyName("alreadyAligned")]
    public int AlreadyAligned { get; set; }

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

    [JsonPropertyName("suspectedEditionMismatch")]
    public int SuspectedEditionMismatch { get; set; }

    [JsonPropertyName("medianErrorMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MedianErrorMs { get; set; }

    [JsonPropertyName("p95ErrorMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? P95ErrorMs { get; set; }

    [JsonPropertyName("averageProcessingMs")]
    public long AverageProcessingMs { get; set; }

    [JsonPropertyName("peakWorkingSetDeltaMb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PeakWorkingSetDeltaMb { get; set; }

    [JsonPropertyName("correctionsApplied")]
    public int CorrectionsApplied { get; set; }

    [JsonPropertyName("groundTruthEvaluated")]
    public int GroundTruthEvaluated { get; set; }

    [JsonPropertyName("falsePositiveCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FalsePositiveCount { get; set; }

    [JsonPropertyName("falsePositiveRate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FalsePositiveRate { get; set; }
}

/// <summary>Persisted benchmark report shape (benchmark-&lt;utc-timestamp&gt;.json).</summary>
public sealed class SyncBenchmarkReport
{
    [JsonPropertyName("benchmarkId")]
    public string BenchmarkId { get; set; } = string.Empty;

    [JsonPropertyName("generatedAtUtc")]
    public DateTimeOffset GeneratedAtUtc { get; set; }

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; } = true;

    [JsonPropertyName("playbackChanged")]
    public bool PlaybackChanged { get; set; }

    [JsonPropertyName("manualRecordsWritten")]
    public bool ManualRecordsWritten { get; set; }

    [JsonPropertyName("cachedResultsWritten")]
    public bool CachedResultsWritten { get; set; }

    [JsonPropertyName("metrics")]
    public SyncBenchmarkMetrics Metrics { get; set; } = new();

    [JsonPropertyName("items")]
    public List<SyncBenchmarkRow> Items { get; set; } = new();

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;
}

/// <summary>
/// Wave 5 pure benchmark aggregation/report builder (spec §19). Evaluates
/// synthetic or real analyzer outcomes without touching playback, manual
/// records or live cached results. Real-world numbers require running the tool
/// against local media — nothing here fabricates a result.
/// </summary>
public static class SyncBenchmarkRunner
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxReportBytes = 512 * 1024;
    public const double DefaultGroundTruthToleranceMs = 250;

    public const string ReportNote =
        "Dry-run diagnostic benchmark only: playback behaviour, manual records and live cached results were not modified. " +
        "Real-world results require running this tool against local media; no numbers are fabricated.";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Aggregates counts, prediction error percentiles and false-positive rate.</summary>
    public static SyncBenchmarkMetrics Aggregate(
        IReadOnlyList<SyncBenchmarkRow>? rows,
        IReadOnlyDictionary<string, SyncBenchmarkGroundTruth>? groundTruths = null,
        double toleranceMs = DefaultGroundTruthToleranceMs,
        double? peakWorkingSetDeltaMb = null)
    {
        var metrics = new SyncBenchmarkMetrics
        {
            PeakWorkingSetDeltaMb = peakWorkingSetDeltaMb
        };
        if (rows is null || rows.Count == 0)
        {
            return metrics;
        }

        var errors = new List<long>();
        var correctionsWithTruth = 0;
        var falsePositives = 0;
        long totalProcessingMs = 0;

        foreach (var row in rows)
        {
            if (row is null)
            {
                continue;
            }

            metrics.Total++;
            totalProcessingMs += Math.Max(0, row.ProcessingMs);

            var status = ParseStatus(row.Status);
            var failed = status == SynchronizationState.Failed;
            if (!failed)
            {
                metrics.Analyzed++;
            }

            switch (status)
            {
                case SynchronizationState.AlreadyAligned:
                    metrics.AlreadyAligned++;
                    break;
                case SynchronizationState.ConstantOffset:
                    metrics.ConstantOffset++;
                    break;
                case SynchronizationState.LinearDrift:
                    metrics.LinearDrift++;
                    break;
                case SynchronizationState.InsufficientEvidence:
                    metrics.InsufficientEvidence++;
                    break;
                case SynchronizationState.Failed:
                    metrics.Failed++;
                    break;
                case SynchronizationState.PossibleDifferentEdition:
                    metrics.SuspectedEditionMismatch++;
                    break;
            }

            if (row.RequiresReview
                || status is SynchronizationState.LowConfidence
                    or SynchronizationState.PossibleDifferentEdition)
            {
                metrics.NeedsReview++;
            }

            var isCorrection = status is SynchronizationState.ConstantOffset or SynchronizationState.LinearDrift;
            if (isCorrection)
            {
                metrics.CorrectionsApplied++;
            }

            if (!failed && groundTruths is not null
                && !string.IsNullOrEmpty(row.Key)
                && groundTruths.TryGetValue(row.Key, out var truth)
                && truth is not null)
            {
                var error = ComputeErrorMs(row, truth);
                metrics.GroundTruthEvaluated++;
                errors.Add(error);

                if (isCorrection)
                {
                    correctionsWithTruth++;
                    if (error > toleranceMs)
                    {
                        falsePositives++;
                    }
                }
            }
        }

        metrics.AverageProcessingMs = metrics.Total > 0
            ? (long)Math.Round(totalProcessingMs / (double)metrics.Total, MidpointRounding.AwayFromZero)
            : 0;

        if (errors.Count > 0)
        {
            metrics.MedianErrorMs = Median(errors);
            metrics.P95ErrorMs = NearestRank(errors, 0.95);
        }

        if (correctionsWithTruth > 0)
        {
            metrics.FalsePositiveCount = falsePositives;
            metrics.FalsePositiveRate = Math.Round(falsePositives / (double)correctionsWithTruth, 4);
        }

        return metrics;
    }

    /// <summary>Builds the persisted report from completed rows (bounded size).</summary>
    public static SyncBenchmarkReport BuildReport(
        string benchmarkId,
        DateTimeOffset generatedAtUtc,
        IReadOnlyList<SyncBenchmarkRow>? rows,
        IReadOnlyDictionary<string, SyncBenchmarkGroundTruth>? groundTruths = null,
        double? peakWorkingSetDeltaMb = null,
        double toleranceMs = DefaultGroundTruthToleranceMs)
    {
        var bounded = new List<SyncBenchmarkRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (rows is not null)
        {
            foreach (var row in rows)
            {
                if (row is null || bounded.Count >= MaxLimit)
                {
                    break;
                }

                var key = row.Key ?? string.Empty;
                if (!seen.Add(key))
                {
                    continue;
                }

                // Never persist media paths: strip anything path-like defensively.
                bounded.Add(new SyncBenchmarkRow
                {
                    Key = key,
                    FilterId = row.FilterId,
                    MediaItemId = row.MediaItemId,
                    MediaSourceId = row.MediaSourceId,
                    EpisodeKey = row.EpisodeKey,
                    RevisionId = row.RevisionId,
                    RuntimeMs = row.RuntimeMs,
                    Status = row.Status,
                    Method = row.Method,
                    OffsetMs = row.OffsetMs,
                    ScaleFactor = row.ScaleFactor,
                    Confidence = row.Confidence,
                    RequiresReview = row.RequiresReview,
                    ProcessingMs = row.ProcessingMs,
                    PathHash = row.PathHash,
                    Error = row.Error
                });
            }
        }

        return new SyncBenchmarkReport
        {
            BenchmarkId = benchmarkId ?? string.Empty,
            GeneratedAtUtc = generatedAtUtc,
            DryRun = true,
            PlaybackChanged = false,
            ManualRecordsWritten = false,
            CachedResultsWritten = false,
            Metrics = Aggregate(bounded, groundTruths, toleranceMs, peakWorkingSetDeltaMb),
            Items = bounded,
            Note = ReportNote
        };
    }

    /// <summary>Serializes a report with a hard size bound; never throws.</summary>
    public static string SerializeReport(SyncBenchmarkReport? report)
    {
        if (report is null)
        {
            return "{}";
        }

        try
        {
            var json = JsonSerializer.Serialize(report, SerializerOptions);
            if (json.Length <= MaxReportBytes)
            {
                return json;
            }

            var compact = new SyncBenchmarkReport
            {
                BenchmarkId = report.BenchmarkId,
                GeneratedAtUtc = report.GeneratedAtUtc,
                DryRun = report.DryRun,
                PlaybackChanged = report.PlaybackChanged,
                ManualRecordsWritten = report.ManualRecordsWritten,
                CachedResultsWritten = report.CachedResultsWritten,
                Metrics = report.Metrics,
                Items = new List<SyncBenchmarkRow>(),
                Note = report.Note.Length <= 2000 ? report.Note : report.Note.Substring(0, 2000)
            };
            json = JsonSerializer.Serialize(compact, SerializerOptions);
            return json.Length <= MaxReportBytes
                ? json
                : json.Substring(0, MaxReportBytes);
        }
        catch
        {
            return "{}";
        }
    }

    public static SyncBenchmarkRow ToRow(
        SynchronizationKey? key,
        long? runtimeMs,
        SynchronizationResult? result,
        long processingMs,
        string? pathHash = null,
        string? error = null)
    {
        var status = result?.Status ?? SynchronizationState.Failed;
        return new SyncBenchmarkRow
        {
            Key = key?.ToStorageKey() ?? string.Empty,
            FilterId = key?.FilterId,
            MediaItemId = key?.MediaItemId.ToString("D"),
            MediaSourceId = key?.MediaSourceId,
            EpisodeKey = key?.EpisodeKey,
            RevisionId = key?.RevisionId,
            RuntimeMs = runtimeMs,
            Status = status.ToString(),
            Method = (result?.Method ?? SynchronizationMethod.None).ToString(),
            OffsetMs = result?.OffsetMs ?? 0,
            ScaleFactor = result?.ScaleFactor ?? 1.0,
            Confidence = result?.Confidence ?? 0,
            RequiresReview = result?.RequiresReview ?? true,
            ProcessingMs = Math.Max(0, processingMs),
            PathHash = pathHash,
            Error = error ?? (status == SynchronizationState.Failed ? result?.ReviewReason : null)
        };
    }

    public static long ComputeErrorMs(SyncBenchmarkRow row, SyncBenchmarkGroundTruth truth)
    {
        var targetOffset = truth.OffsetMs ?? 0;
        var targetScale = truth.Scale is double s && double.IsFinite(s) ? s : 1.0;
        if (row.RuntimeMs is long runtime && runtime > 0)
        {
            var midpoint = runtime / 2.0;
            var predicted = midpoint * row.ScaleFactor + row.OffsetMs;
            var expected = midpoint * targetScale + targetOffset;
            return (long)Math.Round(Math.Abs(predicted - expected), MidpointRounding.AwayFromZero);
        }

        return (long)Math.Round(Math.Abs((double)(row.OffsetMs - targetOffset)), MidpointRounding.AwayFromZero);
    }

    private static SynchronizationState ParseStatus(string? status) =>
        Enum.TryParse<SynchronizationState>(status, ignoreCase: false, out var parsed)
            ? parsed
            : SynchronizationState.NotAnalyzed;

    private static long Median(IReadOnlyList<long> values)
    {
        var sorted = new List<long>(values);
        sorted.Sort();
        var middle = sorted.Count / 2;
        if (sorted.Count % 2 == 1)
        {
            return sorted[middle];
        }

        return (long)Math.Round(
            (sorted[middle - 1] + (double)sorted[middle]) / 2.0,
            MidpointRounding.AwayFromZero);
    }

    private static long NearestRank(IReadOnlyList<long> values, double percentile)
    {
        var sorted = new List<long>(values);
        sorted.Sort();
        var rank = (int)Math.Ceiling(percentile * sorted.Count);
        rank = Math.Clamp(rank, 1, sorted.Count);
        return sorted[rank - 1];
    }

    /// <summary>Human-readable summary line for responses/scripts.</summary>
    public static string Summarize(SyncBenchmarkMetrics? metrics)
    {
        if (metrics is null)
        {
            return "no benchmark metrics yet";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"total={metrics.Total} analyzed={metrics.Analyzed} aligned={metrics.AlreadyAligned} constant={metrics.ConstantOffset} drift={metrics.LinearDrift} review={metrics.NeedsReview} insufficient={metrics.InsufficientEvidence} failed={metrics.Failed} editionMismatch={metrics.SuspectedEditionMismatch} medianErrorMs={metrics.MedianErrorMs?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} p95ErrorMs={metrics.P95ErrorMs?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} avgProcessingMs={metrics.AverageProcessingMs} peakWorkingSetDeltaMb={metrics.PeakWorkingSetDeltaMb?.ToString("0.##", CultureInfo.InvariantCulture) ?? "n/a"} falsePositiveRate={metrics.FalsePositiveRate?.ToString("0.####", CultureInfo.InvariantCulture) ?? "n/a"}");
    }
}
