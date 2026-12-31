using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Synchronization;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationAnalysisTaskTests : IDisposable
{
    private sealed class SyncProgress : IProgress<double>
    {
        private readonly object _lock = new();
        public List<double> Values { get; } = new();

        public void Report(double value)
        {
            lock (_lock)
            {
                Values.Add(value);
            }
        }
    }

    private sealed class FakeService : IFilterSynchronizationService
    {
        private readonly object _lock = new();
        private readonly Func<SynchronizationKey, CancellationToken, Task<SynchronizationResult>> _handler;

        public FakeService(
            SynchronizationSettings settings,
            Func<SynchronizationKey, CancellationToken, Task<SynchronizationResult>> handler)
        {
            Settings = settings;
            _handler = handler;
        }

        public SynchronizationSettings Settings { get; set; }

        public int Calls { get; private set; }

        public int Active { get; private set; }

        public int MaxActive { get; private set; }

        public SynchronizationKey? LastKey { get; private set; }

        public async Task<SynchronizationResult> AnalyzeAsync(
            SynchronizationKey key,
            Guid itemId,
            long? runtimeMs,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                Calls++;
                LastKey = key;
                Active++;
                if (Active > MaxActive)
                {
                    MaxActive = Active;
                }
            }

            try
            {
                return await _handler(key, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    Active--;
                }
            }
        }

        public SynchronizationApplication ApplyForPlayback(SyncContext context, FilterDocument timeline) =>
            SynchronizationApplication.Identity(timeline, null);

        public ManualTimingAdjustment SetManualOffset(SynchronizationKey key, long offsetMs, long? localRuntimeMs, string fileIdentity) =>
            new();

        public bool ResetManualOffset(SynchronizationKey key) => false;

        public ManualTimingAdjustment SetDisabled(SynchronizationKey key, bool disabled, long? localRuntimeMs, string fileIdentity) =>
            new();

        public SynchronizationResult? GetResult(SynchronizationKey key) => null;

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) => null;

        public IReadOnlyList<SynchronizationResult> ListResults() => Array.Empty<SynchronizationResult>();

        public IReadOnlyList<ManualTimingAdjustment> ListManual() => Array.Empty<ManualTimingAdjustment>();

        public Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key) =>
            Task.FromResult<SynchronizationResult?>(null);

        public bool Invalidate(SynchronizationKey key) => false;
    }

    private readonly string _dir;
    private readonly SynchronizationAnalysisQueue _queue;
    private readonly SynchronizationAnalysisStatsStore _stats;
    private readonly List<string> _warnings = new();

    public SynchronizationAnalysisTaskTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-task-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _queue = new SynchronizationAnalysisQueue(_dir, _warnings.Add);
        _stats = new SynchronizationAnalysisStatsStore(_dir, _warnings.Add);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static SynchronizationKey Key(string filter) =>
        new(Guid.Parse("88888888-8888-8888-8888-888888888888"),
            "source-1", string.Empty, filter, "rev-1");

    private static SynchronizationResult Result(SynchronizationKey key, SynchronizationState status, bool requiresReview = false) => new()
    {
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId,
        EpisodeKey = key.EpisodeKey,
        FilterId = key.FilterId,
        RevisionId = key.RevisionId,
        Status = status,
        Method = SynchronizationMethod.SubtitleAnchors,
        ScaleFactor = status == SynchronizationState.LinearDrift ? 0.999 : 1.0,
        OffsetMs = 0,
        Confidence = 0.95,
        MatchedAnchors = 23,
        TotalAnchors = 23,
        MedianResidualMs = 12,
        P95ResidualMs = 25,
        TemporalCoverage = 0.9,
        RequiresReview = requiresReview,
        AlgorithmVersion = 1,
        SettingsVersion = 1,
        AnalyzedAtUtc = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)
    };

    private SynchronizationAnalysisTask TaskFor(FakeService service) =>
        new(_queue, service, _stats, _warnings.Add,
            () => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void TaskMetadata_MatchesSpec()
    {
        var task = new SynchronizationAnalysisTask(_queue, null, _stats, _warnings.Add);

        Assert.Equal("AngelFin — Analyze Filter Timing", task.Name);
        Assert.Equal("angelfin-sync-analyze", task.Key);
        Assert.Equal("AngelFin", task.Category);
        Assert.Contains("subtitle-anchor", task.Description, StringComparison.OrdinalIgnoreCase);
        var trigger = Assert.Single(task.DefaultTriggers);
        Assert.Equal(PluginTaskTriggerType.Interval, trigger.Type);
        Assert.Equal(TimeSpan.FromMinutes(30).Ticks, trigger.IntervalTicks);
        Assert.DoesNotContain(task.DefaultTriggers, t => t.Type == PluginTaskTriggerType.Startup);
    }

    [Fact]
    public async Task DrainsQueue_BoundedConcurrency_ReportsProgress_UpdatesStats()
    {
        var settings = new SynchronizationSettings { BackgroundAnalysisConcurrency = 1 }.Clamp();
        var service = new FakeService(settings, async (key, ct) =>
        {
            await Task.Delay(10, ct).ConfigureAwait(false);
            return Result(key, SynchronizationState.ConstantOffset);
        });
        _queue.Enqueue(Key("flt_a"), "test");
        _queue.Enqueue(Key("flt_b"), "test");
        var progress = new SyncProgress();
        var task = TaskFor(service);

        await task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(2, service.Calls);
        Assert.Equal(1, service.MaxActive);
        Assert.Equal(2, _queue.Counts().Done);
        Assert.Equal(0, _queue.Counts().Queued);
        Assert.Contains(100d, progress.Values);
        var stats = _stats.Load();
        Assert.Equal(2, stats.AnalyzedTotal);
        Assert.Equal(2, stats.ConstantOffset);
        Assert.NotNull(stats.LastRunAtUtc);
        Assert.NotNull(stats.LastRun);
        Assert.Equal(2, stats.LastRun!.Analyzed);
        Assert.Equal(12, stats.MedianResidualMs);
    }

    [Fact]
    public async Task ConcurrencyTwo_RunsAtMostTwoAtOnce()
    {
        var settings = new SynchronizationSettings { BackgroundAnalysisConcurrency = 2 }.Clamp();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeService(settings, async (key, ct) =>
        {
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return Result(key, SynchronizationState.LinearDrift);
        });
        _queue.Enqueue(Key("flt_a"), "test");
        _queue.Enqueue(Key("flt_b"), "test");
        _queue.Enqueue(Key("flt_c"), "test");
        var task = TaskFor(service);

        var run = task.ExecuteAsync(new SyncProgress(), CancellationToken.None);
        await Task.Delay(50);
        Assert.True(service.MaxActive <= 2);
        release.TrySetResult();
        await run;

        Assert.Equal(3, _queue.Counts().Done);
        Assert.Equal(3, service.Calls);
        var stats = _stats.Load();
        Assert.Equal(3, stats.LinearDrift);
    }

    [Fact]
    public async Task DisabledSetting_IsNoOp()
    {
        var settings = new SynchronizationSettings { Enabled = false }.Clamp();
        var service = new FakeService(settings, (key, _) => System.Threading.Tasks.Task.FromResult(Result(key, SynchronizationState.ConstantOffset)));
        _queue.Enqueue(Key("flt_a"), "test");
        var progress = new SyncProgress();

        await TaskFor(service).ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(0, service.Calls);
        Assert.Equal(1, _queue.Counts().Queued);
        Assert.Contains(100d, progress.Values);
        Assert.Null(_stats.Load().LastRun);
    }

    [Fact]
    public async Task PausedQueue_IsNoOp()
    {
        var settings = new SynchronizationSettings().Clamp();
        var service = new FakeService(settings, (key, _) => System.Threading.Tasks.Task.FromResult(Result(key, SynchronizationState.ConstantOffset)));
        _queue.Enqueue(Key("flt_a"), "test");
        _queue.Paused = true;
        var progress = new SyncProgress();

        await TaskFor(service).ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(0, service.Calls);
        Assert.Equal(1, _queue.Counts().Queued);
        Assert.Contains(100d, progress.Values);
    }

    [Fact]
    public async Task EmptyQueue_IsNoOp()
    {
        var service = new FakeService(new SynchronizationSettings().Clamp(),
            (key, _) => System.Threading.Tasks.Task.FromResult(Result(key, SynchronizationState.ConstantOffset)));
        var progress = new SyncProgress();

        await TaskFor(service).ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(0, service.Calls);
        Assert.Contains(100d, progress.Values);
        Assert.Null(_stats.Load().LastRun);
    }

    [Fact]
    public async Task ResumeAfterCrash_TurnsRunningEntryQueued_ThenDrains()
    {
        var service = new FakeService(new SynchronizationSettings().Clamp(),
            (key, _) => System.Threading.Tasks.Task.FromResult(Result(key, SynchronizationState.AlreadyAligned)));
        var key = Key("flt_a");
        _queue.Enqueue(key, "test");
        Assert.NotNull(_queue.DequeueNext());
        Assert.Equal(1, _queue.Counts().Running);

        await TaskFor(service).ExecuteAsync(new SyncProgress(), CancellationToken.None);

        Assert.Equal(1, service.Calls);
        Assert.Equal(1, _queue.Counts().Done);
        Assert.Equal(0, _queue.Counts().Running);
    }

    [Fact]
    public async Task Cancellation_RequeuesClaimedEntry_AndStopsCleanly()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeService(new SynchronizationSettings().Clamp(), async (key, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return Result(key, SynchronizationState.ConstantOffset);
        });
        var key = Key("flt_a");
        _queue.Enqueue(key, "test");
        _queue.Enqueue(Key("flt_b"), "test");
        using var cts = new CancellationTokenSource();
        var task = TaskFor(service).ExecuteAsync(new SyncProgress(), cts.Token);

        await started.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        Assert.Equal(0, _queue.Counts().Running);
        Assert.Equal(0, _queue.Counts().Failed);
        Assert.True(_queue.Counts().Queued >= 1);
        var entries = _queue.Load();
        Assert.Contains(entries, e => e.FilterId == "flt_a" && e.State == SynchronizationQueueState.Queued);
    }

    [Fact]
    public async Task FailedAnalysis_RecordsFailedAndStats()
    {
        var service = new FakeService(new SynchronizationSettings().Clamp(), (key, _) =>
            System.Threading.Tasks.Task.FromResult(Result(key, SynchronizationState.InsufficientEvidence, requiresReview: true)));
        _queue.Enqueue(Key("flt_a"), "test");

        await TaskFor(service).ExecuteAsync(new SyncProgress(), CancellationToken.None);

        Assert.Equal(1, _queue.Counts().Done);
        var stats = _stats.Load();
        Assert.Equal(1, stats.AnalyzedTotal);
        Assert.Equal(1, stats.InsufficientEvidence);
        Assert.Equal(1, stats.NeedsReview);
        Assert.Equal(0, stats.Failed);
    }

    [Fact]
    public async Task ExceptionInAnalysis_FailsEntry_AndCountsFailure()
    {
        var service = new FakeService(new SynchronizationSettings().Clamp(),
            (key, _) => throw new InvalidOperationException("boom"));
        _queue.Enqueue(Key("flt_a"), "test");

        await TaskFor(service).ExecuteAsync(new SyncProgress(), CancellationToken.None);

        Assert.Equal(1, _queue.Counts().Failed);
        var stats = _stats.Load();
        Assert.Equal(1, stats.AnalyzedTotal);
        Assert.Equal(1, stats.Failed);
    }
}
