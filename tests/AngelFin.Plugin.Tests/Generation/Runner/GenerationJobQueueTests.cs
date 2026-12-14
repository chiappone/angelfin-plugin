using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Playback;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Generation.Runner;

public sealed class FakeTimeProvider : ITimeProvider
{
    private DateTimeOffset _now = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

public sealed class GenerationJobQueueTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();

    public GenerationJobQueueTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-jobs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore(bool generationEnabled)
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig
        {
            ExternalInferenceConsent = generationEnabled,
            GenerationEnabled = generationEnabled
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore configStore) => new(
        _dir,
        configStore,
        _time,
        _ => { });

    [Fact]
    public void Enqueue_GenerationDisabled_ReturnsNull()
    {
        var queue = NewQueue(NewConfigStore(generationEnabled: false));

        var (job, created) = queue.Enqueue(new GenerationJobRequest("item1", null, ["language"]), "fp1");

        Assert.Null(job);
        Assert.False(created);
        Assert.Empty(queue.Jobs);
    }

    [Fact]
    public void Enqueue_CreatesQueuedJob_AndPersistsAcrossInstances()
    {
        var configStore = NewConfigStore(generationEnabled: true);
        var queue = NewQueue(configStore);

        var (job, created) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language", "violence"]), "fp1");

        Assert.True(created);
        Assert.NotNull(job);
        Assert.Equal(GenerationJobStatus.Queued, job!.Status);
        Assert.Equal("item1", job.ItemId);
        Assert.Equal("edition-a", job.EditionInfo);
        Assert.Equal(new[] { "language", "violence" }, job.RequestedCategories);
        Assert.StartsWith("gen-", job.JobId);

        // Simulated restart: a fresh queue instance sees the persisted job.
        var reloaded = NewQueue(configStore);
        var persisted = Assert.Single(reloaded.Jobs);
        Assert.Equal(job.JobId, persisted.JobId);
        Assert.Equal(job.DedupeKey, persisted.DedupeKey);
    }

    [Fact]
    public void Enqueue_SameJobWhileQueuedOrRunning_Dedupes()
    {
        var queue = NewQueue(NewConfigStore(generationEnabled: true));
        var request = new GenerationJobRequest("item1", "edition-a", ["language"]);

        var (first, firstCreated) = queue.Enqueue(request, "fp1");
        var (second, secondCreated) = queue.Enqueue(request, "fp1");

        Assert.True(firstCreated);
        Assert.False(secondCreated);
        Assert.Equal(first!.JobId, second!.JobId);
        Assert.Single(queue.Jobs);

        // Also while running.
        var running = queue.DequeueNext()!;
        var (third, thirdCreated) = queue.Enqueue(request, "fp1");
        Assert.False(thirdCreated);
        Assert.Equal(running.JobId, third!.JobId);
        Assert.Single(queue.Jobs);
    }

    [Fact]
    public void Enqueue_ForceRegenerate_BypassesCompletedJob_ButStillDedupesQueuedRunning()
    {
        var queue = NewQueue(NewConfigStore(generationEnabled: true));
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", null, ["language"]), "fp1");
        queue.Update(job! with { Status = GenerationJobStatus.Completed, DraftPath = "/drafts/x.json" });
        _time.Advance(TimeSpan.FromSeconds(5)); // fresh attempt gets a fresh job id

        var (regen, created) = queue.Enqueue(
            new GenerationJobRequest("item1", null, ["language"], ForceRegenerate: true), "fp1");

        Assert.True(created);
        Assert.NotEqual(job!.JobId, regen!.JobId);
        Assert.Equal(GenerationJobStatus.Queued, regen.Status);
        Assert.Equal(2, queue.Jobs.Count);

        // Queued/running still dedupe even with ForceRegenerate.
        var (_, duplicateCreated) = queue.Enqueue(
            new GenerationJobRequest("item1", null, ["language"], ForceRegenerate: true), "fp1");
        Assert.False(duplicateCreated);
        Assert.Equal(2, queue.Jobs.Count);

        var running = queue.DequeueNext()!;
        var (_, runningDuplicateCreated) = queue.Enqueue(
            new GenerationJobRequest("item1", null, ["language"], ForceRegenerate: true), "fp1");
        Assert.False(runningDuplicateCreated);
        Assert.Equal(running.JobId, queue.Jobs.Last().JobId);
    }

    [Fact]
    public void Enqueue_CompletedJob_IsANoOp()
    {
        var queue = NewQueue(NewConfigStore(generationEnabled: true));
        var request = new GenerationJobRequest("item1", null, ["language"]);
        var (job, _) = queue.Enqueue(request, "fp1");
        queue.Update(job! with { Status = GenerationJobStatus.Completed, DraftPath = "/drafts/x.json" });

        var (again, created) = queue.Enqueue(request, "fp1");

        Assert.False(created);
        Assert.Equal(GenerationJobStatus.Completed, again!.Status);
        Assert.Equal("/drafts/x.json", again.DraftPath);
        Assert.Single(queue.Jobs);
    }

    [Fact]
    public void Enqueue_FailedOrCancelledJob_CreatesFreshAttempt()
    {
        var queue = NewQueue(NewConfigStore(generationEnabled: true));
        var request = new GenerationJobRequest("item1", null, ["language"]);
        var (failed, _) = queue.Enqueue(request, "fp1");
        queue.Update(failed! with { Status = GenerationJobStatus.Failed });
        _time.Advance(TimeSpan.FromSeconds(5)); // fresh attempt gets a fresh job id

        var (retry, created) = queue.Enqueue(request, "fp1");

        Assert.True(created);
        Assert.NotEqual(failed.JobId, retry!.JobId);
        Assert.Equal(2, queue.Jobs.Count);
    }

    [Fact]
    public void DedupeKey_IsCategoryOrderIndependent_ButSensitiveToFingerprint()
    {
        var a = GenerationJobQueue.ComputeDedupeKey(new GenerationJobRequest("item", "ed", ["violence", "language"]), "fp");
        var b = GenerationJobQueue.ComputeDedupeKey(new GenerationJobRequest(" item ", " ed ", ["language", "violence"]), "fp");
        var c = GenerationJobQueue.ComputeDedupeKey(new GenerationJobRequest("item", "ed", ["language", "violence"]), "fp2");

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void DequeueNext_TakesOldestQueued_MarksRunning_Persists()
    {
        var configStore = NewConfigStore(generationEnabled: true);
        var queue = NewQueue(configStore);
        queue.Enqueue(new GenerationJobRequest("item1", null, ["language"]), "fp");
        _time.Advance(TimeSpan.FromMinutes(1));
        queue.Enqueue(new GenerationJobRequest("item2", null, ["misc"]), "fp");

        var first = queue.DequeueNext()!;
        var second = queue.DequeueNext()!;

        Assert.Equal("item1", first.ItemId);
        Assert.Equal(GenerationJobStatus.Running, first.Status);
        Assert.Equal("item2", second.ItemId);
        Assert.Null(queue.DequeueNext());

        // Running status survives a restart.
        var reloaded = NewQueue(configStore);
        Assert.Equal(GenerationJobStatus.Running, reloaded.Jobs.Single(j => j.JobId == first.JobId).Status);
    }

    [Fact]
    public void RequeueRunningJobs_RequeuesOnlyRunningJobs_AndPersistsAcrossInstances()
    {
        var configStore = NewConfigStore(generationEnabled: true);
        var queue = NewQueue(configStore);
        var (first, _) = queue.Enqueue(new GenerationJobRequest("item1", null, ["language"]), "fp");
        _time.Advance(TimeSpan.FromMinutes(1));
        var (second, _) = queue.Enqueue(new GenerationJobRequest("item2", null, ["misc"]), "fp");
        queue.Update(first! with { Status = GenerationJobStatus.Running });
        queue.Update(second! with { Status = GenerationJobStatus.Completed });

        var requeued = queue.RequeueRunningJobs();

        Assert.Equal(1, requeued);
        Assert.Equal(GenerationJobStatus.Queued, queue.Jobs.Single(j => j.JobId == first!.JobId).Status);
        Assert.Equal(GenerationJobStatus.Completed, queue.Jobs.Single(j => j.JobId == second!.JobId).Status);

        // Persisted: a fresh instance sees the re-queued job, and a second
        // call is a no-op (nothing is Running anymore).
        Assert.Equal(GenerationJobStatus.Queued, NewQueue(configStore).Jobs.Single(j => j.JobId == first!.JobId).Status);
        Assert.Equal(0, queue.RequeueRunningJobs());
    }

    [Fact]
    public void Load_CorruptFile_StartsEmptyWithWarning()
    {
        var configStore = NewConfigStore(generationEnabled: true);
        File.WriteAllText(Path.Combine(_dir, "jobs.json"), "{ not valid json");
        string? warned = null;
        var queue = new GenerationJobQueue(_dir, configStore, _time, msg => warned = msg);

        Assert.Empty(queue.Jobs);
        Assert.NotNull(warned);
    }
}
