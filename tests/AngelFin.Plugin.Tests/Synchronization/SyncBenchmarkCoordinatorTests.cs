using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SyncBenchmarkCoordinatorTests : IDisposable
{
    private readonly string _dir;
    private readonly string _benchmarkDir;
    private readonly string _queueDir;
    private readonly SyncBenchmarkCoordinator? _priorCoordinator;
    private readonly SynchronizationAnalysisQueue? _priorQueue;

    public SyncBenchmarkCoordinatorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-benchmark-tests", Guid.NewGuid().ToString("N"));
        _benchmarkDir = Path.Combine(_dir, "synchronization", "benchmark");
        _queueDir = Path.Combine(_dir, "synchronization");
        Directory.CreateDirectory(_benchmarkDir);
        _priorCoordinator = AngelFinRuntime.SynchronizationBenchmark;
        _priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
    }

    public void Dispose()
    {
        AngelFinRuntime.SynchronizationBenchmark = _priorCoordinator;
        AngelFinRuntime.SynchronizationAnalysisQueue = _priorQueue;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class FakeService : IFilterSynchronizationService
    {
        public SynchronizationSettings Settings => new SynchronizationSettings { Enabled = true }.Clamp();

        public int AnalyzeCalls { get; private set; }
        public int BenchmarkCalls { get; private set; }

        public SynchronizationApplication ApplyForPlayback(SyncContext context, FilterDocument timeline) =>
            SynchronizationApplication.Identity(timeline, null);

        public ManualTimingAdjustment SetManualOffset(SynchronizationKey key, long offsetMs, long? localRuntimeMs, string fileIdentity) =>
            throw new NotSupportedException();

        public bool ResetManualOffset(SynchronizationKey key) => false;

        public ManualTimingAdjustment SetDisabled(SynchronizationKey key, bool disabled, long? localRuntimeMs, string fileIdentity) =>
            throw new NotSupportedException();

        public SynchronizationResult? GetResult(SynchronizationKey key) => null;

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) => null;

        public IReadOnlyList<SynchronizationResult> ListResults() => Array.Empty<SynchronizationResult>();

        public IReadOnlyList<ManualTimingAdjustment> ListManual() => Array.Empty<ManualTimingAdjustment>();

        public Task<SynchronizationResult> AnalyzeAsync(
            SynchronizationKey key, Guid itemId, long? runtimeMs, CancellationToken cancellationToken = default)
        {
            AnalyzeCalls++;
            return Task.FromResult(new SynchronizationResult
            {
                MediaItemId = key.MediaItemId.ToString("D"),
                FilterId = key.FilterId,
                RevisionId = key.RevisionId,
                Status = SynchronizationState.ConstantOffset,
                Method = SynchronizationMethod.SubtitleAnchors,
                OffsetMs = 1200,
                Confidence = 0.9
            });
        }

        public Task<SynchronizationResult> AnalyzeBenchmarkAsync(
            SynchronizationKey key, Guid itemId, long? runtimeMs, CancellationToken cancellationToken = default)
        {
            BenchmarkCalls++;
            return Task.FromResult(new SynchronizationResult
            {
                MediaItemId = key.MediaItemId.ToString("D"),
                FilterId = key.FilterId,
                RevisionId = key.RevisionId,
                Status = SynchronizationState.ConstantOffset,
                Method = SynchronizationMethod.SubtitleAnchors,
                OffsetMs = 1200,
                Confidence = 0.9
            });
        }

        public Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key) => Task.FromResult<SynchronizationResult?>(null);

        public bool Invalidate(SynchronizationKey key) => false;
    }

    private sealed class SyncProgress : IProgress<double>
    {
        public List<double> Values { get; } = new();
        public void Report(double value) => Values.Add(value);
    }

    private static SyncBenchmarkJobItem Item(SynchronizationKey key, long runtimeMs = 100_000, long? gtOffset = null, double? gtScale = null) => new()
    {
        Key = key.ToStorageKey(),
        FilterId = key.FilterId,
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId,
        EpisodeKey = key.EpisodeKey,
        RevisionId = key.RevisionId,
        RuntimeMs = runtimeMs,
        GroundTruthOffsetMs = gtOffset,
        GroundTruthScale = gtScale,
        PathHash = "pathhash-abc"
    };

    [Fact]
    public void Coordinator_FinalizesJob_AndWritesBoundedReportFile()
    {
        var workspaceStart = 1_000_000L;
        var workspaceNow = 5L * 1024 * 1024 + workspaceStart;
        var beforeCreate = true;
        var tick = 0;
        var coordinator = new SyncBenchmarkCoordinator(
            _benchmarkDir,
            clock: () => new DateTimeOffset(2026, 12, 31, 12, 0, tick++, TimeSpan.Zero),
            workingSetBytes: () =>
            {
                if (beforeCreate)
                {
                    beforeCreate = false;
                    return workspaceStart;
                }

                return workspaceNow;
            });

        var key1 = new SynchronizationKey(Guid.Parse("11111111-1111-1111-1111-111111111111"), "", "", "flt_b1", "rev_b1");
        var key2 = new SynchronizationKey(Guid.Parse("22222222-2222-2222-2222-222222222222"), "", "", "flt_b2", "rev_b2");
        var job = coordinator.CreateJob(new[] { Item(key1, gtOffset: 1200), Item(key2) }, limit: 50);
        Assert.Equal(2, job.TotalItems);
        Assert.Equal("Queued", job.Status);

        var r1 = coordinator.RecordResult(job.BenchmarkId, key1, new SynchronizationResult
        {
            MediaItemId = key1.MediaItemId.ToString("D"),
            FilterId = key1.FilterId,
            RevisionId = key1.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 1200,
            Confidence = 0.9
        }, processingMs: 15);
        Assert.NotNull(r1);
        Assert.Equal(1, r1!.CompletedItems);
        Assert.Equal("Queued", r1.Status);

        var r2 = coordinator.RecordResult(job.BenchmarkId, key2, new SynchronizationResult
        {
            MediaItemId = key2.MediaItemId.ToString("D"),
            FilterId = key2.FilterId,
            RevisionId = key2.RevisionId,
            Status = SynchronizationState.Failed,
            RequiresReview = true,
            ReviewReason = "boom"
        }, processingMs: 5);
        Assert.NotNull(r2);
        Assert.Equal(2, r2!.CompletedItems);
        Assert.Equal("Completed", r2.Status);
        Assert.NotNull(r2.ReportFile);
        Assert.NotNull(r2.Summary);
        Assert.Equal(2, r2.Summary!.Total);
        Assert.Equal(1, r2.Summary.Failed);
        Assert.Equal(1, r2.Summary.ConstantOffset);
        Assert.Equal(0, r2.Summary.MedianErrorMs);
        Assert.Equal(5.0, r2.Summary.PeakWorkingSetDeltaMb);

        var reportPath = Path.Combine(_benchmarkDir, r2.ReportFile!);
        Assert.True(File.Exists(reportPath));
        var json = File.ReadAllText(reportPath);
        Assert.True(json.Length <= SyncBenchmarkRunner.MaxReportBytes);
        Assert.Contains("pathhash-abc", json);
        Assert.DoesNotContain("/media/", json);
        Assert.DoesNotContain("mediaPath", json);

        // Idempotent: duplicate record does not double count.
        var again = coordinator.RecordResult(job.BenchmarkId, key1, null, 99);
        Assert.Equal(2, again!.CompletedItems);

        Assert.Null(coordinator.GetJob(""));
        Assert.Null(coordinator.GetJob("../escape"));
        Assert.Null(coordinator.GetJob("missing-id"));
    }

    [Fact]
    public void Coordinator_EmptyJob_StaysQueuedUntilRecorded()
    {
        var coordinator = new SyncBenchmarkCoordinator(_benchmarkDir);
        var job = coordinator.CreateJob(new List<SyncBenchmarkJobItem>(), 10);
        Assert.Equal(0, job.TotalItems);
        Assert.Equal("Queued", job.Status);
    }

    [Fact]
    public async Task Task_BenchmarkEntries_DrainWithoutTouchingLiveStats()
    {
        var queue = new SynchronizationAnalysisQueue(_queueDir);
        var stats = new SynchronizationAnalysisStatsStore(_queueDir);
        var coordinator = new SyncBenchmarkCoordinator(_benchmarkDir);
        AngelFinRuntime.SynchronizationAnalysisQueue = queue;
        AngelFinRuntime.SynchronizationBenchmark = coordinator;

        var key = new SynchronizationKey(Guid.Parse("33333333-3333-3333-3333-333333333333"), "", "", "flt_task_bench", "rev_1");
        var job = coordinator.CreateJob(new[] { Item(key) }, 10);
        Assert.True(queue.Enqueue(key, "benchmark", explicitReanalyze: true, benchmarkId: job.BenchmarkId));
        Assert.Equal(1, queue.Counts().Queued);

        var service = new FakeService();
        var task = new SynchronizationAnalysisTask(queue, service, stats, _ => { }, benchmark: coordinator);
        await task.ExecuteAsync(new SyncProgress(), CancellationToken.None);

        Assert.Equal(1, service.BenchmarkCalls);
        Assert.Equal(0, service.AnalyzeCalls);
        Assert.Equal(1, queue.Counts().Done);
        var completed = coordinator.GetJob(job.BenchmarkId);
        Assert.NotNull(completed);
        Assert.Equal("Completed", completed!.Status);
        Assert.Equal(1, completed.CompletedItems);
        Assert.NotNull(completed.Summary);
        Assert.Equal(1, completed.Summary!.ConstantOffset);
        Assert.NotNull(completed.ReportFile);
        Assert.False(File.Exists(stats.FilePath));
    }

    [Fact]
    public void Queue_DistinguishesBenchmarkEntriesFromNormalEntries()
    {
        var queue = new SynchronizationAnalysisQueue(_queueDir);
        var key = new SynchronizationKey(Guid.Parse("44444444-4444-4444-4444-444444444444"), "", "", "flt_q", "rev_q");

        Assert.True(queue.Enqueue(key, "normal"));
        Assert.True(queue.Enqueue(key, "benchmark", explicitReanalyze: true, benchmarkId: "benchmark-1"));
        Assert.True(queue.HasEntry(key));
        Assert.True(queue.HasEntry(key, "benchmark-1"));
        Assert.False(queue.HasEntry(key, "benchmark-2"));
        Assert.Equal(2, queue.Counts().Total);

        var first = queue.DequeueNext();
        Assert.NotNull(first);
        Assert.Null(first!.BenchmarkId);
        Assert.True(queue.Complete(key));
    }

    [Fact]
    public void Controller_BenchmarkEndpoints_DegradeSafely()
    {
        var prior = AngelFinRuntime.SynchronizationBenchmark;
        try
        {
            AngelFinRuntime.SynchronizationBenchmark = null;
            var controller = new AngelFinSynchronizationController
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var unavailable = Assert.IsType<OkObjectResult>(controller.GetBenchmark("missing"));
            var unavailableJson = JsonSerializer.Serialize(unavailable.Value);
            Assert.Contains("\"ok\":false", unavailableJson);

            var postUnavailable = Assert.IsType<OkObjectResult>(controller.RunBenchmarkCore(null));
            Assert.Contains("\"ok\":false", JsonSerializer.Serialize(postUnavailable.Value));

            AngelFinRuntime.SynchronizationBenchmark = new SyncBenchmarkCoordinator(_benchmarkDir);
            var badId = Assert.IsType<BadRequestObjectResult>(controller.GetBenchmark("../bad"));
            Assert.Equal(400, badId.StatusCode);
            var missing = Assert.IsType<NotFoundObjectResult>(controller.GetBenchmark("benchmark-not-there"));
            Assert.Equal(404, missing.StatusCode);
        }
        finally
        {
            AngelFinRuntime.SynchronizationBenchmark = prior;
        }
    }
}
