using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Trigger;
using AngelFin.Plugin.Tests.Generation.Runner;

namespace AngelFin.Plugin.Tests.Generation.Trigger;

/// <summary>In-memory IGenerationConfigStore stub (no file system).</summary>
public sealed class StubGenerationConfigStore : IGenerationConfigStore
{
    private GenerationConfig _config = new();

    public StubGenerationConfigStore(bool generationEnabled = true, bool consent = true)
    {
        _config = new GenerationConfig
        {
            ExternalInferenceConsent = consent,
            GenerationEnabled = generationEnabled
        };
        _config.Clamp();
    }

    public GenerationConfig Get() => _config.Clone();

    public void Save(GenerationConfig config)
    {
        config.Clamp();
        _config = config.Clone();
    }

    public bool IsCustomized() => true;
}

/// <summary>Fixed-fingerprint IGenerationPipeline stub (never executes).</summary>
public sealed class StubGenerationPipeline : IGenerationPipeline
{
    public const string TestFingerprint = "stub-fp-1";

    public string ConfigurationFingerprint => TestFingerprint;

    public IReadOnlyList<GenerationStageDescriptor> Stages { get; } =
        [new GenerationStageDescriptor("stub", "Stub")];

    public System.Threading.Tasks.Task<GenerationStageOutcome> ExecuteStageAsync(
        GenerationStageContext context, System.Threading.CancellationToken cancellationToken) =>
        throw new NotSupportedException("trigger tests never execute stages");
}

public sealed class GenerationTriggerServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();

    public GenerationTriggerServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-trigger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationJobQueue NewQueue(IGenerationConfigStore configStore) => new(
        _dir, configStore, _time, _ => { });

    private GenerationTriggerService NewTrigger(
        GenerationJobQueue queue,
        IGenerationConfigStore configStore,
        IGenerationPipeline? pipeline = null,
        TimeSpan? cooldown = null,
        Action<string>? warn = null,
        Action<string>? info = null) => new(
            queue,
            pipeline ?? new StubGenerationPipeline(),
            configStore,
            time: _time,
            warn: warn,
            info: info,
            retryCooldown: cooldown);

    private static readonly string[] Categories = ["language", "violence"];

    [Fact]
    public void Enqueue_CreatesQueuedJob_WithRequestAndFingerprint()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "runtimeMs=7200000", Categories);

        Assert.True(enqueued);
        var job = Assert.Single(queue.Jobs);
        Assert.Equal(GenerationJobStatus.Queued, job.Status);
        Assert.Equal("item1", job.ItemId);
        Assert.Equal("runtimeMs=7200000", job.EditionInfo);
        Assert.Equal(Categories, job.RequestedCategories);
        Assert.Equal(
            GenerationJobQueue.ComputeDedupeKey(new GenerationJobRequest("item1", "runtimeMs=7200000", Categories), StubGenerationPipeline.TestFingerprint),
            job.DedupeKey);
    }

    [Fact]
    public void Enqueue_GenerationDisabled_DoesNotEnqueue()
    {
        var configStore = new StubGenerationConfigStore(generationEnabled: false, consent: false);
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", null, Categories);

        Assert.False(enqueued);
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Enqueue_ConsentMissing_DoesNotEnqueue()
    {
        // generationEnabled=true but consent missing — Clamp() disables it.
        var configStore = new StubGenerationConfigStore(generationEnabled: true, consent: false);
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", null, Categories);

        Assert.False(enqueued);
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Enqueue_RepeatedCalls_RelyOnQueueDedupe_SingleJob()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        Assert.True(trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories));
        Assert.True(trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories)); // dedupe → true, no new job
        Assert.True(trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories));

        var job = Assert.Single(queue.Jobs);
        Assert.Equal(GenerationJobStatus.Queued, job.Status);
    }

    [Fact]
    public void Enqueue_CompletedJob_NoNewJob()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(job! with { Status = GenerationJobStatus.Completed, DraftPath = "/d.json" });

        Assert.True(trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories));

        _ = Assert.Single(queue.Jobs); // still the completed job
    }

    [Fact]
    public void FailedJob_WithinCooldown_DoesNotReEnqueue()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(job! with { Status = GenerationJobStatus.Failed });
        _time.Advance(TimeSpan.FromHours(2)); // well inside the 24h default cooldown

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories);

        Assert.False(enqueued);
        _ = Assert.Single(queue.Jobs); // no spam from playback restarts
    }

    [Fact]
    public void FailedJob_AfterCooldown_ReEnqueues()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(job! with { Status = GenerationJobStatus.Failed });
        _time.Advance(TimeSpan.FromHours(25)); // beyond the default cooldown

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories);

        Assert.True(enqueued);
        Assert.Equal(2, queue.Jobs.Count); // fresh attempt as a new job
    }

    [Fact]
    public void FailedJob_CooldownIsPerDedupeKey_OtherItemStillEnqueues()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(job! with { Status = GenerationJobStatus.Failed });

        var enqueued = trigger.TryEnqueueForUncoveredItem("item2", "ed", Categories);

        Assert.True(enqueued);
        Assert.Equal(2, queue.Jobs.Count);
    }

    [Fact]
    public void Cooldown_UsesLatestAttemptTimestamp()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);
        var (first, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(first! with { Status = GenerationJobStatus.Failed });
        _time.Advance(TimeSpan.FromHours(25)); // first attempt now outside the cooldown
        var (second, _) = queue.Enqueue(new GenerationJobRequest("item1", "ed", Categories), StubGenerationPipeline.TestFingerprint);
        queue.Update(second! with { Status = GenerationJobStatus.Failed });
        _time.Advance(TimeSpan.FromHours(2)); // second attempt INSIDE the cooldown

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories);

        Assert.False(enqueued); // cooldown anchored to the LATEST failed attempt
    }

    [Fact]
    public void Enqueue_EmptyCategories_DoesNotEnqueue()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        Assert.False(trigger.TryEnqueueForUncoveredItem("item1", "ed", []));
        Assert.False(trigger.TryEnqueueForUncoveredItem("item1", "ed", ["", "   "]));
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Enqueue_TrimsItemIdAndCategories()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = NewTrigger(queue, configStore);

        Assert.True(trigger.TryEnqueueForUncoveredItem(" item1 ", null, [" language ", "language"]));

        var job = Assert.Single(queue.Jobs);
        Assert.Equal("item1", job.ItemId);
        Assert.Equal(["language"], job.RequestedCategories);
    }

    [Fact]
    public void Enqueue_StoreThrows_FailsOpen_NeverThrows()
    {
        var queue = NewQueue(new StubGenerationConfigStore());
        var throwingStore = new ThrowingGenerationConfigStore();
        var trigger = NewTrigger(queue, throwingStore);

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories);

        Assert.False(enqueued);
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Enqueue_PipelineThrows_FailsOpen_NeverThrows()
    {
        var configStore = new StubGenerationConfigStore();
        var queue = NewQueue(configStore);
        var trigger = new GenerationTriggerService(
            queue,
            new ThrowingGenerationPipeline(),
            configStore,
            time: _time,
            warn: _ => { });

        var enqueued = trigger.TryEnqueueForUncoveredItem("item1", "ed", Categories);

        Assert.False(enqueued);
        Assert.Empty(queue.Jobs);
    }

    /// <summary>Config store whose Get() throws — proves the fail-open catch.</summary>
    private sealed class ThrowingGenerationConfigStore : IGenerationConfigStore
    {
        public GenerationConfig Get() => throw new IOException("boom");

        public void Save(GenerationConfig config) => throw new IOException("boom");

        public bool IsCustomized() => false;
    }

    private sealed class ThrowingGenerationPipeline : IGenerationPipeline
    {
        public string ConfigurationFingerprint => throw new InvalidOperationException("boom");

        public IReadOnlyList<GenerationStageDescriptor> Stages { get; } =
            [new GenerationStageDescriptor("x", "x")];

        public System.Threading.Tasks.Task<GenerationStageOutcome> ExecuteStageAsync(
            GenerationStageContext context, System.Threading.CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
