using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using AngelFin.Plugin.Tests.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Wave 4: assemble-draft attaches meta.synchronization only when the
/// reference subtitle evidence is valid (checksPassed AND 0.97–1.03 ratio).
/// </summary>
public sealed class TimingFingerprintDraftTests : GateMatrixHarness
{
    private const long RuntimeMs = 1_800_000;

    private static string BuildSrt(int cueCount, Func<int, string> textFactory)
    {
        var cues = Enumerable.Range(0, cueCount)
            .Select(i => (StartMs: 10_000L + i * 5_900L, EndMs: 11_500L + i * 5_900L, Text: textFactory(i)))
            .ToArray();
        return Srt(cues);
    }

    private static string ValidFingerprintSrt() =>
        BuildSrt(300, i => $"the alpha{i} bravo{i} charlie{i} delta{i} echo{i} foxtrot{i}");

    private static string LowDialogueSrt() =>
        BuildSrt(300, _ => "the");

    private async Task<(FilterDocument Document, string DraftJson)> RunStages(
        GenerationPipeline pipeline,
        GenerationConfigStore store,
        string itemId,
        string[] categories)
    {
        var job = new GenerationJob(
            "job-fp", itemId, null, categories, "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-fp-" + itemId);
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        string? draftPath = null;

        foreach (var stage in pipeline.Stages)
        {
            var outcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            Assert.True(outcome.Succeeded, $"{stage.StageId}: {outcome.Detail}");
            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, outcome.Detail, DateTimeOffset.UnixEpoch);
            if (outcome.DraftPath is not null) draftPath = outcome.DraftPath;
        }

        Assert.NotNull(draftPath);
        var draftJson = File.ReadAllText(draftPath!);
        return (JsonSerializer.Deserialize<FilterDocument>(draftJson)!, draftJson);
    }

    [Fact]
    public async Task AssembleDraft_ValidSubtitleEvidence_AttachesMetaSynchronization()
    {
        var store = NewConfigStore();
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(ValidFingerprintSrt()),
            new FakeItemProvisioner(MovieItem(id: "item-fp-ok", runtimeMs: RuntimeMs)),
            store,
            Dir);

        var (doc, draftJson) = await RunStages(pipeline, store, "item-fp-ok", ["language"]);

        Assert.True(doc.Meta?.Analysis?.Subtitles?.ChecksPassed);
        var fp = doc.Meta!.Synchronization;
        Assert.NotNull(fp);
        Assert.Equal(1, fp!.Version);
        Assert.Equal("subtitle-timing", fp.Method);
        Assert.Equal(RuntimeMs, fp.SourceRuntimeMs);
        Assert.Equal(12, fp.Windows.Count);
        Assert.True(SynchronizationFingerprintValidator.Validate(fp, RuntimeMs).Ok);
        Assert.DoesNotContain("alpha0", draftJson);
    }

    [Fact]
    public async Task AssembleDraft_FailingRuntimeRatioGate_OmitsFingerprint()
    {
        var store = NewConfigStore();
        // Cues end at ~1.78 M ms over a 2.0 M ms runtime = ratio ~0.89:
        // checksPassed still true (0.85–1.15) but generator's 0.97–1.03 gate fails.
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(ValidFingerprintSrt()),
            new FakeItemProvisioner(MovieItem(id: "item-fp-ratio", runtimeMs: 2_000_000)),
            store,
            Dir);

        var (doc, _) = await RunStages(pipeline, store, "item-fp-ratio", ["language"]);

        Assert.True(doc.Meta?.Analysis?.Subtitles?.ChecksPassed);
        Assert.InRange(doc.Meta!.Analysis!.Subtitles!.RuntimeRatio!.Value, 0.85, 0.96);
        Assert.Null(doc.Meta.Synchronization);
    }

    [Fact]
    public async Task AssembleDraft_ChecksPassedFalse_OmitsFingerprint()
    {
        var store = NewConfigStore();
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(LowDialogueSrt()),
            new FakeItemProvisioner(MovieItem(id: "item-fp-sparse", runtimeMs: RuntimeMs)),
            store,
            Dir);

        var (doc, _) = await RunStages(pipeline, store, "item-fp-sparse", ["language"]);

        Assert.False(doc.Meta?.Analysis?.Subtitles?.ChecksPassed);
        Assert.Null(doc.Meta!.Synchronization);
    }
}
