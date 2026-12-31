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

public sealed class SynchronizationWave3IntegrationTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("99999999-9999-9999-9999-999999999999");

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

    private sealed class FixedSubtitleSource : ILocalSubtitleSource
    {
        private readonly IReadOnlyList<SubtitleCue> _cues;

        public FixedSubtitleSource(IReadOnlyList<SubtitleCue> cues) => _cues = cues;

        public Task<LocalSubtitleSet?> GetAsync(
            Guid itemId,
            string? mediaPath,
            long? runtimeMs,
            SynchronizationSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalSubtitleSet?>(
                new LocalSubtitleSet(_cues, "embedded:1:wave3key00001", "embedded", "eng", false, null));
    }

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FilterLoader? _priorFilters;
    private readonly IFilterSynchronizationService? _priorService;
    private readonly ILocalSubtitleSource? _priorSource;

    public SynchronizationWave3IntegrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-wave3-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        _priorFilters = AngelFinRuntime.Filters;
        _priorService = AngelFinRuntime.SynchronizationService;
        _priorSource = AngelFinRuntime.SynchronizationSubtitleSource;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationService = _priorService;
        AngelFinRuntime.SynchronizationSubtitleSource = _priorSource;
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

    private static (FilterSynchronizationService Service, MemoryStore Store) Build(
        SynchronizationSettings settings,
        IReadOnlyList<SubtitleCue> cues,
        Func<DateTimeOffset>? clock = null)
    {
        var store = new MemoryStore { Settings = settings.Clamp() };
        var warnings = new List<string>();
        var service = new FilterSynchronizationService(
            store,
            settings.Clamp(),
            warnings.Add,
            new FixedSubtitleSource(cues),
            pathResolver: _ => null,
            clock: clock ?? (() => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)));
        AngelFinRuntime.SynchronizationService = service;
        return (service, store);
    }

    private static SyncContext Context(string mediaSourceId = "media-source-1") =>
        new(ItemId, mediaSourceId, string.Empty, SyntheticFilterAndSubs.RuntimeMs);

    private static SynchronizationKey DefaultKey() =>
        SyntheticFilterAndSubs.Key(ItemId, "flt_sync_synth");

    [Fact]
    public async Task AnalyzeAsync_StoresLinearDrift_WhenDriftEnabledAndSupported()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts();
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < starts.Length; i++)
        {
            var local = (long)Math.Round(starts[i] * (24000.0 / 1001.0 / 24.0), MidpointRounding.AwayFromZero);
            cues.Add(new SubtitleCue(i + 1, local, local + SyntheticFilterAndSubs.CueDurationMs, SyntheticFilterAndSubs.LabelFor(i)));
        }

        var settings = new SynchronizationSettings { EnableDriftCorrection = true };
        var (service, store) = Build(settings, cues);
        var key = DefaultKey();

        var result = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.LinearDrift, result.Status);
        Assert.InRange(result.ScaleFactor, 0.9985, 0.9995);
        Assert.True(result.Confidence >= 0.8);
        Assert.False(result.RequiresReview);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, result.Method);
        Assert.NotNull(store.GetResult(key));
        Assert.Contains("\"drift\"", result.DiagnosticsJson);
        Assert.Contains("\"linearSelected\":true", result.DiagnosticsJson);
    }

    [Fact]
    public async Task PossibleDifferentEdition_StoredWithRequiresReview_AndNeverApplied()
    {
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 4_200_000, 4_800_000, 5_400_000, 6_000_000, 6_600_000 };
        var pairs = new List<(long ReferenceMs, long OffsetMs)>();
        foreach (var r in left) pairs.Add((r, 2400));
        foreach (var r in right) pairs.Add((r, 47_800));
        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(pairs);
        RegisterFilter(timeline);

        var settings = new SynchronizationSettings
        {
            ReportOnly = false,
            AutoApplyHighConfidence = true,
            EnableDriftCorrection = true
        };
        var (service, store) = Build(settings, cues);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId, revisionId: timeline.RevisionId);

        var analyzed = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);
        Assert.Equal(SynchronizationState.PossibleDifferentEdition, analyzed.Status);
        Assert.True(analyzed.RequiresReview);
        Assert.NotNull(analyzed.DiscontinuityReferenceMs);
        Assert.NotNull(analyzed.DiscontinuityDeltaMs);

        var approved = await service.ApproveAsync(key);
        Assert.NotNull(approved);
        Assert.True(approved!.ApprovedForEnforcement);

        var applied = service.ApplyForPlayback(Context("media-source-1"), timeline);

        Assert.False(applied.Applied);
        Assert.Same(timeline, applied.Document);
        Assert.NotNull(applied.Note);
        Assert.Contains("PossibleDifferentEdition", applied.Note);
        Assert.NotNull(store.GetResult(key));
    }

    [Fact]
    public async Task LinearDrift_AppliesWhenDriftEnabledAndApproved_AndShiftsProgressively()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var cues = new List<SubtitleCue>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts();
        for (var i = 0; i < starts.Length; i++)
        {
            var local = (long)Math.Round(starts[i] * 0.999, MidpointRounding.AwayFromZero);
            cues.Add(new SubtitleCue(i + 1, local, local + SyntheticFilterAndSubs.CueDurationMs, SyntheticFilterAndSubs.LabelFor(i)));
        }

        var settings = new SynchronizationSettings { EnableDriftCorrection = true };
        var (service, _) = Build(settings, cues);
        var key = DefaultKey();
        var analyzed = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);
        Assert.Equal(SynchronizationState.LinearDrift, analyzed.Status);
        await service.ApproveAsync(key);

        var applied = service.ApplyForPlayback(Context(), timeline);

        Assert.True(applied.Applied);
        Assert.Equal(SynchronizationState.LinearDrift, applied.State);
        Assert.NotNull(applied.Summary);
        Assert.True(applied.Summary!.AnyChange);
        Assert.NotSame(timeline, applied.Document);
        var originalEntries = timeline.Entries;
        var transformed = applied.Document.Entries;
        Assert.Equal(originalEntries.Count, transformed.Count);
        var firstShift = Math.Abs(transformed[0].StartMs - originalEntries[0].StartMs);
        var lastShift = Math.Abs(transformed[^1].StartMs - originalEntries[^1].StartMs);
        Assert.True(lastShift > firstShift, $"expected progressive drift shift, first={firstShift} last={lastShift}");
        // Original document is never mutated.
        Assert.Equal(120_000 - 120, timeline.Entries[0].StartMs);
    }

    [Fact]
    public async Task LinearDrift_NotApplied_WhenDriftCorrectionDisabled()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts();
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < starts.Length; i++)
        {
            var local = (long)Math.Round(starts[i] * 0.999, MidpointRounding.AwayFromZero);
            cues.Add(new SubtitleCue(i + 1, local, local + SyntheticFilterAndSubs.CueDurationMs, SyntheticFilterAndSubs.LabelFor(i)));
        }

        var analyzeSettings = new SynchronizationSettings { EnableDriftCorrection = true };
        var (service, store) = Build(analyzeSettings, cues);
        var key = DefaultKey();
        var analyzed = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);
        Assert.Equal(SynchronizationState.LinearDrift, analyzed.Status);
        await service.ApproveAsync(key);

        store.Settings = new SynchronizationSettings
        {
            EnableDriftCorrection = false,
            ReportOnly = false,
            AutoApplyHighConfidence = true
        }.Clamp();
        var applyService = new FilterSynchronizationService(store, store.Settings);

        var applied = applyService.ApplyForPlayback(Context(), timeline);

        Assert.False(applied.Applied);
        Assert.Same(timeline, applied.Document);
        Assert.Contains("drift correction disabled", applied.Note);
    }

    [Fact]
    public void LinearDrift_ScaleExceedsMaxAutomaticScaleDelta_NotApplied()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var key = DefaultKey();
        var settings = new SynchronizationSettings
        {
            EnableDriftCorrection = true,
            ReportOnly = false,
            AutoApplyHighConfidence = true,
            MaxAutomaticScaleDelta = 0.01
        };
        var store = new MemoryStore { Settings = settings.Clamp() };
        var service = new FilterSynchronizationService(store, settings.Clamp());
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.LinearDrift,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = 0,
            ScaleFactor = 1.05,
            Confidence = 0.99,
            MatchedAnchors = 23,
            TotalAnchors = 23,
            TemporalCoverage = 0.9,
            RequiresReview = false,
            ApprovedForEnforcement = true,
            LocalRuntimeMs = SyntheticFilterAndSubs.RuntimeMs,
            AlgorithmVersion = settings.AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion,
            AnalyzedAtUtc = DateTimeOffset.UtcNow
        });

        var applied = service.ApplyForPlayback(Context(), timeline);

        Assert.False(applied.Applied);
        Assert.Same(timeline, applied.Document);
        Assert.Contains("scale factor exceeds limit", applied.Note);
    }

    [Fact]
    public async Task PossibleDifferentEdition_StatusNeverIncludedInAutomaticApplySet()
    {
        var left = new long[] { 600_000, 1_200_000, 1_800_000, 2_400_000, 3_000_000 };
        var right = new long[] { 4_200_000, 4_800_000, 5_400_000, 6_000_000, 6_600_000 };
        var pairs = new List<(long ReferenceMs, long OffsetMs)>();
        foreach (var r in left) pairs.Add((r, 2400));
        foreach (var r in right) pairs.Add((r, 47_800));
        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(pairs);
        RegisterFilter(timeline);
        var settings = new SynchronizationSettings { ReportOnly = false, AutoApplyHighConfidence = true, EnableDriftCorrection = true };
        var (service, _) = Build(settings, cues);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId, revisionId: timeline.RevisionId);
        await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);
        await service.ApproveAsync(key);

        var applied = service.ApplyForPlayback(Context(), timeline);

        Assert.False(applied.Applied);
        Assert.NotEqual(SynchronizationState.PossibleDifferentEdition, applied.State);
        Assert.Contains("not applicable", applied.Note);
    }
}
