using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>
/// PLG-109 matrix row 5: the assembled draft validates against the shared
/// schema/loader (FilterLoader), the >600 s interval split happens at
/// assemble-draft so the loader never quarantines, and the 15% warn / 50%
/// hard-cap coverage gates fire at draft time (spec §6.3/§7).
///
/// Skip entries reach the real pipeline through the llm.json artifact
/// contract: the injecting decorator writes LLM-shaped entries into the
/// working directory exactly where the (skipped) LLM stage's artifact would
/// live, then the real vision/merge/assemble stages process them.
/// </summary>
public sealed class DraftValidationTests : GateMatrixHarness
{
    private static readonly string CleanSrt = Srt(
        (1_000, 2_000, "Nothing objectionable here"));

    private sealed class LlmArtifactInjectingPipeline : IGenerationPipeline
    {
        private readonly GenerationPipeline _inner;
        private readonly IReadOnlyList<FilterEntry> _llmEntries;

        public LlmArtifactInjectingPipeline(GenerationPipeline inner, IReadOnlyList<FilterEntry> llmEntries)
        {
            _inner = inner;
            _llmEntries = llmEntries;
        }

        public List<string> ExecutedStageIds { get; } = [];

        public string ConfigurationFingerprint => _inner.ConfigurationFingerprint;

        public IReadOnlyList<GenerationStageDescriptor> Stages => _inner.Stages;

        public async Task<GenerationStageOutcome> ExecuteStageAsync(
            GenerationStageContext context, CancellationToken cancellationToken)
        {
            ExecutedStageIds.Add(context.Stage.StageId);
            if (context.Stage.StageId == "vision-confirm")
            {
                // Stage-3 artifact contract: the wordlist-only run leaves this
                // empty; the test stands in for the LLM classifier output.
                File.WriteAllText(
                    Path.Combine(context.WorkingDirectory, "llm.json"),
                    JsonSerializer.Serialize(_llmEntries, GateMatrixJson.CamelCase));
            }

            return await _inner.ExecuteStageAsync(context, cancellationToken);
        }
    }

    private (GenerationJobQueue Queue, GenerationJob Job, LlmArtifactInjectingPipeline Pipeline)
        RunWithLlmEntries(IReadOnlyList<FilterEntry> llmEntries, long runtimeMs)
    {
        var store = NewConfigStore();
        var queue = NewQueue(store);
        var inner = NewRealPipeline(
            new FakeSubtitleAcquisition(CleanSrt),
            new FakeItemProvisioner(MovieItem(runtimeMs: runtimeMs)),
            store,
            Dir);
        var pipeline = new LlmArtifactInjectingPipeline(inner, llmEntries);
        var job = Enqueue(queue, pipeline);
        NewRunner(queue, pipeline, store).ExecuteAsync(NoProgress, CancellationToken.None)
            .GetAwaiter().GetResult();
        return (queue, job, pipeline);
    }

    private static FilterDocument LoadDraft(string draftPath) =>
        JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(draftPath))!;

    private static FilterLoader NewLoader() =>
        new(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new FilterLoadOptions());

    /// <summary>
    /// The pipeline's draft has no filterId/revisionId on purpose: document
    /// identity is assigned when the draft is promoted (submitted to
    /// Community / imported, spec §4 + §6.1 step 4), not at assembly time.
    /// These helpers validate everything the assemble stage is responsible
    /// for, then promote (stamp identity the way import would) and prove the
    /// promoted draft passes the loader end to end.
    /// </summary>
    private static IReadOnlyList<string> ContentValidationErrors(FilterDocument doc) =>
        NewLoader().Validate(doc).Where(e => !e.Contains("filterId is required")).ToList();

    private static FilterDocument Promote(FilterDocument doc)
    {
        doc.FilterId = "flt_gatematrix";
        doc.RevisionId = "rev_gatematrix";
        return doc;
    }

    [Fact]
    public void AssembleDraft_SplitsEntryAbove600sCap_LoaderDoesNotQuarantine()
    {
        // One 700 s skip against a 90 min runtime (13% coverage — below the
        // warning threshold, so only the split is under test).
        var (queue, job, _) = RunWithLlmEntries([ViolenceSkip(0, 700_000)], runtimeMs: 5_400_000);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);

        var doc = LoadDraft(finished.DraftPath!);
        Assert.Equal(2, doc.Entries.Count);
        Assert.Equal((0, 600_000), (doc.Entries[0].StartMs, doc.Entries[0].EndMs));
        Assert.Equal((600_000, 700_000), (doc.Entries[1].StartMs, doc.Entries[1].EndMs));
        Assert.All(doc.Entries, e => Assert.True(e.EndMs - e.StartMs <= 600_000));

        // The split draft passes every loader validation rule for its content
        // (schema version, timeline bounds, 600 s cap, coverage caps, sort);
        // after promotion stamps document identity, the loader accepts it
        // outright — a directory load reports it as loaded, not quarantined.
        Assert.Empty(ContentValidationErrors(doc));
        var filterDir = Path.Combine(Dir, "filter-load");
        Directory.CreateDirectory(filterDir);
        File.WriteAllText(
            Path.Combine(filterDir, "draft.json"),
            JsonSerializer.Serialize(Promote(doc), GateMatrixJson.CamelCase));
        var dirLoader = new FilterLoader(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            new FilterLoadOptions { FilterDataDirectory = filterDir });
        var load = dirLoader.LoadFromDirectory();
        Assert.Empty(load.Quarantined);
        Assert.Single(load.Loaded);
    }

    [Fact]
    public void AssembleDraft_CoverageAbove50PercentHardCap_Fails()
    {
        // 700 s skip (split at 600 s) against a 20 min runtime → 58.3% coverage.
        var (queue, job, pipeline) = RunWithLlmEntries([ViolenceSkip(0, 700_000)], runtimeMs: 1_200_000);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Failed, finished.Status);
        Assert.Null(finished.DraftPath);

        var assemble = finished.Stages.Single(s => s.StageId == "assemble-draft");
        Assert.Contains("exceeds the 50% hard cap", assemble.Detail);
        Assert.False(File.Exists(Path.Combine(Dir, "jobs", job.JobId, "draft.json")),
            "hard-cap rejection must not write a draft");
        Assert.Contains("assemble-draft", pipeline.ExecutedStageIds);
    }

    [Fact]
    public void AssembleDraft_CoverageBetween15And50Percent_SucceedsWithWarning()
    {
        // 300 s skip against a 20 min runtime → 25% coverage.
        var (queue, job, _) = RunWithLlmEntries([ViolenceSkip(0, 300_000)], runtimeMs: 1_200_000);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);

        var assemble = finished.Stages.Single(s => s.StageId == "assemble-draft");
        Assert.Contains("warning threshold", assemble.Detail);
        Assert.Contains("skip coverage 25", assemble.Detail); // P0-format percent

        // The warned draft is still content-valid for the loader (a warning
        // is not a quarantine).
        Assert.Empty(ContentValidationErrors(LoadDraft(finished.DraftPath!)));
    }

    [Fact]
    public void AssembleDraft_CoverageBelow15Percent_SucceedsWithoutWarning()
    {
        // 100 s skip against a 20 min runtime → 8.3% coverage.
        var (queue, job, _) = RunWithLlmEntries([ViolenceSkip(0, 100_000)], runtimeMs: 1_200_000);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);

        var assemble = finished.Stages.Single(s => s.StageId == "assemble-draft");
        Assert.DoesNotContain("warning threshold", assemble.Detail);
        Assert.Contains("skip coverage 8", assemble.Detail);
        Assert.Empty(ContentValidationErrors(LoadDraft(finished.DraftPath!)));
    }
}
