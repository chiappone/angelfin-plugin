using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Preferences;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// PLG-030 end-to-end: per-user preference resolution in the coordinator —
/// server-default fallback, per-user category toggle, severity floor, mode
/// inheritance and mode override, all taking effect at session start.
/// </summary>
public class CoordinatorUserPreferencesTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 2 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "substances", "severity": 4 }
          ]
        }
        """;

    private static readonly Guid ItemId = Guid.NewGuid();

    private readonly string _tempDir;
    private readonly string _prefsDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private long _lastProgressMs;

    public CoordinatorUserPreferencesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-userprefs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _prefsDir = Path.Combine(_tempDir, "prefs");
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
        PendingBindingRegistry.Shared.Reset();
    }

    public void Dispose()
    {
        PendingBindingRegistry.Shared.Reset();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    /// <summary>Server default: substances ENABLED (so a user toggle-off is observable), floors at 1.</summary>
    private static AngelFin.Plugin.Preferences.FilterPreferences ServerDefaults(bool substances = true, string mode = "enforce") => new()
    {
        Categories = new Dictionary<string, bool>
        {
            ["language"] = true,
            ["sexNudity"] = true,
            ["violence"] = true,
            ["substances"] = substances,
            ["misc"] = true
        },
        Mode = mode == "enforce" ? null : AngelFin.Plugin.Preferences.FilterMode.ReportOnly
    };

    private PlaybackEnforcementCoordinator CreateCoordinator(AngelFin.Plugin.Preferences.FilterPreferences? serverDefaults = null)
    {
        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        var store = new JsonUserPreferencesStore(_prefsDir, serverDefaults ?? ServerDefaults());
        var basePrefs = new AngelFin.Plugin.Planning.FilterPreferences
        {
            Mode = "enforce",
            Categories = new CategoryToggles { Substances = true }
        };
        return new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, basePrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(Path.Combine(_tempDir, "bindings")),
            userPreferencesStore: store);
    }

    private SessionSnapshot Snapshot(SessionEventType type, string? userId)
    {
        return new SessionSnapshot
        {
            EventType = type,
            SessionId = "sess-1",
            UserId = userId,
            ItemId = ItemId,
            PositionTicks = type == SessionEventType.PlaybackProgress ? _lastProgressMs * 10_000 : 0,
            AudioStreamIndex = 0,
            AudioLanguages = new[] { "eng" },
            TmdbId = "12345",
            RuntimeMs = 7_200_000,
            ObservedAtUtc = _time.UtcNow
        };
    }

    private void Start(string? userId)
    {
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, userId));
    }

    private void Progress(long positionMs, string? userId)
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, userId) with
        {
            PositionTicks = positionMs * 10_000
        });
    }

    [Fact]
    public void NoUser_StoreOrUserId_FallsBackToServerPreferences()
    {
        // Server default has substances ENABLED here — the substance skip fires.
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            Start(userId: null);
            Progress(62_000, userId: null);
            Assert.Single(_adapter.Seeks);
        }

        // With a store but an unknown user the SAME server defaults apply.
        _adapter.Seeks.Clear();
        _lastProgressMs = 0;
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            Start(userId: "user-no-file");
            Progress(62_000, userId: "user-no-file");
            Assert.Single(_adapter.Seeks);
        }
    }

    [Fact]
    public void UserCategoryToggleOff_DropsEntriesOfThatCategory()
    {
        Directory.CreateDirectory(Path.Combine(_prefsDir, "users"));
        File.WriteAllText(
            Path.Combine(_prefsDir, "users", "user-a.json"),
            """{ "categories": { "substances": false } }""");

        using var coordinator = CreateCoordinator();
        coordinator.Start();
        Start("user-a");
        Progress(62_000, "user-a");

        Assert.Empty(_adapter.Seeks); // substance skip dropped for this user
    }

    [Fact]
    public void OtherUserWithoutFile_KeepsCategoryEnabled()
    {
        Directory.CreateDirectory(Path.Combine(_prefsDir, "users"));
        File.WriteAllText(
            Path.Combine(_prefsDir, "users", "user-a.json"),
            """{ "categories": { "substances": false } }""");

        using var coordinator = CreateCoordinator();
        coordinator.Start();
        Start("user-b");
        Progress(62_000, "user-b");

        Assert.Single(_adapter.Seeks); // user-b inherits server defaults (substances on)
    }

    [Fact]
    public void SeverityFloor_FiltersBelowFloor()
    {
        Directory.CreateDirectory(Path.Combine(_prefsDir, "users"));
        // minSeverity 3 drops the language mute (severity 2), keeps the skip (severity 4).
        File.WriteAllText(
            Path.Combine(_prefsDir, "users", "user-a.json"),
            """{ "minSeverity": 3 }""");

        using var coordinator = CreateCoordinator();
        coordinator.Start();
        Start("user-a");
        Progress(8_600, "user-a"); // would-be language mute window

        Assert.Empty(_adapter.Mutes);
        Progress(62_000, "user-a");
        Assert.Single(_adapter.Seeks);
    }

    [Fact]
    public void ActionOverride_RemapSkipToMute()
    {
        Directory.CreateDirectory(Path.Combine(_prefsDir, "users"));
        File.WriteAllText(
            Path.Combine(_prefsDir, "users", "user-a.json"),
            """{ "actionOverrides": { "substances": "mute" } }""");

        using var coordinator = CreateCoordinator();
        coordinator.Start();
        Start("user-a");
        Progress(62_000, "user-a");

        Assert.Empty(_adapter.Seeks);
        Assert.Single(_adapter.Mutes); // substance interval now muted instead of skipped
    }

    [Fact]
    public void UserMode_ReportOnly_ExecutesNothing_WhileServerStaysEnforce()
    {
        Directory.CreateDirectory(Path.Combine(_prefsDir, "users"));
        File.WriteAllText(
            Path.Combine(_prefsDir, "users", "user-a.json"),
            """{ "mode": "report-only" }""");

        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            Start("user-a");
            Progress(8_600, "user-a");
            Progress(62_000, "user-a");

            Assert.Empty(_adapter.Mutes);
            Assert.Empty(_adapter.Seeks);
            Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions); // evaluated, report-only
        }

        // Another user with no file inherits the server mode (enforce) — commands fire.
        _adapter.Mutes.Clear();
        _lastProgressMs = 0;
        using (var coordinator2 = CreateCoordinator())
        {
            coordinator2.Start();
            Start("user-b");
            Progress(8_600, "user-b");
            Assert.Single(_adapter.Mutes);
        }
    }
}
