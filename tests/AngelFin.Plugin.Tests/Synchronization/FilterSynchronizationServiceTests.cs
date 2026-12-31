using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class FilterSynchronizationServiceTests
{
    private static readonly Guid ItemId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private sealed class InMemorySynchronizationStore : ISynchronizationStore
    {
        public SynchronizationSettings Settings { get; set; } = new();
        private readonly Dictionary<SynchronizationKey, SynchronizationResult> _results = new();
        private readonly Dictionary<SynchronizationKey, ManualTimingAdjustment> _manual = new();

        public void SetResult(SynchronizationResult result)
        {
            var key = new SynchronizationKey(
                Guid.Parse(result.MediaItemId),
                result.MediaSourceId,
                result.EpisodeKey,
                result.FilterId,
                result.RevisionId);
            _results[key] = result;
        }

        public void SetManual(ManualTimingAdjustment manual)
        {
            var key = new SynchronizationKey(
                Guid.Parse(manual.MediaItemId),
                manual.MediaSourceId,
                manual.EpisodeKey,
                manual.FilterId,
                manual.RevisionId);
            _manual[key] = manual;
        }

        public SynchronizationResult? GetResult(SynchronizationKey key) =>
            _results.TryGetValue(key, out var value) ? value : null;

        public void SaveResult(SynchronizationResult result) => SetResult(result);

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) =>
            _manual.TryGetValue(key, out var value) ? value : null;

        public void SaveManual(ManualTimingAdjustment manual) => SetManual(manual);

        public bool RemoveManual(SynchronizationKey key) => _manual.Remove(key);

        public bool Invalidate(SynchronizationKey key) => _results.Remove(key);

        public IReadOnlyList<SynchronizationResult> LoadResults() => _results.Values.ToList();

        public IReadOnlyList<ManualTimingAdjustment> LoadManual() => _manual.Values.ToList();

        public SynchronizationSettings LoadSettings() => Settings;

        public void SaveSettings(SynchronizationSettings settings) => Settings = settings;
    }

    private const long Runtime = 7_200_000;

    private static FilterDocument Doc(params FilterEntry[] entries) => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_sync",
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = 12345, Title = "Sync Service Test", Year = 2026 },
        Edition = new EditionInfo { Name = "theatrical", RuntimeMs = Runtime },
        Entries = entries.ToList()
    };

    private static FilterEntry Entry(long start, long end) => new()
    {
        StartMs = start,
        EndMs = end,
        RecommendedAction = "skip",
        Category = "sexNudity",
        Subcategory = "nudity",
        Severity = 4,
        Label = "scene"
    };

    private static SyncContext Context(long? runtime = Runtime) =>
        new(ItemId, string.Empty, string.Empty, runtime);

    private static SynchronizationKey Key(SyncContext ctx, FilterDocument doc) =>
        SynchronizationKey.For(ctx, doc);

    private static SynchronizationResult AutoResult(
        SynchronizationKey key,
        SynchronizationState status = SynchronizationState.ConstantOffset,
        long offset = 1500,
        double scale = 1.0,
        double confidence = 0.95,
        bool requiresReview = false,
        long? localRuntimeMs = null,
        int algorithmVersion = 1,
        int settingsVersion = 1,
        string method = nameof(SynchronizationMethod.SubtitleAnchors)) => new()
    {
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId,
        EpisodeKey = key.EpisodeKey,
        FilterId = key.FilterId,
        RevisionId = key.RevisionId,
        Status = status,
        Method = Enum.Parse<SynchronizationMethod>(method),
        OffsetMs = offset,
        ScaleFactor = scale,
        Confidence = confidence,
        MatchedAnchors = 47,
        TotalAnchors = 49,
        MedianResidualMs = 84,
        P95ResidualMs = 140,
        TemporalCoverage = 0.9,
        RequiresReview = requiresReview,
        LocalRuntimeMs = localRuntimeMs,
        AlgorithmVersion = algorithmVersion,
        SettingsVersion = settingsVersion,
        AnalyzedAtUtc = DateTimeOffset.UtcNow
    };

    private static SynchronizationSettings AutoApplySettings() => new()
    {
        Enabled = true,
        ReportOnly = false,
        AutoApplyHighConfidence = true,
        EnableDriftCorrection = false,
        MinConfidence = 0.80,
        MaxAutomaticOffsetMs = 30_000,
        MaxAutomaticScaleDelta = 0.01
    };

    [Fact]
    public void ManualOffset_TakesPrecedenceOverAutomaticResult()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, offset: 1000));
        store.SetManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 2400,
            LocalRuntimeMs = Runtime
        });
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.True(application.Applied);
        Assert.Equal(SynchronizationState.ManualOverride, application.State);
        Assert.Equal(SynchronizationMethod.Manual, application.Method);
        Assert.Equal(2400, application.OffsetMs);
        Assert.Equal(1.0, application.ScaleFactor);
        var entry = Assert.Single(application.Document.Entries);
        Assert.Equal(62_400, entry.StartMs);
        Assert.Equal(63_400, entry.EndMs);
        Assert.Equal(60_000, doc.Entries[0].StartMs);
    }

    [Fact]
    public void EnabledFalse_ReturnsIdentity()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        store.Settings.Enabled = false;
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal(SynchronizationState.NotAnalyzed, application.State);
        Assert.Equal("synchronization disabled", application.Note);
    }

    [Fact]
    public void PerRecordDisable_ReturnsIdentity()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 2000,
            Disabled = true
        });
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal("synchronization disabled for this record", application.Note);
    }

    [Theory]
    [InlineData(7202000)] // +2000 ms
    [InlineData(7198000)] // -2000 ms
    public void ManualStaleRuntime_IsNotApplied_AndRequiresReview(long contextRuntime)
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context(contextRuntime);
        var key = Key(ctx, doc);
        store.SetManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 2400,
            LocalRuntimeMs = 7_200_000
        });
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal(SynchronizationState.ManualOverride, application.State);
        Assert.True(application.RequiresReview);
        Assert.Contains("re-confirmation", application.Note);
    }

    [Fact]
    public void ManualRuntimeChange_WithinTolerance_IsApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context(7_201_400);
        var key = Key(ctx, doc);
        store.SetManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 100,
            LocalRuntimeMs = 7_200_000
        });
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.True(application.Applied);
        Assert.Equal(SynchronizationState.ManualOverride, application.State);
        Assert.False(application.RequiresReview);
    }

    [Fact]
    public void ReportOnlySettings_BlockAutomaticApplication()
    {
        var store = new InMemorySynchronizationStore
        {
            Settings = new SynchronizationSettings
            {
                ReportOnly = true,
                AutoApplyHighConfidence = false
            }.Clamp()
        };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, offset: 1500));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal("report-only: automatic correction 1500 ms not applied", application.Note);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void AutomaticApplication_RequiresBothReportOnlyFalseAndAutoApplyHighConfidenceTrue(
        bool reportOnly, bool autoApply)
    {
        var settings = AutoApplySettings();
        settings.ReportOnly = reportOnly;
        settings.AutoApplyHighConfidence = autoApply;
        var store = new InMemorySynchronizationStore { Settings = settings };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, offset: 1500));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.StartsWith("report-only: automatic correction 1500 ms not applied", application.Note);
    }

    [Fact]
    public void AutomaticResult_Applies_WhenOptedIn_AndAllGatesPass()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, offset: 1500, confidence: 0.95));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.True(application.Applied);
        Assert.Equal(SynchronizationState.ConstantOffset, application.State);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, application.Method);
        Assert.Equal(1500, application.OffsetMs);
        var entry = Assert.Single(application.Document.Entries);
        Assert.Equal(61_500, entry.StartMs);
        Assert.Equal(62_500, entry.EndMs);
        Assert.Equal(60_000, doc.Entries[0].StartMs);
    }

    [Fact]
    public void AutomaticResult_RequiresReview_IsAdvisory_StillApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, requiresReview: true));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.True(application.Applied);
        Assert.Equal(SynchronizationState.ConstantOffset, application.State);
        var entry = Assert.Single(application.Document.Entries);
        Assert.Equal(61_500, entry.StartMs);
    }

    [Fact]
    public void AutomaticResult_LowConfidence_IsNotApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, confidence: 0.79));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Contains("confidence", application.Note);
    }

    [Fact]
    public void AutomaticResult_OffsetOverLimit_IsNotApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, offset: 40_000));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Contains("offset", application.Note);
    }

    [Fact]
    public void AutomaticResult_ScaleDeltaOverLimit_IsNotApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        store.Settings.EnableDriftCorrection = true;
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, scale: 1.02, offset: 0));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Contains("scale", application.Note);
    }

    [Fact]
    public void AutomaticResult_DriftCorrectionDisabled_BlocksScaledResult()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        store.Settings.EnableDriftCorrection = false;
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, scale: 1.005, offset: 0));
        var service = new FilterSynchronizationService(store);

        var blocked = service.ApplyForPlayback(ctx, doc);
        Assert.False(blocked.Applied);
        Assert.Contains("drift", blocked.Note);

        store.Settings.EnableDriftCorrection = true;
        var applied = service.ApplyForPlayback(ctx, doc);
        Assert.True(applied.Applied);
        var entry = Assert.Single(applied.Document.Entries);
        Assert.Equal((long)Math.Round(60_000 * 1.005, MidpointRounding.AwayFromZero), entry.StartMs);
    }

    [Theory]
    [InlineData(SynchronizationState.Analyzing)]
    [InlineData(SynchronizationState.PossibleDifferentEdition)]
    [InlineData(SynchronizationState.InsufficientEvidence)]
    [InlineData(SynchronizationState.LowConfidence)]
    [InlineData(SynchronizationState.ManualOverride)]
    [InlineData(SynchronizationState.Failed)]
    [InlineData(SynchronizationState.NotAnalyzed)]
    public void AutomaticResult_NonApplicableStatus_IsNotApplied(SynchronizationState status)
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, status: status));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Contains("status", application.Note);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void AutomaticResult_StaleAlgorithmOrSettingsVersion_IsNotApplied(int algorithmVersion, int settingsVersion)
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(
            key, algorithmVersion: algorithmVersion, settingsVersion: settingsVersion));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal("stale algorithm version", application.Note);
    }

    [Fact]
    public void AutomaticResult_AlreadyAligned_NotAppliedButStatePreserved()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, status: SynchronizationState.AlreadyAligned, offset: 0));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Same(doc, application.Document);
        Assert.Equal(SynchronizationState.AlreadyAligned, application.State);
    }

    [Fact]
    public void AutomaticResult_StaleLocalRuntime_IsNotApplied()
    {
        var store = new InMemorySynchronizationStore { Settings = AutoApplySettings() };
        var doc = Doc(Entry(60_000, 61_000));
        var ctx = Context(7_202_000);
        var key = Key(ctx, doc);
        store.SetResult(AutoResult(key, localRuntimeMs: 7_200_000));
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.False(application.Applied);
        Assert.Equal("cached result is stale", application.Note);
    }

    [Fact]
    public void ManualTransform_ExcessiveClipping_SetsRequiresReview_StillApplied()
    {
        var store = new InMemorySynchronizationStore();
        var doc = Doc(
            Entry(100, 200),
            Entry(200, 300),
            Entry(60_000, 61_000));
        var ctx = Context();
        var key = Key(ctx, doc);
        store.SetManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = -150
        });
        var service = new FilterSynchronizationService(store);

        var application = service.ApplyForPlayback(ctx, doc);

        Assert.True(application.Applied);
        Assert.True(application.RequiresReview);
        Assert.Equal(SynchronizationState.ManualOverride, application.State);
        Assert.NotNull(application.Summary);
        Assert.True(application.Summary!.ExcessiveClipping);
    }

    [Fact]
    public void CorruptJsonStore_NeverThrows_AndDegradesToIdentity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-corrupt", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var doc = Doc(Entry(60_000, 61_000));
            var ctx = Context();
            var key = Key(ctx, doc);
            Directory.CreateDirectory(Path.Combine(dir, "results"));
            Directory.CreateDirectory(Path.Combine(dir, "manual"));
            File.WriteAllText(Path.Combine(dir, "results", key.ToStorageKey() + ".json"), "{{ broken");
            File.WriteAllText(Path.Combine(dir, "manual", key.ToStorageKey() + ".json"), "{{ broken");
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{{ broken");

            var warnings = new List<string>();
            var store = new JsonSynchronizationStore(dir, warnings.Add);
            var service = new FilterSynchronizationService(store, warn: warnings.Add);

            var application = service.ApplyForPlayback(ctx, doc);

            Assert.False(application.Applied);
            Assert.Same(doc, application.Document);
            Assert.Null(service.GetResult(key));
            Assert.Null(service.GetManual(key));
            Assert.Empty(service.ListResults());
            Assert.Empty(service.ListManual());
            Assert.True(service.Settings.Enabled);
            Assert.NotEmpty(warnings);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SetManualOffset_PreservesCreatedAtUtc_OnUpdate()
    {
        var store = new InMemorySynchronizationStore();
        var service = new FilterSynchronizationService(store);
        var key = new SynchronizationKey(ItemId, "ms-1", string.Empty, "flt_sync", "rev-1");

        var created = service.SetManualOffset(key, 1000, 7_200_000, "file-a");
        var updated = service.SetManualOffset(key, 2000, null, string.Empty);

        Assert.Equal(created.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.Equal(2000, updated.OffsetMs);
        Assert.Equal(7_200_000, updated.LocalRuntimeMs);
        Assert.Equal("file-a", updated.FileIdentity);
        Assert.True(updated.UpdatedAtUtc >= created.UpdatedAtUtc);

        Assert.True(service.ResetManualOffset(key));
        Assert.False(service.ResetManualOffset(key));
        Assert.Null(service.GetManual(key));
    }

    [Fact]
    public void SetDisabled_CreatesRecordIfAbsent_AndPreservesOffset()
    {
        var store = new InMemorySynchronizationStore();
        var service = new FilterSynchronizationService(store);
        var key = new SynchronizationKey(ItemId, "ms-1", string.Empty, "flt_sync", null);

        var disabled = service.SetDisabled(key, true, 7_200_000, "file-a");
        Assert.True(disabled.Disabled);
        Assert.Equal(0, disabled.OffsetMs);
        Assert.NotNull(service.GetManual(key));

        service.SetManualOffset(key, 500, null, string.Empty);
        var reEnabled = service.SetDisabled(key, false, null, string.Empty);
        Assert.False(reEnabled.Disabled);
        Assert.Equal(500, reEnabled.OffsetMs);
    }
}
