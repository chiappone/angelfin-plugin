using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Session;
using AngelFin.Plugin.Tests.Playback;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// End-to-end pipeline tests (mocked provider): event source → coordinator →
/// engines → recording command adapter. Uses the live-test preferences
/// (muteLead 1500 / muteTail 200 / skipLead 800 / landing 500 / cluster 60s).
/// Fixture: mute interval 10s–12s (language), skip intervals 60s–70s and
/// 100s–110s (sexNudity, gap 30s → cluster to 60s–110s).
/// </summary>
public class PlaybackEnforcementCoordinatorTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 },
            { "startMs": 100000, "endMs": 110000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private static readonly FilterPreferences TestPrefs = new()
    {
        MuteLeadMs = 1500,
        MuteTailMs = 200,
        SkipLeadMs = 800,
        SkipLandingMs = 500,
        ClusterSkipGapMs = 60000
    };

    private readonly string _tempDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly FakeSessionCommandAdapter _adapter = new();
    private long _lastProgressMs;

    public PlaybackEnforcementCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-coordinator-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private PlaybackEnforcementCoordinator CreateCoordinator()
    {
        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        return new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs, NullLogger<PlaybackEnforcementCoordinator>.Instance, _time);
    }

    private SessionSnapshot Snapshot(
        SessionEventType type,
        long? positionTicks = null,
        string sessionId = "sess-1") => new()
    {
        EventType = type,
        SessionId = sessionId,
        ItemId = Guid.NewGuid(),
        PositionTicks = positionTicks,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = "12345",
        RuntimeMs = 7_200_000,
        ObservedAtUtc = _time.UtcNow
    };

    /// <summary>
    /// Raise a progress report with wall time consistent with playback speed,
    /// so only genuine position jumps classify as seeks (user-seek grace).
    /// Pass <paramref name="advanceSeconds"/> to simulate a user seek (position
    /// moves further than wall time).
    /// </summary>
    private void Progress(long positionMs, double? advanceSeconds = null)
    {
        var delta = advanceSeconds is double seconds
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMilliseconds(Math.Max(positionMs - _lastProgressMs, 100));
        _time.Advance(delta);
        _lastProgressMs = positionMs;
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, positionMs * 10_000));
    }

    [Fact]
    public void Start_MatchesFilter_CreatesSessionState()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    [Fact]
    public void UnknownItem_CreatesNoState()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        var snapshot = Snapshot(SessionEventType.PlaybackStart, 0);
        _source.Raise(snapshot with { TmdbId = "99999" });
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 1000 * 10_000) with { TmdbId = "99999" });

        Assert.Empty(coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void MuteWindow_FiresMute_BeforeInterval_AndUnmutesAfterTail()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8000); // window starts at 10000-1500=8500 → not yet
        Assert.Empty(_adapter.Mutes);

        Progress(8600); // inside window → mute
        Assert.Equal(new[] { "sess-1" }, _adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);

        Progress(12250); // window ends at 12200 → unmute
        Assert.Equal(new[] { "sess-1" }, _adapter.Unmutes);
        Assert.Single(_adapter.Mutes);
        Assert.Single(_adapter.Unmutes); // exactly one release, no flapping
    }

    [Fact]
    public void SkipCluster_SeeksOnce_ToLandingOffset_NoDoubleExecution()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(59300); // trigger from 59200 → seek to 110000+500
        var seek = Assert.Single(_adapter.Seeks);
        Assert.Equal(110_500, seek);

        // Client lands at 110500: reconciles in-flight, position at target → no re-seek.
        Progress(110500);
        Progress(111000);
        Assert.Single(_adapter.Seeks);
    }

    [Fact]
    public void BackwardSeek_ReArmsSkip_AndFiresAgain()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(59300);
        Assert.Single(_adapter.Seeks);

        // User seeks backward far below the interval (rearm threshold = landing+lead = 1300ms),
        // then plays forward past the 10s user-seek grace — the block re-fires.
        Progress(50000);
        _time.AdvanceSeconds(11);
        Progress(59300);
        Assert.Equal(2, _adapter.Seeks.Count);
        Assert.All(_adapter.Seeks, t => Assert.Equal(110_500, t));
    }

    [Fact]
    public void Pause_MidMute_HoldsState_NoFlapping()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600);
        Assert.Single(_adapter.Mutes);

        var paused = Snapshot(SessionEventType.PlaybackProgress, 9000 * 10_000) with { IsPaused = true };
        _source.Raise(paused);
        _source.Raise(paused with { ObservedAtUtc = DateTimeOffset.UtcNow.AddSeconds(3) });

        Assert.Single(_adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);
    }

    [Fact]
    public void Stop_ReleasesPluginOwnedMute_AndTearsDown()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600);
        Assert.Single(_adapter.Mutes);

        _source.Raise(Snapshot(SessionEventType.PlaybackStopped));
        Assert.Single(_adapter.Unmutes);
        Assert.Empty(coordinator.ActiveSessions);
    }

    [Fact]
    public void RestartPlayback_GetsFreshEngines()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(59300);
        _source.Raise(Snapshot(SessionEventType.PlaybackStopped));
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        Progress(59300);

        // Fresh skip engine: the seek fires again in the new session.
        Assert.Equal(2, _adapter.Seeks.Count);
    }

    // ---- BUG 1: manual-seek grace period ----

    [Fact]
    public void UserSeekIntoSkipBlock_IsNotBounced()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        // User seeks into the middle of the clustered 60s–110s skip block.
        Progress(20000);
        Progress(65000, advanceSeconds: 0.1); // clock jump → user seek → grace + landed suppression
        _time.AdvanceSeconds(11);
        Progress(66000, advanceSeconds: 0.1);

        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void UserSeekBeforeSkipBlock_StillFires_OnEntryAfterGrace()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        // User seeks backward to before the block (clock jump → user seek).
        Progress(20000);
        Progress(50000);
        _time.AdvanceSeconds(11); // grace expires
        Progress(59300);          // playhead reaches the trigger window

        var seek = Assert.Single(_adapter.Seeks);
        Assert.Equal(110_500, seek);
    }

    [Fact]
    public void UserSeek_LandsWithinLeadWindow_DoesNotFireDuringGrace()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(20000);
        Progress(59300, advanceSeconds: 0.1); // user seek lands inside the lead window
        Progress(59400, advanceSeconds: 0.1); // still in grace: no fire

        Assert.Empty(_adapter.Seeks);
    }

    // ---- CompilePlan: §7 cap on unclustered union + post-cap clustering ----

    private static FilterDocument PlanDoc(long runtimeMs, params FilterEntry[] entries) => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_plan_direct",
        Work = new WorkInfo { TmdbId = 12345, Title = "Plan Test" },
        Edition = new EditionInfo { Name = "test", RuntimeMs = runtimeMs, AudioLanguage = "en" },
        Entries = entries.ToList()
    };

    private static FilterEntry PlanEntry(long startMs, long endMs, string action, string category = "sexNudity") => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = action,
        Category = category,
        Severity = 1
    };

    private PlaybackPlan CompilePlanDirectly(FilterDocument doc, FilterPreferences prefs)
    {
        using var coordinator = CreateCoordinator();
        var method = typeof(PlaybackEnforcementCoordinator).GetMethod(
            "CompilePlan",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (PlaybackPlan)method!.Invoke(
            coordinator,
            new object[] { doc, Snapshot(SessionEventType.PlaybackProgress, 0), prefs })!;
    }

    [Fact]
    public void CompilePlan_DenseCuesRawUnionUnder50_OldClusteredOver30_ZeroSkipsDropped_BlocksMax120s()
    {
        // 50 dense same-category cues of 2s every 4s over 200s (runtime 600s):
        // raw unclustered union = 100_000 ms = 16.7% (< 50% cap). The old
        // pre-cluster cap basis spanned 0–198s = 33% (> old 30% cap) and
        // dropped the tail; the new compiler must keep every cue and clamp
        // cluster blocks to 120s.
        var entries = Enumerable.Range(0, 50)
            .Select(i => PlanEntry(i * 4_000, i * 4_000 + 2_000, "skip"))
            .ToArray();
        var prefs = new FilterPreferences
        {
            MinSeverity = 1,
            ClusterSkipGapMs = 60_000,
            Categories = new CategoryToggles { Language = true, SexNudity = true, Violence = true, Substances = true, Misc = true }
        };

        var plan = CompilePlanDirectly(PlanDoc(600_000, entries), prefs);

        Assert.DoesNotContain(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(plan.SkipIntervals);
        Assert.All(plan.SkipIntervals, i =>
            Assert.True(i.EndMs - i.StartMs <= Clustering.MaxBlockSpanMs,
                $"block span {i.EndMs - i.StartMs} exceeds 120000 ms"));
        // Every cue is still covered by a plan skip block (none was dropped).
        foreach (var cue in entries)
        {
            Assert.Contains(plan.SkipIntervals, i => i.StartMs <= cue.StartMs && i.EndMs >= cue.EndMs);
        }
    }

    [Fact]
    public void CompilePlan_RawUnionOver50_DropsChronologically_WithWarning()
    {
        // 4 × 100s skips every 150s over a 600s runtime = 400s = 66.7% > 50%.
        // Budget is 300s: keep cues 1–2 (0–100s, 150–250s), drop the tail.
        var entries = new[]
        {
            PlanEntry(0, 100_000, "skip"),
            PlanEntry(150_000, 250_000, "skip"),
            PlanEntry(300_000, 400_000, "skip"),
            PlanEntry(450_000, 550_000, "skip")
        };
        var prefs = new FilterPreferences
        {
            MinSeverity = 1,
            ClusterSkipGapMs = 60_000,
            Categories = new CategoryToggles { Language = true, SexNudity = true, Violence = true, Substances = true, Misc = true }
        };

        var plan = CompilePlanDirectly(PlanDoc(600_000, entries), prefs);

        Assert.Contains(plan.Warnings, w =>
            w.Contains("50% hard cap", StringComparison.OrdinalIgnoreCase)
            && w.Contains("dropped", StringComparison.OrdinalIgnoreCase));
        Assert.All(plan.SkipIntervals, i => Assert.True(i.EndMs <= 250_000));
        Assert.Contains(plan.SkipIntervals, i => i.StartMs == 0 && i.EndMs == 100_000);
        Assert.Contains(plan.SkipIntervals, i => i.StartMs == 150_000 && i.EndMs == 250_000);
        Assert.All(plan.SkipIntervals, i => Assert.True(i.EndMs - i.StartMs <= Clustering.MaxBlockSpanMs));
    }

    [Fact]
    public void CompilePlan_AudioLanguageEnVsEng_DoesNotDegradeLanguageMutes()
    {
        // Filter edition says ISO 639-1 'en'; Jellyfin snapshot reports 'eng'.
        var doc = PlanDoc(600_000,
            PlanEntry(10_000, 12_000, "mute", "language"),
            PlanEntry(50_000, 60_000, "skip", "sexNudity"));
        var prefs = new FilterPreferences
        {
            MinSeverity = 1,
            ClusterSkipGapMs = 60_000,
            Categories = new CategoryToggles { Language = true, SexNudity = true, Violence = true, Substances = true, Misc = true }
        };

        var plan = CompilePlanDirectly(doc, prefs);

        var mute = Assert.Single(plan.MuteIntervals);
        Assert.Equal((10_000L, 12_000L), (mute.StartMs, mute.EndMs));
        Assert.Single(plan.SkipIntervals);
    }

    /// <summary>Recording IPlaybackCommandAdapter fake.</summary>
    public sealed class FakeSessionCommandAdapter : IPlaybackCommandAdapter
    {
        public List<string> Mutes { get; } = new();
        public List<string> Unmutes { get; } = new();
        public List<long> Seeks { get; } = new();

        public void ExecuteMute(string sessionId) => Mutes.Add(sessionId);
        public void ExecuteUnmute(string sessionId) => Unmutes.Add(sessionId);
        public void ExecuteSeek(string sessionId, long targetMs) => Seeks.Add(targetMs);
    }
}
