using System;
using System.Collections.Generic;
using System.Text.Json;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SyncBenchmarkRunnerTests
{
    private static SyncBenchmarkRow Row(
        string key,
        SynchronizationState status,
        long offsetMs,
        double scaleFactor,
        double confidence,
        bool requiresReview = false,
        long runtimeMs = 100_000,
        long processingMs = 10,
        string? filterId = "flt_bench",
        string? pathHash = null)
    {
        var parts = key.Split('|');
        var itemId = parts.Length > 0 ? parts[0] : Guid.Empty.ToString("D");
        return new SyncBenchmarkRow
        {
            Key = key,
            FilterId = filterId,
            MediaItemId = itemId,
            RuntimeMs = runtimeMs,
            Status = status.ToString(),
            Method = SynchronizationMethod.SubtitleAnchors.ToString(),
            OffsetMs = offsetMs,
            ScaleFactor = scaleFactor,
            Confidence = confidence,
            RequiresReview = requiresReview,
            ProcessingMs = processingMs,
            PathHash = pathHash
        };
    }

    [Fact]
    public void Aggregate_CountsAndPercentiles_OverSyntheticOutcomes()
    {
        var rows = new List<SyncBenchmarkRow>
        {
            Row("k1", SynchronizationState.AlreadyAligned, 0, 1.0, 0.9),
            Row("k2", SynchronizationState.ConstantOffset, 1000, 1.0, 0.95),
            Row("k3", SynchronizationState.LinearDrift, 0, 1.001, 0.85),
            Row("k4", SynchronizationState.LowConfidence, 500, 1.0, 0.4, requiresReview: true),
            Row("k5", SynchronizationState.InsufficientEvidence, 0, 1.0, 0.0, requiresReview: true),
            Row("k6", SynchronizationState.PossibleDifferentEdition, 0, 1.0, 0.6, requiresReview: true),
            Row("k7", SynchronizationState.Failed, 0, 1.0, 0.0, requiresReview: true),
            Row("k8", SynchronizationState.ConstantOffset, 2000, 1.0, 0.9)
        };
        var truth = new Dictionary<string, SyncBenchmarkGroundTruth>
        {
            ["k1"] = new(0, 1.0),
            ["k2"] = new(1000, 1.0),
            ["k3"] = new(0, 1.0),
            ["k4"] = new(600, 1.0),
            ["k5"] = new(0, 1.0),
            ["k6"] = new(0, 1.0),
            ["k7"] = new(0, 1.0),
            ["k8"] = new(1500, 1.0)
        };

        var metrics = SyncBenchmarkRunner.Aggregate(rows, truth, toleranceMs: 250, peakWorkingSetDeltaMb: 12.5);

        Assert.Equal(8, metrics.Total);
        Assert.Equal(7, metrics.Analyzed);
        Assert.Equal(1, metrics.AlreadyAligned);
        Assert.Equal(2, metrics.ConstantOffset);
        Assert.Equal(1, metrics.LinearDrift);
        Assert.Equal(4, metrics.NeedsReview);
        Assert.Equal(1, metrics.InsufficientEvidence);
        Assert.Equal(1, metrics.Failed);
        Assert.Equal(1, metrics.SuspectedEditionMismatch);
        Assert.Equal(12.5, metrics.PeakWorkingSetDeltaMb);

        // Errors at runtime midpoint (50_000 ms): sorted [0,0,0,0,50,100,500].
        Assert.Equal(7, metrics.GroundTruthEvaluated);
        Assert.Equal(0, metrics.MedianErrorMs);
        Assert.Equal(500, metrics.P95ErrorMs);
        Assert.Equal(3, metrics.CorrectionsApplied); // k2, k3, k8
        Assert.Equal(1, metrics.FalsePositiveCount); // k8 error 500 > 250
        Assert.Equal(Math.Round(1 / 3.0, 4), metrics.FalsePositiveRate);
        Assert.Equal(10, metrics.AverageProcessingMs);
    }

    [Fact]
    public void Aggregate_WithoutGroundTruth_LeavesErrorAndFalsePositiveMetricsNull()
    {
        var rows = new List<SyncBenchmarkRow>
        {
            Row("a", SynchronizationState.ConstantOffset, 1000, 1.0, 0.9),
            Row("b", SynchronizationState.LinearDrift, -500, 0.96, 0.85)
        };

        var metrics = SyncBenchmarkRunner.Aggregate(rows, groundTruths: null);

        Assert.Equal(2, metrics.Total);
        Assert.Equal(2, metrics.Analyzed);
        Assert.Null(metrics.MedianErrorMs);
        Assert.Null(metrics.P95ErrorMs);
        Assert.Equal(0, metrics.GroundTruthEvaluated);
        Assert.Null(metrics.FalsePositiveCount);
        Assert.Null(metrics.FalsePositiveRate);
        Assert.Equal(2, metrics.CorrectionsApplied);
    }

    [Fact]
    public void Aggregate_EmptyRows_ReturnsZeroedMetrics()
    {
        var metrics = SyncBenchmarkRunner.Aggregate(new List<SyncBenchmarkRow>(), null);
        Assert.Equal(0, metrics.Total);
        Assert.Equal(0, metrics.Analyzed);
        Assert.Null(metrics.MedianErrorMs);
        Assert.Null(metrics.FalsePositiveRate);
        Assert.Equal(0, metrics.AverageProcessingMs);
    }

    [Fact]
    public void BuildReport_BoundsSize_TrimsRows_AndNeverIncludesMediaPaths()
    {
        var rows = new List<SyncBenchmarkRow>();
        for (var i = 0; i < 260; i++)
        {
            rows.Add(Row(
                $"item-{i}", SynchronizationState.ConstantOffset, i, 1.0, 0.9,
                pathHash: "sha256:abc123", filterId: "flt_bench"));
        }

        var report = SyncBenchmarkRunner.BuildReport(
            "benchmark-test", new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero), rows);
        var json = SyncBenchmarkRunner.SerializeReport(report);

        Assert.Equal(200, report.Items.Count);
        Assert.True(json.Length <= SyncBenchmarkRunner.MaxReportBytes);
        Assert.DoesNotContain("/media/", json);
        Assert.DoesNotContain("/mnt/", json);
        Assert.DoesNotContain("C:\\", json);
        Assert.Contains("\"dryRun\": true", json);
        Assert.Contains("\"playbackChanged\": false", json);
        Assert.Contains("\"note\":", json);

        var deserialized = JsonSerializer.Deserialize<SyncBenchmarkReport>(json);
        Assert.Equal("benchmark-test", deserialized!.BenchmarkId);
        Assert.True(deserialized.DryRun);
        Assert.Equal(200, deserialized.Items.Count);

        // Duplicate keys are de-duplicated deterministically.
        var dup = SyncBenchmarkRunner.BuildReport(
            "b", DateTimeOffset.UtcNow,
            new[] { Row("dup", SynchronizationState.ConstantOffset, 1, 1.0, 0.9), Row("dup", SynchronizationState.Failed, 0, 1.0, 0) });
        Assert.Single(dup.Items);
    }

    [Fact]
    public void ToRow_SerializesStatusAndMethodNames_AndCarriesNoPath()
    {
        var key = new SynchronizationKey(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "src", "S01E01", "flt_x", "rev_x");
        var result = new SynchronizationResult
        {
            Status = SynchronizationState.LinearDrift,
            Method = SynchronizationMethod.SubtitleTimingFingerprint,
            OffsetMs = 125,
            ScaleFactor = 0.999,
            Confidence = 0.87,
            RequiresReview = false
        };

        var row = SyncBenchmarkRunner.ToRow(key, 1000, result, processingMs: 42, pathHash: "hash-only");

        Assert.Equal(key.ToStorageKey(), row.Key);
        Assert.Equal("LinearDrift", row.Status);
        Assert.Equal("SubtitleTimingFingerprint", row.Method);
        Assert.Equal(125, row.OffsetMs);
        Assert.Equal(0.999, row.ScaleFactor);
        Assert.Equal(42, row.ProcessingMs);
        Assert.Equal("hash-only", row.PathHash);
        Assert.DoesNotContain("/", row.Key.Contains("path") ? row.Key : string.Empty);
    }

    [Fact]
    public void ComputeErrorMs_MatchesModelPredictionAtMidpoint()
    {
        var row = Row("k", SynchronizationState.LinearDrift, 100, 1.02, 0.9, runtimeMs: 100_000);
        Assert.Equal(0, SyncBenchmarkRunner.ComputeErrorMs(row, new SyncBenchmarkGroundTruth(100, 1.02)));
        // midpoint 50_000: predicted 50_000*1.02+100 = 51_100; truth 50_000*1+100 = 50_100 -> 1000.
        Assert.Equal(1000, SyncBenchmarkRunner.ComputeErrorMs(row, new SyncBenchmarkGroundTruth(100, 1.0)));
    }

    [Fact]
    public void Summarize_ReportsNotAvailableMetricsHonestly()
    {
        var summary = SyncBenchmarkRunner.Summarize(SyncBenchmarkRunner.Aggregate(
            new[] { Row("x", SynchronizationState.ConstantOffset, 100, 1.0, 0.9) }, null));
        Assert.Contains("medianErrorMs=n/a", summary);
        Assert.Contains("p95ErrorMs=n/a", summary);
        Assert.Contains("falsePositiveRate=n/a", summary);
    }
}
