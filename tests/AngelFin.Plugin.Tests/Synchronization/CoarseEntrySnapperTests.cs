using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class CoarseEntrySnapperTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private const long Runtime = 8_661_000;

    private readonly string _dir;

    public CoarseEntrySnapperTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-w8-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static FilterDocument Timeline(IEnumerable<FilterEntry> entries, long runtime = Runtime) => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_w8_test",
        RevisionId = "rev-w8-1",
        Work = new WorkInfo { TmdbId = 12345, Title = "W8 Test", Year = 2026, MediaType = "movie" },
        Edition = new EditionInfo { Name = "Streaming cut", RuntimeMs = runtime },
        Entries = entries.ToList()
    };

    private static FilterEntry Language(long start, long end, string label, int index = 0) => new()
    {
        StartMs = start,
        EndMs = end,
        RecommendedAction = "mute",
        Category = "language",
        Subcategory = "general-profanity",
        Severity = 4,
        Label = label,
        Provenance = new ProvenanceInfo { Source = "imported", Reviewed = false }
    };

    private static FilterEntry Skip(long start, long end) => new()
    {
        StartMs = start,
        EndMs = end,
        RecommendedAction = "skip",
        Category = "violence",
        Subcategory = "violence",
        Severity = 3,
        Label = "scene",
        Provenance = new ProvenanceInfo { Source = "imported", Reviewed = false }
    };

    private static SynchronizationSettings Settings() => new SynchronizationSettings().Clamp();

    // ---- DetectCoarseGrid ----

    [Fact]
    public void DetectCoarseGrid_True_WhenAtLeast60PercentOn6sGrid()
    {
        var entries = new List<FilterEntry>();
        for (var i = 0; i < 10; i++)
        {
            entries.Add(Language(6000 * i, 6000 * i + 1000, "G*d"));
        }

        Assert.True(CoarseEntrySnapper.DetectCoarseGrid(Timeline(entries)));
    }

    [Fact]
    public void DetectCoarseGrid_False_WhenUnder60PercentOrFewerThan10Entries()
    {
        var half = new List<FilterEntry>
        {
            Language(6000, 7000, "G*d"),
            Language(12000, 13000, "G*d"),
            Language(12001, 13001, "G*d"),
            Language(24000, 25000, "G*d")
        };
        Assert.False(CoarseEntrySnapper.DetectCoarseGrid(Timeline(half)));

        var nine = Enumerable.Range(0, 9)
            .Select(i => Language(6000 * i, 6000 * i + 1000, "G*d"))
            .ToList();
        Assert.False(CoarseEntrySnapper.DetectCoarseGrid(Timeline(nine)));
    }

    [Fact]
    public void DetectCoarseGrid_False_ForWordlistDraftOffsets()
    {
        var entries = new List<FilterEntry>();
        for (var i = 0; i < 23; i++)
        {
            var start = 120_000 + i * 305_454L;
            entries.Add(new FilterEntry
            {
                StartMs = start - 120,
                EndMs = start + 1_620,
                RecommendedAction = "mute",
                Category = "language",
                Subcategory = "profanity",
                Severity = 4,
                Label = "the signal comes from the northern tower",
                Provenance = new ProvenanceInfo { Source = "wordlist" }
            });
        }

        Assert.False(CoarseEntrySnapper.DetectCoarseGrid(Timeline(entries)));
    }

    // ---- Snap selection ----

    [Fact]
    public void Snap_MaskedTerm_PicksNearestCue_WithPadAndRuntimeClamp()
    {
        var timeline = Timeline(new[] { Language(48_000, 49_000, "*ssh*l*") });
        var cues = new List<SubtitleCue>
        {
            new(1, 47_625, 51_832, "what an asshole")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(0, adjustment.EntryIndex);
        Assert.Equal(48_000, adjustment.OriginalStartMs);
        Assert.Equal(47_625 - 120, adjustment.StartMs);
        Assert.Equal(51_832 + 120, adjustment.EndMs);
        Assert.Equal(1, snap.SnappedEntries);
        Assert.Equal(1, snap.LanguageEntries);
        Assert.Equal(1.0, snap.SnapRatio);
    }

    [Fact]
    public void Snap_MultipleCues_SelectsNearestToEntryPlusGlobalOffset()
    {
        var timeline = Timeline(new[] { Language(300_000, 301_000, "Sh*t") });
        var cues = new List<SubtitleCue>
        {
            new(1, 300_500, 302_000, "well shit"),
            new(2, 302_000, 303_500, "well shit again")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(302_000 - 120, adjustment.StartMs);
        Assert.Equal(303_500 + 120, adjustment.EndMs);
    }

    [Fact]
    public void Snap_NoCandidateCue_LeavesEntryForGlobalOffset()
    {
        var timeline = Timeline(new[] { Language(300_000, 301_000, "G*d") });
        var cues = new List<SubtitleCue>
        {
            new(1, 500_000, 501_500, "a completely unrelated line")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        Assert.Empty(snap.Adjustments);
        Assert.Equal(1, snap.LanguageEntries);
        Assert.Equal(0, snap.SnapRatio);
    }

    [Fact]
    public void Snap_EquidistantTie_IsAmbiguous_AndLeavesEntry()
    {
        var timeline = Timeline(new[] { Language(300_000, 301_000, "G*d") });
        // Target = 301958; both cues are 1000 ms away on opposite sides.
        var cues = new List<SubtitleCue>
        {
            new(1, 300_958, 302_000, "oh god"),
            new(2, 302_958, 304_000, "oh god")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        Assert.Empty(snap.Adjustments);
    }

    [Fact]
    public void Snap_OneCuePerEntry_NearestEntryWinsSharedCue()
    {
        var timeline = Timeline(new[]
        {
            Language(300_000, 301_000, "F*ck"),
            Language(304_000, 305_000, "F*ck")
        });
        var cues = new List<SubtitleCue>
        {
            new(1, 301_000, 302_000, "well fuck")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(0, adjustment.EntryIndex);
        Assert.Equal(2, snap.LanguageEntries);
    }

    [Fact]
    public void Snap_ChronologyConflict_DropsLaterSnapOutOfOrder()
    {
        var timeline = Timeline(new[]
        {
            Language(600_000, 601_000, "F*ck"),
            Language(604_000, 605_000, "Sh*t")
        });
        var cues = new List<SubtitleCue>
        {
            // Entry 0 target 601958 -> f*ck cue at 605000 is the only match.
            new(1, 605_000, 606_500, "well fuck"),
            // Entry 1 target 605958 -> sh*t cue at 603000 is within the window
            // but earlier than entry 0's snapped cue.
            new(2, 603_000, 604_000, "well shit")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(0, adjustment.EntryIndex);
    }

    [Fact]
    public void Snap_FullTextLabel_MatchesContainedCueLine()
    {
        var timeline = Timeline(new[] { Language(300_000, 301_000, "we should leave now") });
        var cues = new List<SubtitleCue>
        {
            new(1, 301_000, 303_000, "okay we should leave now and run")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(301_000 - 120, adjustment.StartMs);
    }

    [Fact]
    public void Snap_GenericLabel_IsIgnored()
    {
        var timeline = Timeline(new[] { Language(300_000, 301_000, "profanity") });
        var cues = new List<SubtitleCue>
        {
            new(1, 301_000, 302_000, "profanity everywhere")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 1_958, cues, Runtime, Settings());

        Assert.Empty(snap.Adjustments);
        Assert.Equal(1, snap.LanguageEntries);
    }

    [Fact]
    public void Snap_StartClampAndDegenerateDrop()
    {
        var nearStart = Timeline(new[] { Language(6_000, 7_000, "G*d") });
        var startCues = new List<SubtitleCue>
        {
            new(1, 50, 1_000, "oh god")
        };
        var snapped = CoarseEntrySnapper.Snap(nearStart, 0, startCues, Runtime, Settings());
        var adjustment = Assert.Single(snapped.Adjustments);
        Assert.Equal(0, adjustment.StartMs);
        Assert.Equal(1_120, adjustment.EndMs);

        var degenerate = Timeline(new[] { Language(6_000, 7_000, "G*d") });
        var zeroWidth = new List<SubtitleCue>
        {
            new(1, 6_000, 6_000, "oh god")
        };
        var settings = Settings();
        settings.CoarseSnapPadMs = 0;
        var dropped = CoarseEntrySnapper.Snap(degenerate, 0, zeroWidth, Runtime, settings);
        Assert.Empty(dropped.Adjustments);
    }

    [Fact]
    public void Snap_RuntimeClamp_ClampsEndToRuntime()
    {
        var timeline = Timeline(new[] { Language(Runtime - 600, Runtime - 500, "G*d") });
        var cues = new List<SubtitleCue>
        {
            new(1, Runtime - 500, Runtime - 100, "oh god")
        };

        var snap = CoarseEntrySnapper.Snap(timeline, 0, cues, Runtime, Settings());

        var adjustment = Assert.Single(snap.Adjustments);
        Assert.Equal(Runtime, adjustment.EndMs);
        Assert.Equal(Runtime - 500 - 120, adjustment.StartMs);
    }

    [Fact]
    public void Snap_SnapsAtMost500Entries()
    {
        var entries = new List<FilterEntry>();
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < 520; i++)
        {
            var start = 6_000L * (i + 1);
            entries.Add(Language(start, start + 1_000, "F*ck"));
            cues.Add(new SubtitleCue(i + 1, start + 100, start + 1_500, "well fuck"));
        }

        var timeline = Timeline(entries, runtime: 4_000_000);
        var snap = CoarseEntrySnapper.Snap(timeline, 0, cues, 4_000_000, Settings());

        Assert.Equal(500, snap.Adjustments.Count);
        Assert.Equal(500, snap.SnappedEntries);
        Assert.Equal(520, snap.LanguageEntries);
    }

    // ---- TimelineTransformer adjustments ----

    [Fact]
    public void Transformer_AdjustmentOverridesGlobalOffset_WithIndexGuard()
    {
        var doc = Timeline(new[]
        {
            Language(48_000, 49_000, "*ssh*l*"),
            Skip(60_000, 61_000)
        });
        var adjustments = new List<EntryAdjustment>
        {
            new() { EntryIndex = 0, OriginalStartMs = 48_000, StartMs = 47_625, EndMs = 51_832 },
            new() { EntryIndex = 1, OriginalStartMs = 999, StartMs = 1, EndMs = 2 }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 1_958, Runtime, 0.10, adjustments);

        Assert.False(result.Rejected);
        Assert.True(result.Summary.AnyChange);
        var adjusted = result.Document.Entries[0];
        Assert.Equal(47_625, adjusted.StartMs);
        Assert.Equal(51_832, adjusted.EndMs);
        // Index 1 guard mismatch (999 != 60_000) -> global offset still applies.
        var guarded = result.Document.Entries[1];
        Assert.Equal(61_958, guarded.StartMs);
        Assert.Equal(62_958, guarded.EndMs);
        // Input never mutated.
        Assert.Equal(48_000, doc.Entries[0].StartMs);
        Assert.Equal(60_000, doc.Entries[1].StartMs);
    }

    [Fact]
    public void Transformer_AdjustmentIsAppliedOnIdentityOffset_AndClamped()
    {
        var doc = Timeline(new[] { Language(48_000, 49_000, "G*d") });
        var adjustments = new List<EntryAdjustment>
        {
            new() { EntryIndex = 0, OriginalStartMs = 48_000, StartMs = -50, EndMs = Runtime + 500 }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 0, Runtime, 0.10, adjustments);

        Assert.True(result.Summary.AnyChange);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(Runtime, entry.EndMs);
        Assert.Equal(1, result.Summary.ClampedStarts);
        Assert.Equal(1, result.Summary.ClampedEnds);
    }

    [Fact]
    public void Transformer_AdjustmentDropped_WhenStartsAfterRuntimeOrDegenerate()
    {
        var doc = Timeline(new[]
        {
            Language(48_000, 49_000, "G*d"),
            Language(60_000, 61_000, "G*d"),
            Skip(72_000, 73_000)
        });
        var adjustments = new List<EntryAdjustment>
        {
            new() { EntryIndex = 0, OriginalStartMs = 48_000, StartMs = Runtime + 10, EndMs = Runtime + 100 },
            new() { EntryIndex = 1, OriginalStartMs = 60_000, StartMs = 50_000, EndMs = 50_000 }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 1_000, Runtime, 0.10, adjustments);

        var kept = Assert.Single(result.Document.Entries);
        Assert.Equal(73_000, kept.StartMs);
        Assert.Equal(1, result.Summary.DroppedAfterEnd);
        Assert.Equal(1, result.Summary.DroppedDegenerate);
    }

    // ---- Analyzer integration ----

    private static FilterDocument CoarseAnalyzerTimeline(int extraGenericEntries)
    {
        var entries = new List<FilterEntry>();
        for (var i = 0; i < 14; i++)
        {
            var start = 120_000L + i * 600_000L;
            entries.Add(Language(start, start + 1_000, "F*ck"));
        }

        for (var i = 0; i < extraGenericEntries; i++)
        {
            var start = 60_000L + i * 120_000L;
            entries.Add(Language(start, start + 1_000, "profanity"));
        }

        return Timeline(entries);
    }

    private static List<SubtitleCue> CoarseCues(FilterDocument timeline, long offsetMs = 1_958)
    {
        var cues = new List<SubtitleCue>();
        var index = 1;
        foreach (var entry in timeline.Entries)
        {
            if (!string.Equals(entry.Label, "F*ck", StringComparison.Ordinal))
            {
                continue;
            }

            var start = entry.StartMs + offsetMs;
            cues.Add(new SubtitleCue(index, start, start + 1_500, "well fuck indeed"));
            index++;
        }

        return cues;
    }

    private static SynchronizationAnalysisRequest Request(FilterDocument timeline, List<SubtitleCue> cues) =>
        new(
            new SynchronizationKey(ItemId, string.Empty, string.Empty, timeline.FilterId, timeline.RevisionId),
            timeline,
            cues,
            timeline.Edition!.RuntimeMs,
            SubtitleKey: "embedded:9:test",
            FileIdentity: "file-id");

    [Fact]
    public void Analyzer_CoarseTimeline_EmitsAdjustmentsAndDiagnostics_FlaggingLowCoverage()
    {
        var timeline = CoarseAnalyzerTimeline(extraGenericEntries: 50);
        var cues = CoarseCues(timeline);
        var analyzer = new SynchronizationAnalyzer(() => DateTimeOffset.UtcNow);

        var outcome = analyzer.Analyze(Request(timeline, cues), Settings());

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(1_958, outcome.Result.OffsetMs);
        Assert.NotNull(outcome.Result.EntryAdjustments);
        Assert.Equal(14, outcome.Result.EntryAdjustments!.Count);
        Assert.Contains("\"coarseSnap\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"snappedEntries\":14", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"languageEntries\":64", outcome.Result.DiagnosticsJson);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Contains("coarse snap covered only 14 of 64 language entries", outcome.Result.ReviewReason);
    }

    [Fact]
    public void Analyzer_CoarseTimeline_HighCoverage_DoesNotFlagCoarseReviewReason()
    {
        var timeline = CoarseAnalyzerTimeline(extraGenericEntries: 0);
        var cues = CoarseCues(timeline);
        var analyzer = new SynchronizationAnalyzer(() => DateTimeOffset.UtcNow);

        var outcome = analyzer.Analyze(Request(timeline, cues), Settings());

        Assert.Equal(14, outcome.Result.EntryAdjustments!.Count);
        Assert.DoesNotContain("coarse snap covered only", outcome.Result.ReviewReason ?? string.Empty);
    }

    [Fact]
    public void Analyzer_DisableCoarseSnap_LeavesAdjustmentsNull()
    {
        var timeline = CoarseAnalyzerTimeline(extraGenericEntries: 0);
        var cues = CoarseCues(timeline);
        var settings = Settings();
        settings.EnableCoarseEntrySnap = false;
        var analyzer = new SynchronizationAnalyzer(() => DateTimeOffset.UtcNow);

        var outcome = analyzer.Analyze(Request(timeline, cues), settings);

        Assert.Null(outcome.Result.EntryAdjustments);
        Assert.DoesNotContain("\"coarseSnap\"", outcome.Result.DiagnosticsJson ?? string.Empty);
    }

    // ---- ApplyCore integration ----

    private sealed class InMemoryStore : ISynchronizationStore
    {
        public SynchronizationSettings Settings { get; set; } = new SynchronizationSettings().Clamp();
        private readonly Dictionary<SynchronizationKey, SynchronizationResult> _results = new();
        private readonly Dictionary<SynchronizationKey, ManualTimingAdjustment> _manual = new();

        public void Put(SynchronizationResult result) =>
            _results[new SynchronizationKey(
                Guid.Parse(result.MediaItemId),
                result.MediaSourceId,
                result.EpisodeKey,
                result.FilterId,
                result.RevisionId)] = result;

        public void PutManual(ManualTimingAdjustment manual) =>
            _manual[new SynchronizationKey(
                Guid.Parse(manual.MediaItemId),
                manual.MediaSourceId,
                manual.EpisodeKey,
                manual.FilterId,
                manual.RevisionId)] = manual;

        public SynchronizationResult? GetResult(SynchronizationKey key) =>
            _results.TryGetValue(key, out var result) ? result : null;

        public void SaveResult(SynchronizationResult result) =>
            _results[new SynchronizationKey(
                Guid.Parse(result.MediaItemId),
                result.MediaSourceId,
                result.EpisodeKey,
                result.FilterId,
                result.RevisionId)] = result;

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) =>
            _manual.TryGetValue(key, out var manual) ? manual : null;

        public void SaveManual(ManualTimingAdjustment manual) =>
            _manual[new SynchronizationKey(
                Guid.Parse(manual.MediaItemId),
                manual.MediaSourceId,
                manual.EpisodeKey,
                manual.FilterId,
                manual.RevisionId)] = manual;

        public bool RemoveManual(SynchronizationKey key) => _manual.Remove(key);

        public bool Invalidate(SynchronizationKey key) => _results.Remove(key);

        public IReadOnlyList<SynchronizationResult> LoadResults() => _results.Values.ToList();

        public IReadOnlyList<ManualTimingAdjustment> LoadManual() => _manual.Values.ToList();

        public SynchronizationSettings LoadSettings() => Settings;

        public void SaveSettings(SynchronizationSettings settings) => Settings = settings;
    }

    private static SynchronizationResult StoredAutoResult(FilterDocument doc, List<EntryAdjustment>? adjustments) => new()
    {
        MediaItemId = ItemId.ToString("D"),
        MediaSourceId = string.Empty,
        EpisodeKey = string.Empty,
        FilterId = doc.FilterId,
        RevisionId = doc.RevisionId,
        Status = SynchronizationState.ConstantOffset,
        Method = SynchronizationMethod.SubtitleAnchors,
        OffsetMs = 1_958,
        ScaleFactor = 1.0,
        Confidence = 0.95,
        MatchedAnchors = 14,
        TotalAnchors = 14,
        MedianResidualMs = 0,
        P95ResidualMs = 0,
        TemporalCoverage = 0.9,
        RequiresReview = false,
        LocalRuntimeMs = Runtime,
        AlgorithmVersion = 1,
        SettingsVersion = 1,
        AnalyzedAtUtc = DateTimeOffset.UtcNow,
        EntryAdjustments = adjustments
    };

    [Fact]
    public void ApplyCore_AutomaticResult_AppliesAdjustmentsAndReportsCount()
    {
        var doc = Timeline(new[]
        {
            Language(48_000, 49_000, "*ssh*l*"),
            Skip(600_000, 601_000)
        });
        var store = new InMemoryStore();
        store.Put(StoredAutoResult(doc, new List<EntryAdjustment>
        {
            new() { EntryIndex = 0, OriginalStartMs = 48_000, StartMs = 47_505, EndMs = 51_952 }
        }));
        var service = new FilterSynchronizationService(store);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, Runtime);

        var applied = service.ApplyForPlayback(context, doc);

        Assert.True(applied.Applied);
        Assert.Equal(1, applied.AdjustmentCount);
        Assert.Equal(47_505, applied.Document.Entries[0].StartMs);
        Assert.Equal(51_952, applied.Document.Entries[0].EndMs);
        // Non-adjusted entry still gets the global constant offset.
        Assert.Equal(601_958, applied.Document.Entries[1].StartMs);
        Assert.Equal(602_958, applied.Document.Entries[1].EndMs);
    }

    [Fact]
    public void ApplyCore_ManualOffset_WinsAndIgnoresAdjustments()
    {
        var doc = Timeline(new[] { Language(48_000, 49_000, "*ssh*l*") });
        var store = new InMemoryStore();
        store.Put(StoredAutoResult(doc, new List<EntryAdjustment>
        {
            new() { EntryIndex = 0, OriginalStartMs = 48_000, StartMs = 47_505, EndMs = 51_952 }
        }));
        store.PutManual(new ManualTimingAdjustment
        {
            MediaItemId = ItemId.ToString("D"),
            MediaSourceId = string.Empty,
            EpisodeKey = string.Empty,
            FilterId = doc.FilterId,
            RevisionId = doc.RevisionId,
            OffsetMs = 1_000,
            LocalRuntimeMs = Runtime,
            FileIdentity = "file-id",
            Disabled = false,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        var service = new FilterSynchronizationService(store);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, Runtime);

        var applied = service.ApplyForPlayback(context, doc);

        Assert.True(applied.Applied);
        Assert.Equal(SynchronizationState.ManualOverride, applied.State);
        Assert.Equal(0, applied.AdjustmentCount);
        Assert.Equal(49_000, applied.Document.Entries[0].StartMs);
        Assert.Equal(50_000, applied.Document.Entries[0].EndMs);
    }

    // ---- Settings + UI keys ----

    [Fact]
    public void Settings_DefaultsClampAndRoundTrip()
    {
        var defaults = new SynchronizationSettings().Clamp();
        Assert.True(defaults.EnableCoarseEntrySnap);
        Assert.Equal(6_500, defaults.CoarseSnapWindowMs);
        Assert.Equal(120, defaults.CoarseSnapPadMs);

        var clamped = new SynchronizationSettings
        {
            CoarseSnapWindowMs = 50,
            CoarseSnapPadMs = -5
        }.Clamp();
        Assert.Equal(1_000, clamped.CoarseSnapWindowMs);
        Assert.Equal(0, clamped.CoarseSnapPadMs);

        var high = new SynchronizationSettings
        {
            CoarseSnapWindowMs = 999_999,
            CoarseSnapPadMs = 9_999
        }.Clamp();
        Assert.Equal(15_000, high.CoarseSnapWindowMs);
        Assert.Equal(1_000, high.CoarseSnapPadMs);

        var dir = Path.Combine(_dir, "settings");
        var store = new JsonSynchronizationStore(dir);
        store.SaveSettings(new SynchronizationSettings
        {
            EnableCoarseEntrySnap = false,
            CoarseSnapWindowMs = 4_000,
            CoarseSnapPadMs = 200
        });
        var loaded = store.LoadSettings();
        Assert.False(loaded.EnableCoarseEntrySnap);
        Assert.Equal(4_000, loaded.CoarseSnapWindowMs);
        Assert.Equal(200, loaded.CoarseSnapPadMs);
        var json = File.ReadAllText(Path.Combine(dir, "settings.json"));
        Assert.Contains("\"enableCoarseEntrySnap\"", json);
        Assert.Contains("\"coarseSnapWindowMs\"", json);
        Assert.Contains("\"coarseSnapPadMs\"", json);
    }

    [Fact]
    public void ControllerSettingsPatch_RoundTripsCoarseSnapFields()
    {
        var dir = Path.Combine(_dir, "controller-settings");
        Directory.CreateDirectory(dir);
        var priorStore = AngelFinRuntime.SynchronizationStore;
        var priorService = AngelFinRuntime.SynchronizationService;
        try
        {
            AngelFinRuntime.SynchronizationStore = new JsonSynchronizationStore(dir);
            AngelFinRuntime.SynchronizationService = null;
            var controller = new AngelFinSynchronizationController();

            var result = controller.SaveSettingsCore(new AngelFinSynchronizationController.SynchronizationSettingsPatch
            {
                EnableCoarseEntrySnap = false,
                CoarseSnapWindowMs = 7_000,
                CoarseSnapPadMs = 250
            });

            var ok = Assert.IsType<OkObjectResult>(result);
            var settings = Assert.IsType<SynchronizationSettings>(ok.Value!.GetType()
                .GetProperty("settings")!.GetValue(ok.Value));
            Assert.False(settings.EnableCoarseEntrySnap);
            Assert.Equal(7_000, settings.CoarseSnapWindowMs);
            Assert.Equal(250, settings.CoarseSnapPadMs);
        }
        finally
        {
            AngelFinRuntime.SynchronizationStore = priorStore;
            AngelFinRuntime.SynchronizationService = priorService;
        }
    }

    [Fact]
    public void SettingsUi_CarriesCoarseSnapKeys()
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        string Read(string resource)
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream!);
            return reader.ReadToEnd();
        }

        var html = Read("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        var js = Read("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");
        foreach (var key in new[] { "enableCoarseEntrySnap", "coarseSnapWindowMs", "coarseSnapPadMs" })
        {
            Assert.Contains($"id=\"afSyncCfg-{key}\"", html);
            Assert.Contains(key, js);
        }
    }
}
