using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Execution;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// PLG-020/021/022/031/061 end-to-end: edition matching in the coordinator —
/// confirmed matches enforce, unconfirmed matches are report-only with zero
/// commands, accepted bindings promote to enforce, and owned sessions are
/// claimed for watcher mutual exclusion.
/// </summary>
public class CoordinatorEditionMatchTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "revisionId": "rev-1",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private static readonly Guid ItemId = Guid.NewGuid();

    private readonly string _tempDir;
    private readonly string _bindingDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private readonly SessionClaimRegistry _claims = new();
    private long _lastProgressMs;

    public CoordinatorEditionMatchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-edition-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _bindingDir = Path.Combine(_tempDir, "bindings");
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private void WriteFilter(string json) => File.WriteAllText(Path.Combine(_tempDir, "filter.json"), json);

    private PlaybackEnforcementCoordinator CreateCoordinator(string filterJson = FilterJson, string mode = "enforce")
    {
        WriteFilter(filterJson);
        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        return new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, new FilterPreferences { Mode = mode },
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(_bindingDir), _claims);
    }

    private SessionSnapshot Snapshot(SessionEventType type, long? runtimeMs = 7_200_000, string? tmdbId = "12345")
    {
        var snapshot = new SessionSnapshot
        {
            EventType = type,
            SessionId = "sess-1",
            ItemId = ItemId,
            PositionTicks = type == SessionEventType.PlaybackProgress ? _lastProgressMs * 10_000 : 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = tmdbId,
            RuntimeMs = runtimeMs,
            ObservedAtUtc = _time.UtcNow
        };
        if (tmdbId is null)
        {
            snapshot = snapshot with
            {
                ProviderIds = new System.Collections.Generic.Dictionary<string, string>(),
                Title = "Test Movie",
                ProductionYear = 2026
            };
        }

        return snapshot;
    }

    private void Progress(long positionMs, long? runtimeMs = 7_200_000, string? tmdbId = "12345")
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, runtimeMs, tmdbId) with
        {
            PositionTicks = positionMs * 10_000
        });
    }

    // ---- PLG-021: confirmed match enforces ----

    [Fact]
    public void ConfirmedMatch_Enforces_AndClaimsSession()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart));

        Progress(8600); // inside mute window

        Assert.Single(_adapter.Mutes);
        Assert.True(_claims.IsClaimed("sess-1")); // PLG-061: watcher must stand down

        _source.Raise(Snapshot(SessionEventType.PlaybackStopped));
        Assert.False(_claims.IsClaimed("sess-1")); // claim released on teardown
    }

    // ---- PLG-021: unconfirmed matches are report-only ----

    [Fact]
    public void RuntimeMismatch_IsReportOnly_ZeroCommandsExecuted()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: 7_200_000 + 61_000));

        Progress(8600, runtimeMs: 7_200_000 + 61_000); // would-be mute window
        Progress(59300, runtimeMs: 7_200_000 + 61_000); // would-be skip trigger

        // The pipeline evaluated (report-only state exists) but ZERO commands ran.
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Unmutes);
        Assert.Empty(_adapter.Seeks);
        Assert.False(_claims.IsClaimed("sess-1")); // report-only owns nothing
    }

    [Fact]
    public void MissingItemRuntime_IsReportOnly()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: null));

        Progress(8600, runtimeMs: null);

        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
    }

    [Fact]
    public void NoProviderIds_TitleYearFallback_NeverEnforces()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, tmdbId: null)); // title+year only

        Progress(8600, tmdbId: null);

        Assert.Empty(coordinator.ActiveSessions); // low-confidence → not even report-only state
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void NoMatchingFilter_CreatesNoState()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, tmdbId: "99999"));

        Progress(8600, tmdbId: "99999");

        Assert.Empty(coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
    }

    // ---- PLG-022: accepted binding promotes unconfirmed → enforce ----

    [Fact]
    public void AcceptedBinding_PromotesUnconfirmedToEnforce()
    {
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: 7_200_000 + 120_000));
            Progress(8600, runtimeMs: 7_200_000 + 120_000);
            Assert.Empty(_adapter.Mutes); // report-only first

            Assert.True(coordinator.AcceptBinding("sess-1"));
        }

        // Fresh coordinator (simulates restart): the persisted binding now allows enforcement.
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: 7_200_000 + 120_000));
            Progress(8600, runtimeMs: 7_200_000 + 120_000);

            Assert.Single(_adapter.Mutes); // enforced via accepted binding
            Assert.True(_claims.IsClaimed("sess-1"));
        }

        Assert.True(File.Exists(Path.Combine(_bindingDir, $"{ItemId:D}.json")));
    }

    [Fact]
    public void AcceptedBinding_GoesStale_WhenFileRuntimeChanges()
    {
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: 7_200_000 + 120_000));
            Assert.True(coordinator.AcceptBinding("sess-1"));
        }

        // The file changed after the binding was accepted (different runtime).
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, runtimeMs: 7_200_000 + 600_000));
            Progress(8600, runtimeMs: 7_200_000 + 600_000);

            Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
            Assert.Empty(_adapter.Mutes); // stale binding → back to report-only
        }
    }

    [Fact]
    public void AcceptBinding_WithNoUnconfirmedMatch_ReturnsFalse()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart)); // confirmed → nothing to accept

        Assert.False(coordinator.AcceptBinding("sess-1"));
    }

    [Fact]
    public void ConfirmedMatch_PersistsBinding_Automatically()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart));

        Assert.True(File.Exists(Path.Combine(_bindingDir, $"{ItemId:D}.json")));
        var store = new JsonBindingStore(_bindingDir);
        var binding = store.Get(ItemId, string.Empty);
        Assert.NotNull(binding);
        Assert.Equal("test-filter", binding!.FilterId);
        Assert.Equal(MatchOutcome.Confirmed, binding.MatchOutcome);
        Assert.Equal(7_200_000, binding.Edition!.RuntimeMs);
    }
}
