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
using AngelFin.Plugin.Synchronization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class FilterSynchronizationAnalyzeServiceTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private sealed class MemoryStore : ISynchronizationStore
    {
        public SynchronizationSettings Settings { get; set; } = new SynchronizationSettings().Clamp();

        public Dictionary<SynchronizationKey, SynchronizationResult> Results { get; } = new();

        public Dictionary<SynchronizationKey, ManualTimingAdjustment> Manual { get; } = new();

        public SynchronizationResult? GetResult(SynchronizationKey key) =>
            Results.TryGetValue(key, out var value) ? value : null;

        public void SaveResult(SynchronizationResult result) => Results[KeyOf(
            result.MediaItemId, result.MediaSourceId, result.EpisodeKey, result.FilterId, result.RevisionId)] = result;

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) =>
            Manual.TryGetValue(key, out var value) ? value : null;

        public void SaveManual(ManualTimingAdjustment manual) => Manual[KeyOf(
            manual.MediaItemId, manual.MediaSourceId, manual.EpisodeKey, manual.FilterId, manual.RevisionId)] = manual;

        public bool RemoveManual(SynchronizationKey key) => Manual.Remove(key);

        public bool Invalidate(SynchronizationKey key) => Results.Remove(key);

        public IReadOnlyList<SynchronizationResult> LoadResults() => Results.Values.ToList();

        public IReadOnlyList<ManualTimingAdjustment> LoadManual() => Manual.Values.ToList();

        public SynchronizationSettings LoadSettings() => Settings;

        public void SaveSettings(SynchronizationSettings settings) => Settings = settings;

        private static SynchronizationKey KeyOf(
            string? mediaItemId, string? mediaSourceId, string? episodeKey, string? filterId, string? revisionId)
        {
            Guid.TryParse(mediaItemId, out var id);
            return new SynchronizationKey(id, mediaSourceId ?? string.Empty, episodeKey ?? string.Empty, filterId ?? string.Empty, revisionId);
        }
    }

    private sealed class FakeSubtitleSource : ILocalSubtitleSource
    {
        private readonly Func<CancellationToken, Task<LocalSubtitleSet?>> _factory;
        private readonly object _lock = new();

        public FakeSubtitleSource(LocalSubtitleSet? set)
            : this(_ => Task.FromResult(set))
        {
        }

        public FakeSubtitleSource(Func<CancellationToken, Task<LocalSubtitleSet?>> factory) => _factory = factory;

        public int Calls { get; private set; }

        public int Active { get; private set; }

        public int MaxActive { get; private set; }

        public async Task<LocalSubtitleSet?> GetAsync(
            Guid itemId,
            string? mediaPath,
            long? runtimeMs,
            SynchronizationSettings settings,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                Calls++;
                Active++;
                if (Active > MaxActive)
                {
                    MaxActive = Active;
                }
            }

            try
            {
                return await _factory(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    Active--;
                }
            }
        }
    }

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FilterLoader? _priorFilters;
    private readonly ILocalSubtitleSource? _priorSource;
    private readonly IFilterSynchronizationService? _priorService;

    public FilterSynchronizationAnalyzeServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-analyze-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        _priorFilters = AngelFinRuntime.Filters;
        _priorSource = AngelFinRuntime.SynchronizationSubtitleSource;
        _priorService = AngelFinRuntime.SynchronizationService;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationSubtitleSource = _priorSource;
        AngelFinRuntime.SynchronizationService = _priorService;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void RegisterFilter(FilterDocument doc)
    {
        File.WriteAllText(
            Path.Combine(_filterDir, doc.FilterId + ".json"),
            JsonSerializer.Serialize(doc));
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private static LocalSubtitleSet SetFor(IReadOnlyList<SubtitleCue> cues, string key = "embedded:1:abc123def456") =>
        new(cues, key, "embedded", "eng", ChecksPassed: false, RejectReason: null);

    private static (FilterSynchronizationService Service, MemoryStore Store, FakeSubtitleSource Source, List<string> Warnings) Build(
        MemoryStore? store = null,
        FakeSubtitleSource? source = null,
        SynchronizationSettings? settings = null,
        Func<DateTimeOffset>? clock = null)
    {
        var memStore = store ?? new MemoryStore();
        var fakeSource = source ?? new FakeSubtitleSource(SetFor(SyntheticFilterAndSubs.Cues(2400)));
        var warnings = new List<string>();
        var service = new FilterSynchronizationService(
            memStore,
            settings ?? memStore.Settings,
            warnings.Add,
            fakeSource,
            pathResolver: _ => null,
            clock: clock);
        return (service, memStore, fakeSource, warnings);
    }

    [Fact]
    public async Task Analyze_PersistsResult_InvalidatesOldApproval_KeepsManual()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore();
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);
        store.Results[key] = new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            OffsetMs = 999,
            ApprovedForEnforcement = true
        };
        store.SaveManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 100
        });
        var (service, _, _, warnings) = Build(store);

        var result = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.OffsetMs, 2399, 2401);
        Assert.False(result.ApprovedForEnforcement);
        Assert.Equal(1.0, result.ScaleFactor);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, result.Method);
        Assert.Equal("embedded:1:abc123def456", result.SubtitleKey);
        Assert.Equal(SyntheticFilterAndSubs.RuntimeMs, result.LocalRuntimeMs);
        Assert.NotNull(service.GetResult(key));
        Assert.NotNull(service.GetManual(key));
        Assert.Equal(100, service.GetManual(key)!.OffsetMs);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Analyze_WritesResultThroughJsonStore_CamelCaseRoundTrip()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var syncDir = Path.Combine(_dir, "sync");
        var warnings = new List<string>();
        var store = new JsonSynchronizationStore(syncDir, warnings.Add);
        var source = new FakeSubtitleSource(SetFor(SyntheticFilterAndSubs.Cues(2400)));
        var service = new FilterSynchronizationService(store, null, warnings.Add, source);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);

        await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        var reloaded = new JsonSynchronizationStore(syncDir, warnings.Add).GetResult(key);
        Assert.NotNull(reloaded);
        Assert.Equal(SynchronizationState.ConstantOffset, reloaded!.Status);
        Assert.Equal(2400, reloaded.OffsetMs);
        Assert.False(reloaded.ApprovedForEnforcement);
        Assert.Equal(23, reloaded.MatchedAnchors);
        var json = File.ReadAllText(Path.Combine(syncDir, "results", key.ToStorageKey() + ".json"));
        Assert.Contains("\"approvedForEnforcement\": false", json);
        Assert.Contains("\"matchedAnchors\": 23", json);
        Assert.Contains("\"status\": \"ConstantOffset\"", json);
        Assert.Contains("\"method\": \"SubtitleAnchors\"", json);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Analyze_CanceledToken_Throws_AndStoresNothing()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore();
        var (service, _, _, _) = Build(store);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs, cts.Token));

        Assert.Null(service.GetResult(key));
    }

    [Fact]
    public async Task Analyze_Reanalysis_StoresNewAnalyzedAtUtc()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore();
        var tick = 0;
        DateTimeOffset Clock() => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero).AddMinutes(tick++);
        var (service, _, _, _) = Build(store, clock: Clock);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);

        var first = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);
        var second = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.NotEqual(first.AnalyzedAtUtc, second.AnalyzedAtUtc);
        Assert.Equal(second.AnalyzedAtUtc, service.GetResult(key)!.AnalyzedAtUtc);
    }

    [Fact]
    public async Task Analyze_ConcurrencyOne_SerializesConcurrentRuns()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore();
        store.Settings = new SynchronizationSettings { BackgroundAnalysisConcurrency = 1 }.Clamp();
        var source = new FakeSubtitleSource(async ct =>
        {
            await Task.Delay(60, ct).ConfigureAwait(false);
            return SetFor(SyntheticFilterAndSubs.Cues(2400));
        });
        var (service, _, fakeSource, _) = Build(store, source);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);

        await Task.WhenAll(
            service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs),
            service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs));

        Assert.Equal(2, fakeSource.Calls);
        Assert.Equal(1, fakeSource.MaxActive);
    }

    [Fact]
    public async Task Analyze_V3SeriesDocument_ResolvesEpisodeBlock()
    {
        const string filterId = "flt_sync_series_synth";
        var episode1Entries = new List<FilterEntry>
        {
            SyntheticFilterAndSubs.WordlistEntry(500_000, "episode one dialogue line alpha"),
            SyntheticFilterAndSubs.WordlistEntry(1_500_000, "episode one dialogue line beta"),
            SyntheticFilterAndSubs.WordlistEntry(2_500_000, "episode one dialogue line gamma")
        };
        var episode2Entries = Enumerable.Range(0, 12)
            .Select(i => SyntheticFilterAndSubs.WordlistEntry(
                SyntheticFilterAndSubs.BuildReferenceStarts(12)[i], SyntheticFilterAndSubs.LabelFor(i)))
            .ToList();
        var doc = new FilterDocument
        {
            SchemaVersion = 3,
            FilterId = filterId,
            RevisionId = "rev-series-synth",
            Work = new WorkInfo { TmdbId = 1396, Title = "Synthetic Series", Year = 2020, MediaType = "series" },
            Episodes = new List<FilterEpisode>
            {
                new()
                {
                    SeasonNumber = 1,
                    EpisodeNumber = 1,
                    EpisodeTitle = "One",
                    Edition = new EditionInfo { Name = "theatrical", RuntimeMs = 3_480_000 },
                    Entries = episode1Entries
                },
                new()
                {
                    SeasonNumber = 1,
                    EpisodeNumber = 2,
                    EpisodeTitle = "Two",
                    Edition = new EditionInfo { Name = "theatrical", RuntimeMs = SyntheticFilterAndSubs.RuntimeMs },
                    Entries = episode2Entries
                }
            }
        };
        RegisterFilter(doc);
        var store = new MemoryStore();
        var cues = SyntheticFilterAndSubs.Cues(2400, anchorCount: 12);
        var source = new FakeSubtitleSource(SetFor(cues));
        var (service, _, _, _) = Build(store, source);
        var key = new SynchronizationKey(ItemId, "ms", "S01E02", filterId, "rev-series-synth");

        var result = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal("S01E02", result.EpisodeKey);
        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.OffsetMs, 2399, 2401);
        Assert.Equal(12, result.TotalAnchors);
        Assert.NotNull(service.GetResult(key));
    }

    [Fact]
    public async Task Analyze_UnknownFilter_ReturnsFailed()
    {
        var store = new MemoryStore();
        var (service, _, _, _) = Build(store);
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });

        var result = await service.AnalyzeAsync(
            new SynchronizationKey(ItemId, "ms", string.Empty, "flt_missing", null),
            ItemId,
            SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.Failed, result.Status);
        Assert.Equal("filter not found", result.ReviewReason);
        Assert.Null(service.GetResult(new SynchronizationKey(ItemId, "ms", string.Empty, "flt_missing", null)));
    }

    [Fact]
    public async Task Analyze_NoSubtitleSource_ReturnsFailed()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        AngelFinRuntime.SynchronizationSubtitleSource = null;
        var store = new MemoryStore();
        var warnings = new List<string>();
        var service = new FilterSynchronizationService(store, null, warnings.Add);

        var result = await service.AnalyzeAsync(
            SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId), ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.Failed, result.Status);
        Assert.Equal("subtitle source unavailable", result.ReviewReason);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public async Task Analyze_NoUsableSubtitles_StoresInsufficientEvidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore();
        var source = new FakeSubtitleSource((LocalSubtitleSet?)null);
        var (service, _, _, _) = Build(store, source);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);

        var result = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.InsufficientEvidence, result.Status);
        Assert.Equal("no local subtitle cues", result.ReviewReason);
        Assert.NotNull(service.GetResult(key));
    }

    [Fact]
    public async Task Approve_SetsFlagAndPersists_ReturnsNullWhenNoResult()
    {
        var store = new MemoryStore();
        var (service, _, _, _) = Build(store);
        var key = SyntheticFilterAndSubs.Key(ItemId, "flt_sync_synth");

        Assert.Null(await service.ApproveAsync(key));

        store.Results[key] = new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2400,
            Confidence = 0.95
        };

        var approved = await service.ApproveAsync(key);

        Assert.NotNull(approved);
        Assert.True(approved!.ApprovedForEnforcement);
        Assert.True(store.Results[key].ApprovedForEnforcement);
        Assert.True(service.Invalidate(key));
        Assert.False(service.Invalidate(key));
    }

    [Fact]
    public void ApprovedResult_AppliesDespiteReportOnly_ButRespectsNumericGates()
    {
        var store = new MemoryStore();
        var settings = new SynchronizationSettings
        {
            ReportOnly = true,
            AutoApplyHighConfidence = false,
            MinConfidence = 0.80,
            EnableTimingOnlyMatching = false
        }.Clamp();
        var (service, _, _, _) = Build(store, settings: settings);
        var doc = SyntheticFilterAndSubs.Timeline(anchorCount: 2);
        var key = SyntheticFilterAndSubs.Key(ItemId, doc.FilterId);
        var result = new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 2400,
            ScaleFactor = 1.0,
            Confidence = 0.95,
            AlgorithmVersion = settings.AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion,
            LocalRuntimeMs = SyntheticFilterAndSubs.RuntimeMs
        };
        store.Results[key] = result;
        var context = new SyncContext(ItemId, key.MediaSourceId, string.Empty, SyntheticFilterAndSubs.RuntimeMs);

        var unapproved = service.ApplyForPlayback(context, doc);
        Assert.False(unapproved.Applied);

        result.ApprovedForEnforcement = true;
        var applied = service.ApplyForPlayback(context, doc);
        Assert.True(applied.Applied);
        Assert.Equal(2400, applied.OffsetMs);
        Assert.Equal(SynchronizationState.ConstantOffset, applied.State);
        Assert.Equal(doc.Entries[0].StartMs + 2400, applied.Document.Entries[0].StartMs);

        result.Confidence = 0.79;
        var lowConfidence = service.ApplyForPlayback(context, doc);
        Assert.False(lowConfidence.Applied);
        Assert.Contains("confidence", lowConfidence.Note);

        result.Confidence = 0.95;
        result.RequiresReview = true;
        var approvedWithReview = service.ApplyForPlayback(context, doc);
        Assert.True(approvedWithReview.Applied);
    }

    [Fact]
    public async Task TimingOnly_RequiresEnableAndApproval()
    {
        var settings = new SynchronizationSettings
        {
            ReportOnly = true,
            AutoApplyHighConfidence = false,
            MinConfidence = 0.40,
            EnableTimingOnlyMatching = false
        }.Clamp();
        var store = new MemoryStore();
        var (service, _, _, _) = Build(store, settings: settings);
        var doc = SyntheticFilterAndSubs.Timeline(anchorCount: 2);
        var key = SyntheticFilterAndSubs.Key(ItemId, doc.FilterId);
        var result = new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleTimingOnly,
            OffsetMs = 5000,
            ScaleFactor = 1.0,
            Confidence = 0.55,
            RequiresReview = true,
            AlgorithmVersion = settings.AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion,
            LocalRuntimeMs = SyntheticFilterAndSubs.RuntimeMs
        };
        store.Results[key] = result;
        var context = new SyncContext(ItemId, key.MediaSourceId, string.Empty, SyntheticFilterAndSubs.RuntimeMs);

        result.ApprovedForEnforcement = true;
        var disabled = service.ApplyForPlayback(context, doc);
        Assert.False(disabled.Applied);
        Assert.Equal("timing-only matching disabled", disabled.Note);

        settings.EnableTimingOnlyMatching = true;
        var enabled = service.ApplyForPlayback(context, doc);
        Assert.True(enabled.Applied);
        Assert.Equal(5000, enabled.OffsetMs);

        result.ApprovedForEnforcement = false;
        settings.ReportOnly = false;
        settings.AutoApplyHighConfidence = true;
        var unapproved = service.ApplyForPlayback(context, doc);
        Assert.False(unapproved.Applied);
        Assert.Equal("timing-only result requires approval", unapproved.Note);
    }
}
