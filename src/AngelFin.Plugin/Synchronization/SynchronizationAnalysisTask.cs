using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Scheduling;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Jellyfin-agnostic scheduled task "AngelFin — Analyze Filter Timing"
/// (spec §16). Drains the persistent, resumable, cancellable analysis queue
/// with bounded concurrency (<c>backgroundAnalysisConcurrency</c>, default 1),
/// honouring cancellation and reporting coarse 0..100 progress. It never
/// enqueues anything on startup — the task only works what is already queued —
/// and never decodes audio/video: each item calls the service's
/// <see cref="IFilterSynchronizationService.AnalyzeAsync"/>, which resolves the
/// already-parsed local subtitle once per item.
/// </summary>
public sealed class SynchronizationAnalysisTask : IPluginScheduledTask
{
    public const string TaskKey = "angelfin-sync-analyze";
    public const string TaskName = "AngelFin — Analyze Filter Timing";

    public static readonly TimeSpan AnalysisInterval = TimeSpan.FromMinutes(30);

    private readonly SynchronizationAnalysisQueue? _queue;
    private readonly IFilterSynchronizationService? _service;
    private readonly SynchronizationAnalysisStatsStore? _stats;
    private readonly SyncBenchmarkCoordinator? _benchmark;
    private readonly Action<string>? _warn;
    private readonly Func<DateTimeOffset> _clock;

    public SynchronizationAnalysisTask(
        SynchronizationAnalysisQueue? queue = null,
        IFilterSynchronizationService? service = null,
        SynchronizationAnalysisStatsStore? stats = null,
        Action<string>? warn = null,
        Func<DateTimeOffset>? clock = null,
        SyncBenchmarkCoordinator? benchmark = null)
    {
        _queue = queue;
        _service = service;
        _stats = stats;
        _warn = warn;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _benchmark = benchmark;
    }

    public string Name => TaskName;

    public string Key => TaskKey;

    public string Description =>
        "Runs local-only subtitle-anchor timing analysis for queued filters and local media copies. Stays on this server — no LLM, no GPU, no upload, and no media modification.";

    public string Category => "AngelFin";

    /// <summary>Interval every 30 minutes; nothing is enqueued on startup.</summary>
    public IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; } =
    [
        PluginTaskTrigger.Every(AnalysisInterval)
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var queue = _queue ?? AngelFinRuntime.SynchronizationAnalysisQueue;
        var service = _service ?? AngelFinRuntime.SynchronizationService;
        if (queue is null || service is null)
        {
            progress.Report(100);
            return;
        }

        var settings = service.Settings ?? new SynchronizationSettings().Clamp();
        if (!settings.Enabled || queue.Paused)
        {
            progress.Report(100);
            return;
        }

        // Resume any Running entries left by a crash (attempts NOT incremented).
        queue.RequireResumeAfterRestart();

        var total = queue.Counts().Queued;
        if (total <= 0)
        {
            progress.Report(100);
            return;
        }

        var concurrency = Math.Clamp(settings.BackgroundAnalysisConcurrency, 1, 4);
        var run = new SynchronizationAnalysisRunStats();
        var residuals = new List<long>();
        long totalProcessingMs = 0;
        var processed = 0;
        var statsProcessed = 0;
        var statsSync = new object();
        var workingSetStart = TryWorkingSetBytes();
        var runStarted = Stopwatch.StartNew();
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);

        try
        {
            var workers = new List<Task>(concurrency);
            for (var i = 0; i < concurrency; i++)
            {
                workers.Add(Task.Run(async () =>
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var entry = queue.DequeueNext();
                            if (entry is null)
                            {
                                return;
                            }

                            var key = entry.ToKey();
                            var stopwatch = Stopwatch.StartNew();

                            // Wave 5: benchmark-mode entries analyze without writing the
                            // live result cache and report rows to the benchmark job.
                            if (!string.IsNullOrWhiteSpace(entry.BenchmarkId))
                            {
                                var benchmark = _benchmark ?? AngelFinRuntime.SynchronizationBenchmark;
                                SynchronizationResult benchmarkResult;
                                try
                                {
                                    benchmarkResult = await service.AnalyzeBenchmarkAsync(
                                        key, key.MediaItemId, runtimeMs: null, cancellationToken)
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    queue.Requeue(key, entry.BenchmarkId);
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    stopwatch.Stop();
                                    benchmark?.RecordResult(
                                        entry.BenchmarkId, key, null, stopwatch.ElapsedMilliseconds, ex.GetType().Name);
                                    queue.Fail(key, ex.GetType().Name, entry.BenchmarkId);
                                    lock (statsSync)
                                    {
                                        processed++;
                                        progress.Report(Math.Min(100.0, processed * 100.0 / Math.Max(total, 1)));
                                    }

                                    continue;
                                }

                                stopwatch.Stop();
                                benchmark?.RecordResult(
                                    entry.BenchmarkId,
                                    key,
                                    benchmarkResult,
                                    stopwatch.ElapsedMilliseconds,
                                    benchmarkResult.Status == SynchronizationState.Failed
                                        ? benchmarkResult.ReviewReason
                                        : null);
                                if (benchmarkResult.Status == SynchronizationState.Failed)
                                {
                                    queue.Fail(key, benchmarkResult.ReviewReason, entry.BenchmarkId);
                                }
                                else
                                {
                                    queue.Complete(key, entry.BenchmarkId);
                                }

                                lock (statsSync)
                                {
                                    processed++;
                                    progress.Report(Math.Min(100.0, processed * 100.0 / Math.Max(total, 1)));
                                }

                                continue;
                            }

                            SynchronizationResult result;
                            try
                            {
                                result = await service.AnalyzeAsync(
                                    key, key.MediaItemId, runtimeMs: null, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                queue.Requeue(key, entry.BenchmarkId);
                                throw;
                            }
                            catch (Exception ex)
                            {
                                queue.Fail(key, ex.GetType().Name);
                                stopwatch.Stop();
                                lock (statsSync)
                                {
                                    processed++;
                                    statsProcessed++;
                                    run.Analyzed++;
                                    run.Failed++;
                                    totalProcessingMs += stopwatch.ElapsedMilliseconds;
                                    progress.Report(Math.Min(100.0, processed * 100.0 / Math.Max(total, 1)));
                                }

                                continue;
                            }

                            stopwatch.Stop();
                            if (result.Status == SynchronizationState.Failed)
                            {
                                queue.Fail(key, result.ReviewReason);
                            }
                            else
                            {
                                queue.Complete(key);
                            }

                            lock (statsSync)
                            {
                                processed++;
                                statsProcessed++;
                                run.Analyzed++;
                                totalProcessingMs += stopwatch.ElapsedMilliseconds;
                                if (result.Status == SynchronizationState.Failed)
                                {
                                    run.Failed++;
                                }
                                else
                                {
                                    if (result.Status == SynchronizationState.AlreadyAligned)
                                    {
                                        run.Aligned++;
                                    }
                                    else if (result.Status == SynchronizationState.ConstantOffset)
                                    {
                                        run.ConstantOffset++;
                                    }
                                    else if (result.Status == SynchronizationState.LinearDrift)
                                    {
                                        run.LinearDrift++;
                                    }
                                    else if (result.Status == SynchronizationState.InsufficientEvidence)
                                    {
                                        run.InsufficientEvidence++;
                                    }

                                    if (result.RequiresReview
                                        || result.Status == SynchronizationState.PossibleDifferentEdition
                                        || result.Status == SynchronizationState.LowConfidence)
                                    {
                                        run.NeedsReview++;
                                    }

                                    residuals.Add(result.MedianResidualMs);
                                }

                                progress.Report(Math.Min(100.0, processed * 100.0 / Math.Max(total, 1)));
                            }
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            if (statsProcessed > 0)
            {
                lock (statsSync)
                {
                    run.Analyzed = Math.Max(run.Analyzed, 1);
                    run.MedianResidualMs = residuals.Count > 0 ? Median(residuals) : 0;
                    run.P95ResidualMs = residuals.Count > 0 ? NearestRank(residuals, 0.95) : 0;
                    run.AverageProcessingMs = processed > 0 ? totalProcessingMs / processed : 0;
                    run.PeakWorkingSetMb = WorkingSetDeltaMb(workingSetStart);
                    try
                    {
                        var store = _stats ?? AngelFinRuntime.SynchronizationAnalysisStats;
                        store?.RecordRun(run, _clock());
                    }
                    catch (Exception ex)
                    {
                        _warn?.Invoke(
                            $"synchronization task: failed to record stats ({ex.GetType().Name})");
                    }

                    runStarted.Stop();
                }

                progress.Report(100);
            }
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

    private static double? WorkingSetDeltaMb(long? startBytes)
    {
        try
        {
            if (startBytes is not long start)
            {
                return null;
            }

            var delta = Process.GetCurrentProcess().WorkingSet64 - start;
            if (delta <= 0)
            {
                return 0;
            }

            return Math.Round(delta / (1024.0 * 1024.0), 2);
        }
        catch
        {
            return null;
        }
    }

    private static long Median(IReadOnlyList<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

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
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = new List<long>(values);
        sorted.Sort();
        var rank = (int)Math.Ceiling(percentile * sorted.Count);
        if (rank < 1)
        {
            rank = 1;
        }

        if (rank > sorted.Count)
        {
            rank = sorted.Count;
        }

        return sorted[rank - 1];
    }
}
