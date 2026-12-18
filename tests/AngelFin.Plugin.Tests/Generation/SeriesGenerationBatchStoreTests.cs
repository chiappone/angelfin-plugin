using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Generation.Runner;

namespace AngelFin.Plugin.Tests.Generation;

/// <summary>
/// Series generation batch store (series filters wave 1): round-trip
/// persistence, corrupt-file tolerance, Upsert replace semantics,
/// FindByChildJobId lookup and the RollUp status matrix.
/// </summary>
public sealed class SeriesGenerationBatchStoreTests : IDisposable
{
    private readonly string _dir;

    public SeriesGenerationBatchStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-series-batch-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static SeriesBatchEpisode Episode(
        string itemId = "ep-1", int season = 1, int number = 1, string? title = "Pilot", string jobId = "gen-1", bool reused = false) =>
        new(itemId, season, number, title, jobId, reused);

    private static SeriesGenerationBatch Batch(
        string batchId = "sgb-aaaaaaaa-20261218120000000",
        string seriesItemId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        SeriesBatchStatus status = SeriesBatchStatus.Queued,
        IReadOnlyList<SeriesBatchEpisode>? episodes = null,
        DateTimeOffset? updatedUtc = null,
        IReadOnlyList<int>? seasonScope = null)
    {
        var created = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        return new SeriesGenerationBatch(
            BatchId: batchId,
            SeriesItemId: seriesItemId,
            SeriesTitle: "Breaking Bad",
            SeriesTmdbId: 1396,
            SeriesYear: 2008,
            SeasonScope: seasonScope,
            Status: status,
            CreatedUtc: created,
            UpdatedUtc: updatedUtc,
            Episodes: episodes ?? [Episode()]);
    }

    private static GenerationJob Job(string jobId, GenerationJobStatus status) =>
        new(
            jobId,
            "item-1",
            null,
            Array.Empty<string>(),
            "dedupe-key",
            status,
            new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
            null,
            Array.Empty<GenerationStageState>(),
            null);

    // ---- persistence ----

    [Fact]
    public void Upsert_PersistsBatch_AndRoundTripsThroughNewStoreInstance()
    {
        var updated = new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
        var batch = Batch(
            status: SeriesBatchStatus.Partial,
            updatedUtc: updated,
            seasonScope: [1, 2],
            episodes:
            [
                Episode("ep-1", 1, 1, "Pilot", "gen-1"),
                Episode("ep-2", 1, 2, "Cat's in the Bag", "gen-2", reused: true)
            ]);

        var store = new SeriesGenerationBatchStore(_dir);
        store.Upsert(batch);

        var file = Path.Combine(_dir, "series-batches.json");
        Assert.True(File.Exists(file));
        var json = File.ReadAllText(file);
        // Enum persisted as a string, null reserved fields omitted.
        Assert.Contains("\"Status\": \"Partial\"", json);
        Assert.DoesNotContain("CommunityFilterId", json);

        var reloaded = new SeriesGenerationBatchStore(_dir);
        var persisted = Assert.Single(reloaded.Batches);
        Assert.Equal(batch.BatchId, persisted.BatchId);
        Assert.Equal(batch.SeriesItemId, persisted.SeriesItemId);
        Assert.Equal("Breaking Bad", persisted.SeriesTitle);
        Assert.Equal(1396, persisted.SeriesTmdbId);
        Assert.Equal(2008, persisted.SeriesYear);
        Assert.Equal(new[] { 1, 2 }, persisted.SeasonScope);
        Assert.Equal(SeriesBatchStatus.Partial, persisted.Status);
        Assert.Equal(batch.CreatedUtc, persisted.CreatedUtc);
        Assert.Equal(updated, persisted.UpdatedUtc);
        Assert.Equal(2, persisted.Episodes.Count);
        Assert.Equal("ep-1", persisted.Episodes[0].EpisodeItemId);
        Assert.Equal(1, persisted.Episodes[0].SeasonNumber);
        Assert.Equal(1, persisted.Episodes[0].EpisodeNumber);
        Assert.Equal("Pilot", persisted.Episodes[0].EpisodeTitle);
        Assert.Equal("gen-1", persisted.Episodes[0].JobId);
        Assert.False(persisted.Episodes[0].Reused);
        Assert.True(persisted.Episodes[1].Reused);
        Assert.Null(persisted.SeriesDraftPath);
        Assert.Null(persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
        Assert.Null(persisted.CommunityFilterId);
        Assert.Null(persisted.CommunityRevisionId);
        Assert.Null(persisted.CommunityRevision);
        Assert.Null(persisted.CommunityStatus);
        Assert.Null(persisted.CommunityIngestError);
        Assert.Null(persisted.CommunityEvidenceError);
    }

    [Fact]
    public void Upsert_SameBatchId_ReplacesExistingRecord()
    {
        var store = new SeriesGenerationBatchStore(_dir);
        var original = Batch(status: SeriesBatchStatus.Queued);
        store.Upsert(original);

        var updated = original with
        {
            Status = SeriesBatchStatus.Completed,
            UpdatedUtc = new DateTimeOffset(2026, 12, 18, 14, 0, 0, TimeSpan.Zero)
        };
        store.Upsert(updated);
        store.Upsert(Batch(batchId: "sgb-bbbbbbbb-20261218120000000", seriesItemId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));

        var all = store.Batches;
        Assert.Equal(2, all.Count);
        var reloaded = new SeriesGenerationBatchStore(_dir);
        Assert.Equal(SeriesBatchStatus.Completed, reloaded.Get(original.BatchId)!.Status);
        Assert.NotNull(reloaded.Get("sgb-bbbbbbbb-20261218120000000"));
    }

    [Fact]
    public void MissingFile_LoadsEmpty_WithoutWarning()
    {
        var warnings = new List<string>();
        var store = new SeriesGenerationBatchStore(_dir, warn: warnings.Add);

        Assert.Empty(store.Batches);
        Assert.Empty(warnings);
    }

    [Fact]
    public void CorruptFile_LoadsEmpty_AndWarns_NeverThrows()
    {
        File.WriteAllText(Path.Combine(_dir, "series-batches.json"), "{ not valid json !!!");
        var warnings = new List<string>();

        var store = new SeriesGenerationBatchStore(_dir, warn: warnings.Add);

        Assert.Empty(store.Batches);
        var warning = Assert.Single(warnings);
        Assert.Contains("series-batches.json", warning);
        Assert.Null(store.Get("anything"));
        Assert.Null(store.FindByChildJobId("anything"));

        // The store still works after a corrupt load.
        store.Upsert(Batch());
        Assert.Single(store.Batches);
    }

    [Fact]
    public void TruncatedFile_LoadsEmpty_AndWarns()
    {
        var valid = JsonSerializer.Serialize(new[] { new { BatchId = "x" } });
        File.WriteAllText(Path.Combine(_dir, "series-batches.json"), valid[..Math.Max(1, valid.Length / 2)]);
        var warnings = new List<string>();

        var store = new SeriesGenerationBatchStore(_dir, warn: warnings.Add);

        Assert.Empty(store.Batches);
        Assert.Single(warnings);
    }

    // ---- lookups ----

    [Fact]
    public void FindByChildJobId_ReturnsOwningBatch_OrNull()
    {
        var store = new SeriesGenerationBatchStore(_dir);
        store.Upsert(Batch(
            batchId: "sgb-11111111-20261218120000000",
            episodes: [Episode("ep-1", 1, 1, "Pilot", "gen-1"), Episode("ep-2", 1, 2, "Second", "gen-2")]));
        store.Upsert(Batch(
            batchId: "sgb-22222222-20261218120000000",
            episodes: [Episode("ep-3", 2, 1, "Third", "gen-3")]));

        Assert.Equal("sgb-11111111-20261218120000000", store.FindByChildJobId("gen-2")!.BatchId);
        Assert.Equal("sgb-22222222-20261218120000000", store.FindByChildJobId("gen-3")!.BatchId);
        Assert.Null(store.FindByChildJobId("gen-unknown"));
        Assert.Null(store.FindByChildJobId(" "));
    }

    [Fact]
    public void Get_ReturnsNull_ForUnknownOrBlankId()
    {
        var store = new SeriesGenerationBatchStore(_dir);
        store.Upsert(Batch(batchId: "sgb-1"));

        Assert.NotNull(store.Get("sgb-1"));
        Assert.Null(store.Get("sgb-missing"));
        Assert.Null(store.Get(string.Empty));
    }

    // ---- RollUp matrix ----

    private static SeriesBatchStatus RollUp(params GenerationJobStatus?[] statuses)
    {
        var episodes = new List<SeriesBatchEpisode>();
        var jobs = new List<GenerationJob>();
        for (var i = 0; i < statuses.Length; i++)
        {
            var jobId = $"gen-{i}";
            episodes.Add(Episode($"ep-{i}", 1, i + 1, $"Episode {i + 1}", jobId));
            if (statuses[i] is { } status)
            {
                jobs.Add(Job(jobId, status));
            }
        }

        return SeriesGenerationBatchStore.RollUp(jobs, episodes);
    }

    [Fact]
    public void RollUp_AllQueued_IsQueued()
    {
        Assert.Equal(SeriesBatchStatus.Queued, RollUp(GenerationJobStatus.Queued, GenerationJobStatus.Queued));
    }

    [Fact]
    public void RollUp_AnyRunning_IsRunning_EvenWithQueuedOrCompletedSiblings()
    {
        Assert.Equal(SeriesBatchStatus.Running, RollUp(GenerationJobStatus.Running, GenerationJobStatus.Queued));
        Assert.Equal(SeriesBatchStatus.Running, RollUp(GenerationJobStatus.Completed, GenerationJobStatus.Running));
        Assert.Equal(SeriesBatchStatus.Running, RollUp(GenerationJobStatus.Running));
    }

    [Fact]
    public void RollUp_AllCompleted_IsCompleted()
    {
        Assert.Equal(SeriesBatchStatus.Completed, RollUp(GenerationJobStatus.Completed, GenerationJobStatus.Completed));
    }

    [Fact]
    public void RollUp_MixedCompletedAndFailed_IsPartial()
    {
        Assert.Equal(SeriesBatchStatus.Partial, RollUp(GenerationJobStatus.Completed, GenerationJobStatus.Failed));
        Assert.Equal(
            SeriesBatchStatus.Partial,
            RollUp(GenerationJobStatus.Completed, GenerationJobStatus.Failed, GenerationJobStatus.Completed));
    }

    [Fact]
    public void RollUp_MissingChildJob_CountsAsNotCompleted()
    {
        Assert.Equal(SeriesBatchStatus.Partial, RollUp(GenerationJobStatus.Completed, null));
        Assert.Equal(SeriesBatchStatus.Failed, RollUp(null, null));
        Assert.Equal(SeriesBatchStatus.Failed, RollUp(GenerationJobStatus.Failed, null));
    }

    [Fact]
    public void RollUp_CancelledCountsAsNotCompleted()
    {
        Assert.Equal(SeriesBatchStatus.Failed, RollUp(GenerationJobStatus.Cancelled));
        Assert.Equal(SeriesBatchStatus.Failed, RollUp(GenerationJobStatus.Cancelled, GenerationJobStatus.Failed));
        Assert.Equal(
            SeriesBatchStatus.Partial,
            RollUp(GenerationJobStatus.Completed, GenerationJobStatus.Cancelled));
    }

    [Fact]
    public void RollUp_NoEpisodes_IsFailed()
    {
        Assert.Equal(SeriesBatchStatus.Failed,
            SeriesGenerationBatchStore.RollUp(Array.Empty<GenerationJob>(), Array.Empty<SeriesBatchEpisode>()));
    }
}
