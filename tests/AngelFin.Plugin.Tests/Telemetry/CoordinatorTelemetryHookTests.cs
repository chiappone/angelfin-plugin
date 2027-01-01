using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Telemetry;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// PLG-073 playback hook: PlaybackEnforcementCoordinator.EnsureState reports a
/// FilteredPlaybackEvent for a Confirmed match with a non-empty plan, via the
/// nullable static reporter slot, in try/catch so tests and playback never
/// break. Unconfirmed matches, empty plans and null/throwing reporters are
/// handled safely.
/// </summary>
public sealed class CoordinatorTelemetryHookTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_test_2020",
          "revisionId": "rev_7",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private const string EmptyPlanFilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_substances_only",
          "revisionId": "rev_8",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "substances", "severity": 3 }
          ]
        }
        """;

    private readonly string _tempDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly RecordingAdapter _adapter = new();
    private readonly RecordingReporter _reporter = new();
    private readonly IFilteredPlaybackReporter? _previousReporter;

    public CoordinatorTelemetryHookTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-telemetry-coordinator-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _previousReporter = AngelFinRuntime.FilteredPlaybackReporter;
        AngelFinRuntime.FilteredPlaybackReporter = _reporter;
    }

    public void Dispose()
    {
        AngelFinRuntime.FilteredPlaybackReporter = _previousReporter;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static FilterPreferences Prefs(string mode = "enforce") => new()
    {
        Mode = mode,
        MuteLeadMs = 1500,
        MuteTailMs = 200,
        SkipLeadMs = 800,
        SkipLandingMs = 500,
        ClusterSkipGapMs = 60000
    };

    private PlaybackEnforcementCoordinator CreateCoordinator(string filterJson = FilterJson, string mode = "enforce")
    {
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), filterJson);
        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        return new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, Prefs(mode), NullLogger<PlaybackEnforcementCoordinator>.Instance, _time);
    }

    private SessionSnapshot Snapshot(string? tmdbId = "12345", string sessionId = "sess-1", long runtimeMs = 7_200_000) => new()
    {
        EventType = SessionEventType.PlaybackStart,
        SessionId = sessionId,
        ItemId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        PositionTicks = 0,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = tmdbId,
        RuntimeMs = runtimeMs,
        ObservedAtUtc = _time.UtcNow
    };

    [Fact]
    public void ConfirmedMatchWithPlan_ReportsEvent_WithExactFields()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        _source.Raise(Snapshot());

        var reported = Assert.Single(_reporter.Events);
        Assert.Equal(12345, reported.WorkTmdbId);
        Assert.Equal("flt_test_2020", reported.FilterId);
        Assert.Equal("rev_7", reported.RevisionId);
        Assert.Equal("movie", reported.MediaType);
        Assert.False(reported.ReportOnly);
        Assert.Equal(1, reported.MuteIntervals);
        Assert.Equal(1, reported.SkipIntervals);
        Assert.Equal(2, reported.PlanEntries);
        Assert.Equal(_time.UtcNow, reported.StartedAtUtc);
        Assert.StartsWith("pb_", reported.SessionKey);
        Assert.True(reported.SessionKey.Length <= 128);
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    [Fact]
    public void ReportOnlySession_ReportsReportOnlyTrue()
    {
        using var coordinator = CreateCoordinator(mode: "report-only");
        coordinator.Start();

        _source.Raise(Snapshot());

        var reported = Assert.Single(_reporter.Events);
        Assert.True(reported.ReportOnly);
        Assert.Equal(12345, reported.WorkTmdbId);
    }

    [Fact]
    public void UnconfirmedMatch_DoesNotReport()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        // TMDB matches but runtime differs by 10 min → Unconfirmed candidate,
        // state still created report-only.
        _source.Raise(Snapshot(runtimeMs: 7_800_000));

        Assert.Empty(_reporter.Events);
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    [Fact]
    public void EmptyPlan_DoesNotReport()
    {
        using var coordinator = CreateCoordinator(EmptyPlanFilterJson);
        coordinator.Start();

        _source.Raise(Snapshot());

        Assert.Empty(_reporter.Events);
    }

    [Fact]
    public void NullReporterSlot_DoesNotBreakPlayback()
    {
        AngelFinRuntime.FilteredPlaybackReporter = null;
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        var ex = Record.Exception(() => _source.Raise(Snapshot()));

        Assert.Null(ex);
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    [Fact]
    public void ThrowingReporter_IsSwallowed_AndPlaybackStateSurvives()
    {
        AngelFinRuntime.FilteredPlaybackReporter = new ThrowingReporter();
        using var coordinator = CreateCoordinator();
        coordinator.Start();

        var ex = Record.Exception(() => _source.Raise(Snapshot()));

        Assert.Null(ex);
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    private sealed class RecordingReporter : IFilteredPlaybackReporter
    {
        public List<FilteredPlaybackEvent> Events { get; } = [];

        public int PendingCount => Events.Count;

        public void Record(FilteredPlaybackEvent playbackEvent) => Events.Add(playbackEvent);

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ThrowingReporter : IFilteredPlaybackReporter
    {
        public int PendingCount => 0;

        public void Record(FilteredPlaybackEvent playbackEvent) => throw new InvalidOperationException("reporter failure");

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingAdapter : IPlaybackCommandAdapter
    {
        public List<string> Commands { get; } = [];

        public void ExecuteMute(string sessionId) => Commands.Add($"mute:{sessionId}");

        public void ExecuteUnmute(string sessionId) => Commands.Add($"unmute:{sessionId}");

        public void ExecuteSeek(string sessionId, long targetMs) => Commands.Add($"seek:{sessionId}:{targetMs}");
    }
}
