using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Execution;
using AngelFin.Plugin.Tests.Session;
using AngelFin.Plugin.Tests.Playback;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Enforcement;

/// <summary>PLG-031: mode parsing + report-only/notify gating.</summary>
public class EnforcementModeParserTests
{
    [Theory]
    [InlineData("enforce", EnforcementMode.Enforce)]
    [InlineData(null, EnforcementMode.Enforce)]
    [InlineData("", EnforcementMode.Enforce)]
    [InlineData("ENFORCE", EnforcementMode.Enforce)]
    [InlineData("report-only", EnforcementMode.ReportOnly)]
    [InlineData("ReportOnly", EnforcementMode.ReportOnly)]
    [InlineData("notify", EnforcementMode.Notify)]
    [InlineData(" notify ", EnforcementMode.Notify)]
    public void TryParse_KnownValues(string? raw, EnforcementMode expected)
    {
        Assert.True(EnforcementModeParser.TryParse(raw, out var mode), $"parse '{raw}'");
        Assert.Equal(expected, mode);
    }

    [Fact]
    public void TryParse_UnknownValue_FailsClosedToEnforce()
    {
        Assert.False(EnforcementModeParser.TryParse("shout-at-client", out var mode));
        Assert.Equal(EnforcementMode.Enforce, mode);
    }
}

public class EnforcementModeGateTests
{
    private sealed class RecordingAdapter : AngelFin.Plugin.Execution.IPlaybackCommandAdapter
    {
        public int Mutes, Unmutes, Seeks;
        public void ExecuteMute(string sessionId) => Mutes++;
        public void ExecuteUnmute(string sessionId) => Unmutes++;
        public void ExecuteSeek(string sessionId, long targetMs) => Seeks++;
    }

    [Fact]
    public void Gate_Intercepts_All_Commands_NoExecution()
    {
        var inner = new RecordingAdapter();
        var gate = new EnforcementModeGate(inner, EnforcementMode.ReportOnly, NullLogger.Instance);

        gate.ExecuteMute("s");
        gate.ExecuteUnmute("s");
        gate.ExecuteSeek("s", 1234);

        Assert.Equal(0, inner.Mutes);
        Assert.Equal(0, inner.Unmutes);
        Assert.Equal(0, inner.Seeks);
        Assert.Equal(3, gate.InterceptedCount);
    }
}

/// <summary>
/// PLG-031 end-to-end: coordinator in report-only mode evaluates the full
/// pipeline (mute windows, skip triggers) but the real adapter receives ZERO
/// execution calls. Enforce mode is covered by the existing
/// PlaybackEnforcementCoordinatorTests (unchanged behavior asserted there).
/// </summary>
public class PlaybackEnforcementCoordinatorModeTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private readonly string _tempDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private long _lastProgressMs;

    public PlaybackEnforcementCoordinatorModeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-mode-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private PlaybackEnforcementCoordinator CreateCoordinator(string mode)
    {
        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        return new PlaybackEnforcementCoordinator(
            _source,
            loader,
            _adapter,
            new FilterPreferences { Mode = mode },
            NullLogger<PlaybackEnforcementCoordinator>.Instance,
            _time);
    }

    private void Progress(long positionMs)
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackProgress,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            PositionTicks = positionMs * 10_000,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });
    }

    [Fact]
    public void ReportOnly_EvaluatesPipeline_ButExecutesNothing()
    {
        using var coordinator = CreateCoordinator("report-only");
        coordinator.Start();
        Assert.Equal(EnforcementMode.ReportOnly, coordinator.Mode);

        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStart,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            PositionTicks = 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });

        // Mute window (8500–12200 with defaults) → would-mute intent.
        Progress(8600);
        // Skip trigger (from 59200) → would-seek intent.
        Progress(59300);

        // The pipeline evaluated (state exists) but ZERO commands executed.
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void ReportOnly_Teardown_AlsoExecutesNothing()
    {
        using var coordinator = CreateCoordinator("report-only");
        coordinator.Start();
        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStart,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            PositionTicks = 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });
        Progress(8600);
        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStopped,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });

        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void Notify_ImplementedAsReportOnly_WithTodoNote()
    {
        using var coordinator = CreateCoordinator("notify");
        coordinator.Start();
        Assert.Equal(EnforcementMode.Notify, coordinator.Mode);

        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStart,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            PositionTicks = 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });
        Progress(59300);

        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void Enforce_UnchangedBehavior_ExecutesCommands()
    {
        using var coordinator = CreateCoordinator("enforce");
        coordinator.Start();
        _source.Raise(new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStart,
            SessionId = "sess-1",
            ItemId = Guid.NewGuid(),
            PositionTicks = 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        });

        Progress(8600);
        Assert.Equal(new[] { "sess-1" }, _adapter.Mutes);
        Progress(12250);
        Assert.Equal(new[] { "sess-1" }, _adapter.Unmutes);
        Progress(59300);
        Assert.Single(_adapter.Seeks);
    }
}

/// <summary>PLG-032: category toggles, severity floor, actionOverrides post-pass.</summary>
public class PreferencePostProcessorTests
{
    private static FilterDocument Document(params FilterEntry[] entries) => new()
    {
        SchemaVersion = 1,
        FilterId = "f1",
        Edition = new EditionInfo { RuntimeMs = 7_200_000 },
        Entries = entries.ToList()
    };

    private static FilterEntry Entry(long start, long end, string action, string category, int severity, string? subcategory = null) => new()
    {
        StartMs = start,
        EndMs = end,
        RecommendedAction = action,
        Category = category,
        Subcategory = subcategory,
        Severity = severity
    };

    private readonly PreferencePostProcessor _processor = new();

    [Fact]
    public void DisabledCategory_IsDropped()
    {
        var doc = Document(Entry(0, 1000, "mute", "substances", 5));
        var prefs = new FilterPreferences { Categories = new CategoryToggles { Substances = false } };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.MuteIntervals);
        Assert.Empty(plan.SkipIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("substances") && w.Contains("disabled"));
    }

    [Fact]
    public void SeverityFloor_DropsBelowKeepsAbove()
    {
        var doc = Document(
            Entry(0, 1000, "mute", "language", 1),
            Entry(5000, 6000, "mute", "language", 3));
        var prefs = new FilterPreferences { MinSeverity = 2 };

        var plan = _processor.Apply(doc, prefs);

        var interval = Assert.Single(plan.MuteIntervals);
        Assert.Equal(5000, interval.StartMs);
        Assert.Contains(plan.Warnings, w => w.Contains("below floor"));
    }

    [Fact]
    public void CategoryOverride_RemapsAction()
    {
        var doc = Document(Entry(0, 1000, "mute", "language", 3));
        var prefs = new FilterPreferences
        {
            ActionOverrides = new Dictionary<string, string> { ["language"] = "skip" }
        };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.MuteIntervals);
        Assert.Single(plan.SkipIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("remapped"));
    }

    [Fact]
    public void SubcategoryOverride_TakesPrecedence_OverCategoryKey()
    {
        var doc = Document(Entry(0, 1000, "mute", "language", 3, subcategory: "profanity"));
        var prefs = new FilterPreferences
        {
            ActionOverrides = new Dictionary<string, string>
            {
                ["language"] = "skip",
                ["language/profanity"] = "none"
            }
        };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.MuteIntervals);
        Assert.Empty(plan.SkipIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("'none'"));
    }

    [Fact]
    public void OverrideToNone_DropsEntry()
    {
        var doc = Document(Entry(0, 1000, "skip", "violence", 3));
        var prefs = new FilterPreferences
        {
            ActionOverrides = new Dictionary<string, string> { ["violence"] = "none" }
        };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.SkipIntervals);
    }

    [Fact]
    public void UnknownOverrideAction_TreatedAsNone()
    {
        var doc = Document(Entry(0, 1000, "mute", "misc", 3));
        var prefs = new FilterPreferences
        {
            ActionOverrides = new Dictionary<string, string> { ["misc"] = "explode" }
        };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.MuteIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("unknown action"));
    }

    [Fact]
    public void OnlyReviewed_DropsUnreviewed()
    {
        var reviewed = Entry(0, 1000, "mute", "language", 3);
        reviewed.Provenance = new ProvenanceInfo { Reviewed = true };
        var doc = Document(Entry(2000, 3000, "mute", "language", 3), reviewed);
        var prefs = new FilterPreferences { OnlyReviewed = true };

        var plan = _processor.Apply(doc, prefs);

        var interval = Assert.Single(plan.MuteIntervals);
        Assert.Equal(0, interval.StartMs);
    }

    [Fact]
    public void SanityCapsRun_AfterUserPrefs()
    {
        // Compiler caps run on UNPADDED ranges (2500/10000 = 25% → warning only);
        // the final pass caps on PADDED union (5500/10000 = 55% > 50% → drop).
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "f1",
            Edition = new EditionInfo { RuntimeMs = 10_000 },
            Entries = new List<FilterEntry> { Entry(0, 2500, "skip", "sexNudity", 5) }
        };
        var prefs = new FilterPreferences { SkipLeadMs = 3000, SkipLandingMs = 3000 };

        var plan = _processor.Apply(doc, prefs);

        Assert.Empty(plan.SkipIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("Sanity caps"));
    }

    [Fact]
    public void Apply_IsIdempotent()
    {
        var doc = Document(
            Entry(0, 1000, "mute", "language", 2),
            Entry(500, 1500, "mute", "language", 4, subcategory: "profanity"),
            Entry(60_000, 70_000, "skip", "sexNudity", 3),
            Entry(80_000, 90_000, "skip", "substances", 5));
        var prefs = new FilterPreferences
        {
            MinSeverity = 3,
            ActionOverrides = new Dictionary<string, string>
            {
                ["language/profanity"] = "skip",
                ["substances"] = "mute"
            }
        };

        var once = _processor.Apply(doc, prefs);
        var twice = _processor.Apply(doc, prefs);

        Assert.Equal(once.MuteIntervals, twice.MuteIntervals);
        Assert.Equal(once.SkipIntervals, twice.SkipIntervals);
        Assert.Equal(
            once.Warnings.Where(w => !w.StartsWith("Post-processor:", StringComparison.Ordinal)),
            twice.Warnings.Where(w => !w.StartsWith("Post-processor:", StringComparison.Ordinal)));
    }

    [Fact]
    public void Apply_EmptyOverrides_KeepsRecommendedActions()
    {
        var doc = Document(Entry(0, 1000, "mute", "language", 3));

        var plan = _processor.Apply(doc, new FilterPreferences());

        Assert.Single(plan.MuteIntervals);
    }
}
