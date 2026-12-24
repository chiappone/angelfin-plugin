using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Generation.GateMatrix;

/// <summary>Fake clock for the gate matrix (same pattern as GenerationRunnerTaskTests).</summary>
public sealed class GateFakeTimeProvider : ITimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>
/// Scriptable <see cref="ISubtitleAcquisitionService"/>: returns a fixed SRT
/// text and counts calls (used to prove a resumed job does NOT re-acquire).
/// The optional <c>onCall</c> hook runs before the result is returned, so a
/// test can cancel the run token from inside the acquisition stage.
/// </summary>
internal sealed class FakeSubtitleAcquisition : ISubtitleAcquisitionService
{
    private readonly string _srt;
    private readonly Action<int>? _onCall;

    public FakeSubtitleAcquisition(string srt, Action<int>? onCall = null)
    {
        _srt = srt;
        _onCall = onCall;
    }

    public int CallCount { get; private set; }

    public Task<SubtitleAcquisitionResult> AcquireAsync(
        SubtitleAcquisitionRequest request, CancellationToken cancellationToken = default)
    {
        CallCount++;
        _onCall?.Invoke(CallCount);
        return Task.FromResult(new SubtitleAcquisitionResult(
            _srt, SubtitleAcquisitionSource.Embedded, 0));
    }
}

/// <summary>In-memory <see cref="IGenerationItemProvisioner"/>.</summary>
internal sealed class FakeItemProvisioner : IGenerationItemProvisioner
{
    private readonly Dictionary<string, GenerationItemInfo> _items;

    public FakeItemProvisioner(params GenerationItemInfo[] items) =>
        _items = items.ToDictionary(i => i.ItemId, StringComparer.Ordinal);

    public GenerationItemInfo? Resolve(string itemId) =>
        _items.TryGetValue(itemId, out var item) ? item : null;
}

/// <summary>
/// Wraps the real <see cref="GenerationPipeline"/> and records which stage
/// ids actually executed per run (the runner skips persisted completed
/// stages, so this makes resume behavior observable). An optional hook runs
/// before a stage executes — used to throw a stage-level
/// <see cref="OperationCanceledException"/> at a chosen stage.
/// </summary>
internal sealed class RecordingPipeline : IGenerationPipeline
{
    private readonly IGenerationPipeline _inner;

    public RecordingPipeline(IGenerationPipeline inner) =>
        _inner = inner;

    public Func<GenerationStageContext, Task>? OnBeforeStage { get; init; }

    public List<string> ExecutedStageIds { get; } = [];

    public string ConfigurationFingerprint => _inner.ConfigurationFingerprint;

    public IReadOnlyList<GenerationStageDescriptor> Stages => _inner.Stages;

    public async Task<GenerationStageOutcome> ExecuteStageAsync(
        GenerationStageContext context, CancellationToken cancellationToken)
    {
        if (OnBeforeStage is not null)
        {
            await OnBeforeStage(context);
        }

        ExecutedStageIds.Add(context.Stage.StageId);
        return await _inner.ExecuteStageAsync(context, cancellationToken);
    }
}

/// <summary>JSON options matching the pipeline's artifact serialization.</summary>
internal static class GateMatrixJson
{
    public static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>Shared fixtures for the PLG-109 gate matrix tests.</summary>
public abstract class GateMatrixHarness : IDisposable
{
    protected string Dir { get; } = Path.Combine(
        Path.GetTempPath(), "angelfin-gatematrix-tests", Guid.NewGuid().ToString("N"));

    protected GateFakeTimeProvider Time { get; } = new();

    protected PluginTaskProgressRegistry Registry { get; } = new();

    protected GateMatrixHarness() => Directory.CreateDirectory(Dir);

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ }
    }

    protected GenerationConfigStore NewConfigStore(string? dir = null)
    {
        var store = new GenerationConfigStore(dir ?? Dir);
        store.Save(new GenerationConfig
        {
            GenerationEnabled = true
            // No LLM endpoint → LlmGenerationReady == false: the wordlist-only
            // path (§6.1). Consent must be on or the master toggle clamps off
            // and nothing can be enqueued.
        });
        return store;
    }

    protected GenerationJobQueue NewQueue(GenerationConfigStore? store = null, string? dir = null) =>
        new(dir ?? Dir, store ?? NewConfigStore(dir), Time, _ => { });

    protected GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        GenerationConfigStore? store = null,
        string? dataDir = null) =>
        new(queue, pipeline, store ?? NewConfigStore(), Time, Registry, dataDir ?? Dir,
            NullLogger<GenerationRunnerTask>.Instance);

    protected GenerationJob Enqueue(
        GenerationJobQueue queue, IGenerationPipeline pipeline, string itemId = "item1")
    {
        var (job, created) = queue.Enqueue(
            new GenerationJobRequest(itemId, null, ["language", "violence"]),
            pipeline.ConfigurationFingerprint);
        Assert.True(created);
        Assert.NotNull(job);
        return job!;
    }

    /// <summary>The real 7-stage pipeline with no-LLM wiring: vision/LLM stages skip cleanly.</summary>
    protected static GenerationPipeline NewRealPipeline(
        ISubtitleAcquisitionService subtitles,
        IGenerationItemProvisioner items,
        IGenerationConfigStore configStore,
        string dataDir) =>
        new(
            subtitles,
            items,
            new TrickplaySheetReader(),
            new SceneMergeService(),
            new LlmChatClient(),
            new VisionConfirmService(new TrickplaySheetReader(), new LlmChatClient()),
            new VisionSweepService(new TrickplaySheetReader(), new LlmChatClient()),
            configStore,
            dataDir,
            NullLogger<GenerationPipeline>.Instance);

    protected static GenerationItemInfo MovieItem(string id = "item1", long runtimeMs = 1_200_000) =>
        new(id, "Test Movie", 2026, "movie", runtimeMs);

    protected static IProgress<double> NoProgress { get; } = new Progress<double>(_ => { });

    /// <summary>Builds an SRT document from (startMs, endMs, text) cues.</summary>
    protected static string Srt(params (long StartMs, long EndMs, string Text)[] cues) =>
        string.Join("\n\n", cues.Select((c, i) =>
            $"{i + 1}\n{Stamp(c.StartMs)} --> {Stamp(c.EndMs)}\n{c.Text}")) + "\n";

    private static string Stamp(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    /// <summary>A schema-valid violence/skip entry as the LLM classifier would emit.</summary>
    protected static FilterEntry ViolenceSkip(long startMs, long endMs) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = "skip",
        Category = "violence",
        Subcategory = "scene",
        Severity = 3,
        Label = "Fight scene",
        Provenance = new ProvenanceInfo { Source = "llm", Confidence = 0.9, Reviewed = false }
    };
}

/// <summary>
/// PLG-109 matrix row 2: the wordlist-only path produces a valid draft with
/// NO LLM endpoint configured (spec §6.1 — profanity analysis runs on CPU).
/// Full run: real GenerationPipeline (7 stages) driven by the real
/// GenerationRunnerTask + GenerationJobQueue over a temp data dir.
/// </summary>
public sealed class NoLlmPathTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (5_000, 6_500, "Get out of my way, damn it"),
        (10_000, 11_000, "Thank you so much"));

    [Fact]
    public async Task FullRun_NoLlmConfigured_ProducesWordlistOnlyDraft()
    {
        var subtitles = new FakeSubtitleAcquisition(TestSrt);
        var pipeline = NewRealPipeline(subtitles, new FakeItemProvisioner(MovieItem()), NewConfigStore(), Dir);
        var queue = NewQueue(NewConfigStore());
        var job = Enqueue(queue, pipeline);
        var runner = NewRunner(queue, pipeline, NewConfigStore());

        await runner.ExecuteAsync(NoProgress, CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.NotNull(finished.DraftPath);
        Assert.True(File.Exists(finished.DraftPath), "draft file must exist on disk");
        Assert.Equal(7, finished.Stages.Count);
        Assert.All(finished.Stages, s => Assert.Equal(GenerationStageStatus.Completed, s.Status));

        // Stage details: wordlist ran, LLM skipped with the §6.1 detail,
        // vision stages skipped cleanly.
        var byId = finished.Stages.ToDictionary(s => s.StageId, StringComparer.Ordinal);
        Assert.Contains("2 language entry(ies) from wordlist", byId["wordlist-classify"].Detail);
        Assert.Contains("wordlist-only draft (§6.1)", byId["llm-classify"].Detail);
        Assert.Contains("skipped", byId["vision-confirm"].Detail);
        Assert.Contains("no LLM endpoint configured", byId["vision-confirm"].Detail);
        Assert.Contains("skipped", byId["vision-sweep"].Detail);
        Assert.Contains("no LLM endpoint configured", byId["vision-sweep"].Detail);
        Assert.Equal(1, subtitles.CallCount);
    }

    [Fact]
    public async Task Draft_DeserializesIntoFilterDocument_WithWordlistEntries()
    {
        var pipeline = NewRealPipeline(
            new FakeSubtitleAcquisition(TestSrt),
            new FakeItemProvisioner(MovieItem()),
            NewConfigStore(), Dir);
        var queue = NewQueue(NewConfigStore());
        var job = Enqueue(queue, pipeline);
        await NewRunner(queue, pipeline, NewConfigStore()).ExecuteAsync(NoProgress, CancellationToken.None);

        var draftPath = queue.Jobs.Single(j => j.JobId == job.JobId).DraftPath;
        Assert.NotNull(draftPath);

        var doc = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(draftPath!));
        Assert.NotNull(doc);
        Assert.Equal(1, doc!.SchemaVersion);
        Assert.Equal("Test Movie", doc.Work.Title);
        Assert.Equal(1_200_000, doc.Edition.RuntimeMs);

        // Wordlist output: language mutes from the two profane cues only.
        Assert.Equal(2, doc.Entries.Count);
        Assert.All(doc.Entries, e =>
        {
            Assert.Equal("language", e.Category);
            Assert.Equal("mute", e.RecommendedAction);
            Assert.Equal("profanity", e.Subcategory);
            Assert.Equal(2, e.Severity);
        });
        Assert.Contains("hell", doc.Entries[0].Label);
        Assert.Contains("damn", doc.Entries[1].Label);
        Assert.Equal(880, doc.Entries[0].StartMs);   // cue padded ±120 ms
        Assert.Equal(2_120, doc.Entries[0].EndMs);
        Assert.Equal(4_880, doc.Entries[1].StartMs);
        Assert.Equal(6_620, doc.Entries[1].EndMs);

        // Coverage bookkeeping: the test subtitle spans only ~11 s of a
        // 20-minute runtime, so the shared quality gate fails (runtime mismatch)
        // and language coverage is honestly partial; violence was requested but
        // neither LLM nor vision ran, so it is notAnalyzed.
        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.Equal("notAnalyzed", doc.Coverage.Violence);
        Assert.Equal(2, doc.Meta!.Counts!.Mute);
        Assert.Equal(0, doc.Meta.Counts.Skip);
    }
}
