using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Synchronization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class FilterSynchronizationWave7Tests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("88888888-8888-8888-8888-888888888888");
    private const string TmdbId = "812583";
    private const long DocRuntimeMs = 8_661_000;
    private const long LocalRuntimeMs = 8_775_872;
    private const string FilterId = "flt_wudm_w7";

    private sealed class FakeSubtitleSource : ILocalSubtitleSource
    {
        private readonly IReadOnlyList<SubtitleCue> _cues;

        public FakeSubtitleSource(IReadOnlyList<SubtitleCue> cues) => _cues = cues;

        public Task<LocalSubtitleSet?> GetAsync(
            Guid itemId,
            string? mediaPath,
            long? runtimeMs,
            SynchronizationSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalSubtitleSet?>(
                new LocalSubtitleSet(_cues, "embedded:1:w7key0000001", "embedded", "eng", false, null));
    }

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly string _syncDir;
    private readonly FilterLoader? _priorFilters;
    private readonly ILocalSubtitleSource? _priorSource;
    private readonly IFilterSynchronizationService? _priorService;
    private readonly IBindingStore? _priorBindings;

    public FilterSynchronizationWave7Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-w7-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        _syncDir = Path.Combine(_dir, "synchronization");
        Directory.CreateDirectory(_filterDir);
        Directory.CreateDirectory(_syncDir);
        _priorFilters = AngelFinRuntime.Filters;
        _priorSource = AngelFinRuntime.SynchronizationSubtitleSource;
        _priorService = AngelFinRuntime.SynchronizationService;
        _priorBindings = AngelFinRuntime.BindingStore;
        AngelFinRuntime.BindingStore = new JsonBindingStore(Path.Combine(_dir, "bindings"));
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationSubtitleSource = _priorSource;
        AngelFinRuntime.SynchronizationService = _priorService;
        AngelFinRuntime.BindingStore = _priorBindings;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static FilterDocument WudmDoc()
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(
            SyntheticFilterAndSubs.DefaultAnchorCount, 120_000, 8_300_000);
        var entries = new List<FilterEntry>();
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(starts[i], SyntheticFilterAndSubs.LabelFor(i)));
        }

        return new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = FilterId,
            RevisionId = "rev-w7-1",
            Work = new WorkInfo { TmdbId = 812583, Title = "Wake Up Dead Man", Year = 2025, MediaType = "movie" },
            Edition = new EditionInfo { Name = "Streaming cut", RuntimeMs = DocRuntimeMs },
            Entries = entries
        };
    }

    private static List<SubtitleCue> OffsetCues(long offsetMs, int count = SyntheticFilterAndSubs.DefaultAnchorCount)
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(
            SyntheticFilterAndSubs.DefaultAnchorCount, 120_000, 8_300_000);
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < count; i++)
        {
            var start = starts[i] + offsetMs;
            cues.Add(new SubtitleCue(i + 1, start, start + SyntheticFilterAndSubs.CueDurationMs,
                SyntheticFilterAndSubs.LabelFor(i)));
        }

        return cues;
    }

    private void RegisterFilter(FilterDocument doc)
    {
        File.WriteAllText(Path.Combine(_filterDir, doc.FilterId + ".json"), JsonSerializer.Serialize(doc));
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private static SynchronizationKey KeyFor(string filterId = FilterId) =>
        new(ItemId, string.Empty, string.Empty, filterId, "rev-w7-1");

    [Fact]
    public async Task AnalyzeAsync_AutoAcceptsBinding_ForWudmShapedTermAnchorResult()
    {
        var doc = WudmDoc();
        RegisterFilter(doc);
        var settings = new SynchronizationSettings().Clamp();
        var warnings = new List<string>();
        var service = new FilterSynchronizationService(
            new JsonSynchronizationStore(_syncDir, warnings.Add),
            settings,
            warnings.Add,
            new FakeSubtitleSource(OffsetCues(1958)),
            pathResolver: _ => null,
            runtimeResolver: _ => LocalRuntimeMs,
            tmdbResolver: _ => TmdbId);

        var key = KeyFor();
        var result = await service.AnalyzeAsync(key, ItemId, LocalRuntimeMs);

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.OffsetMs, 1957, 1959);
        Assert.True(result.Confidence >= 0.75);

        var binding = AngelFinRuntime.BindingStore!.Get(ItemId, string.Empty);
        Assert.NotNull(binding);
        Assert.Equal(FilterId, binding!.FilterId);
        Assert.Equal(TmdbId, binding.Edition!.TmdbId);
        Assert.Equal(DocRuntimeMs, binding.Edition.RuntimeMs);
        Assert.Equal(LocalRuntimeMs, binding.Edition.ItemRuntimeMs);
        Assert.True(EditionMatchService.IsBindingValid(binding, doc, TmdbId, LocalRuntimeMs));
        Assert.Contains(warnings, w => w.Contains("auto-accepted edition binding", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("(ConstantOffset, 1958 ms, conf ", StringComparison.Ordinal));

        // Stored result is auto-applicable with no manual offset under default settings.
        var context = new SyncContext(ItemId, string.Empty, string.Empty, LocalRuntimeMs);
        var applied = service.ApplyForPlayback(context, doc);
        Assert.True(applied.Applied);
        Assert.Equal(SynchronizationState.ConstantOffset, applied.State);
        Assert.Equal(1958, applied.OffsetMs);
        Assert.Equal(doc.Entries[0].StartMs + 1958, applied.Document.Entries[0].StartMs);
    }

    [Fact]
    public async Task AnalyzeAsync_LowConfidence_DoesNotAutoBind()
    {
        var doc = WudmDoc();
        RegisterFilter(doc);
        var settings = new SynchronizationSettings().Clamp();
        var warnings = new List<string>();
        var service = new FilterSynchronizationService(
            new JsonSynchronizationStore(_syncDir, warnings.Add),
            settings,
            warnings.Add,
            new FakeSubtitleSource(OffsetCues(1958, count: 3)),
            pathResolver: _ => null,
            runtimeResolver: _ => LocalRuntimeMs,
            tmdbResolver: _ => TmdbId);

        var key = KeyFor();
        var result = await service.AnalyzeAsync(key, ItemId, LocalRuntimeMs);

        Assert.Equal(SynchronizationState.LowConfidence, result.Status);
        Assert.Null(AngelFinRuntime.BindingStore!.Get(ItemId, string.Empty));
        Assert.DoesNotContain(warnings, w => w.Contains("auto-accepted edition binding", StringComparison.Ordinal));
    }

    [Fact]
    public void TryEnqueueForPlayback_EnqueuesOnce_WhenNoResult_AndKicksTask()
    {
        var doc = WudmDoc();
        var queueDir = Path.Combine(_dir, "queue-enqueue");
        var queue = new SynchronizationAnalysisQueue(queueDir);
        var kicks = 0;
        var service = new FilterSynchronizationService(
            new JsonSynchronizationStore(_syncDir),
            new SynchronizationSettings().Clamp(),
            warn: null,
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, LocalRuntimeMs);

        service.TryEnqueueForPlayback(context, doc, string.Empty, doc);

        Assert.Equal(1, queue.Counts().Total);
        Assert.Equal(1, queue.Counts().Queued);
        Assert.Equal(1, kicks);

        // Dedupe: a second call does not enqueue or kick again.
        service.TryEnqueueForPlayback(context, doc, string.Empty, doc);
        Assert.Equal(1, queue.Counts().Total);
        Assert.Equal(1, kicks);
    }

    [Fact]
    public void TryEnqueueForPlayback_Skips_WhenCurrentResultExists()
    {
        var doc = WudmDoc();
        var store = new JsonSynchronizationStore(_syncDir);
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = ItemId.ToString("D"),
            MediaSourceId = string.Empty,
            EpisodeKey = string.Empty,
            FilterId = FilterId,
            RevisionId = "rev-w7-1",
            Status = SynchronizationState.ConstantOffset,
            AlgorithmVersion = 1,
            SettingsVersion = 1
        });
        var queueDir = Path.Combine(_dir, "queue-current");
        var queue = new SynchronizationAnalysisQueue(queueDir);
        var kicks = 0;
        var service = new FilterSynchronizationService(
            store,
            new SynchronizationSettings().Clamp(),
            warn: null,
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, LocalRuntimeMs);

        service.TryEnqueueForPlayback(context, doc, string.Empty, doc);

        Assert.Equal(0, queue.Counts().Total);
        Assert.Equal(0, kicks);
    }

    [Fact]
    public void TryEnqueueForPlayback_Skips_WhenFlagFalse()
    {
        var doc = WudmDoc();
        var queueDir = Path.Combine(_dir, "queue-flag");
        var queue = new SynchronizationAnalysisQueue(queueDir);
        var kicks = 0;
        var settings = new SynchronizationSettings { AutoAnalyzeOnMatch = false }.Clamp();
        var service = new FilterSynchronizationService(
            new JsonSynchronizationStore(_syncDir),
            settings,
            warn: null,
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, LocalRuntimeMs);

        service.TryEnqueueForPlayback(context, doc, string.Empty, doc);

        Assert.Equal(0, queue.Counts().Total);
        Assert.Equal(0, kicks);
    }

    [Fact]
    public void TryEnqueueForPlayback_NeverThrows_WhenQueueNull()
    {
        var doc = WudmDoc();
        var priorQueue = AngelFinRuntime.SynchronizationAnalysisQueue;
        AngelFinRuntime.SynchronizationAnalysisQueue = null;
        try
        {
            var service = new FilterSynchronizationService(
                new JsonSynchronizationStore(_syncDir),
                new SynchronizationSettings().Clamp(),
                warn: null,
                analysisQueue: null,
                analysisTaskKicker: null);
            var context = new SyncContext(ItemId, string.Empty, string.Empty, LocalRuntimeMs);

            var ex = Record.Exception(() =>
                service.TryEnqueueForPlayback(context, doc, string.Empty, doc));
            Assert.Null(ex);
        }
        finally
        {
            AngelFinRuntime.SynchronizationAnalysisQueue = priorQueue;
        }
    }
}
