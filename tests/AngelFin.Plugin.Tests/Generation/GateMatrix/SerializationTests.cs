using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>
/// PLG-109 matrix row 1, code-level half: generation must never degrade
/// playback. Two properties are enforced in code and automated here:
///
/// 1. Serialization — the PluginTaskSerializationGate (PLG-044) guarantees at
///    most one plugin task body runs at a time, so an active generation job
///    cannot run concurrently with any other plugin task (and vice versa).
///    This test EXTENDS the PLG-044/PLG-106 tests by proving it for two
///    overlapping GenerationRunnerTask executions driving jobs end to end.
/// 2. Idle priority — ScheduledTaskAdapter runs every task body at
///    ThreadPriority.BelowNormal (spec §6.1 "idle priority").
///
/// The LIVE half of the row (measured playback smoothness / degradation
/// thresholds on the real host during a real generation job) is NOT faked
/// here — it stays pending in docs/GATE-REVIEW-GENERATION.md.
/// </summary>
public sealed class SerializationTests
{
    /// <summary>
    /// Minimal fake pipeline for the serialization test: 2 stages per job,
    /// tracks how many stage executions were ever in flight simultaneously.
    /// </summary>
    private sealed class ConcurrencyTrackingPipeline : IGenerationPipeline
    {
        private int _active;
        private readonly object _sync = new();

        public int MaxConcurrent { get; private set; }

        public List<string> ExecutedJobStages { get; } = [];

        public string ConfigurationFingerprint => "fp1";

        public IReadOnlyList<GenerationStageDescriptor> Stages { get; } =
        [
            new("stage-one", "Stage one"),
            new("stage-two", "Stage two")
        ];

        public async Task<GenerationStageOutcome> ExecuteStageAsync(
            GenerationStageContext context, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            lock (_sync)
            {
                if (active > MaxConcurrent)
                {
                    MaxConcurrent = active;
                }

                ExecutedJobStages.Add($"{context.Job.JobId}:{context.Stage.StageId}");
            }

            // Widen the interleaving window so an unserialized pair would
            // deterministically overlap.
            await Task.Delay(25, cancellationToken);
            Interlocked.Decrement(ref _active);

            var isFinal = context.Stage.StageId == "stage-two";
            return new GenerationStageOutcome(
                true,
                Detail: "ok",
                DraftPath: isFinal ? Path.Combine(context.WorkingDirectory, "draft.json") : null);
        }
    }

    [Fact]
    public async Task TwoOverlappingRunnerExecutions_NeverInterleaveJobExecution()
    {
        var root = Path.Combine(Path.GetTempPath(), "angelfin-gatematrix-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var pipeline = new ConcurrencyTrackingPipeline();
            var gate = new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance);

            // Two independent runner instances (as two plugin tasks would be),
            // each with its own persisted queue holding one job — executed
            // concurrently through adapters sharing ONE serialization gate.
            var runners = new List<(GenerationJobQueue Queue, ScheduledTaskAdapter Adapter)>();
            for (var i = 0; i < 2; i++)
            {
                var dir = Path.Combine(root, $"task{i}");
                Directory.CreateDirectory(dir);
                var store = new GenerationConfigStore(dir);
                store.Save(new GenerationConfig
                {
                    ExternalInferenceConsent = true,
                    GenerationEnabled = true
                });
                var queue = new GenerationJobQueue(dir, store, new GateFakeTimeProvider(), _ => { });
                queue.Enqueue(
                    new GenerationJobRequest($"item{i}", null, ["language", "violence"]),
                    pipeline.ConfigurationFingerprint);

                var runner = new GenerationRunnerTask(
                    queue, pipeline, store, new GateFakeTimeProvider(),
                    new PluginTaskProgressRegistry(), dir, NullLogger<GenerationRunnerTask>.Instance);
                var adapter = new TestScheduledTaskAdapter(
                    runner, gate, new PluginTaskProgressRegistry(),
                    NullLogger<ScheduledTaskAdapter>.Instance);
                runners.Add((queue, adapter));
            }

            await Task.WhenAll(runners.Select(r => Task.Run(() =>
                r.Adapter.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None))));

            // The gate serialized both task bodies: no stage executions ever
            // overlapped, and every job ran exactly its two stages.
            Assert.Equal(1, pipeline.MaxConcurrent);
            Assert.Equal(4, pipeline.ExecutedJobStages.Count);
            Assert.Equal(2, pipeline.ExecutedJobStages.Count(s => s.EndsWith(":stage-one", StringComparison.Ordinal)));
            Assert.Equal(2, pipeline.ExecutedJobStages.Count(s => s.EndsWith(":stage-two", StringComparison.Ordinal)));

            // Both jobs completed and recorded drafts.
            foreach (var (queue, _) in runners)
            {
                var job = queue.Jobs.Single();
                Assert.Equal(GenerationJobStatus.Completed, job.Status);
                Assert.NotNull(job.DraftPath);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task AdapterRunsTaskBodyAtIdlePriority()
    {
        // Code-level half of "playback stays smooth": the adapter demotes the
        // task body to BelowNormal for the duration of execution (spec §6.1).
        ThreadPriority? observedPriority = null;
        var inner = new IdlePriorityProbe(p => observedPriority = p);
        var adapter = new TestScheduledTaskAdapter(
            inner,
            new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance),
            new PluginTaskProgressRegistry(),
            NullLogger<ScheduledTaskAdapter>.Instance);

        await adapter.ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        Assert.Equal(1, inner.ExecuteCount);
        Assert.Equal(ThreadPriority.BelowNormal, observedPriority);
    }

    private sealed class IdlePriorityProbe(Action<ThreadPriority> onExecute) : IPluginScheduledTask
    {
        public int ExecuteCount { get; private set; }

        public string Name => "Idle priority probe";
        public string Key => "IdlePriorityProbe";
        public string Description => "probe";
        public string Category => "AngelFin";
        public IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; } =
            [PluginTaskTrigger.Every(TimeSpan.FromHours(1))];

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            onExecute(Thread.CurrentThread.Priority);
            return Task.CompletedTask;
        }
    }
}
