using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Session;
using AngelFin.Plugin.Tests.Playback;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// PLG-023 (audio-track language binding) + PLG-042 (session lifecycle
/// hardening) end-to-end coordinator tests. Reuses the shared fakes:
/// <see cref="FakeSessionEventSource"/> and the recording command adapter.
/// Fixture: language mute 10s–12s, sexNudity skip 60s–70s; edition declares
/// audioLanguage "jpn".
/// </summary>
public class CoordinatorBindingLifecycleTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000, "audioLanguage": "jpn" },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
            { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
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
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private long _lastProgressMs;

    public CoordinatorBindingLifecycleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-binding-tests", Guid.NewGuid().ToString("N"));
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
        int? audioStreamIndex = 0,
        string[]? audioLanguages = null,
        string sessionId = "sess-1",
        bool? playedToCompletion = null) => new()
    {
        EventType = type,
        SessionId = sessionId,
        ItemId = Guid.NewGuid(),
        PositionTicks = positionTicks,
        AudioStreamIndex = audioStreamIndex,
        AudioLanguages = audioLanguages ?? new[] { "jpn" },
        TmdbId = "12345",
        RuntimeMs = 7_200_000,
        PlayedToCompletion = playedToCompletion,
        ObservedAtUtc = _time.UtcNow
    };

    private void Progress(long positionMs, int? audioIndex = 0, string[]? langs = null, string sessionId = "sess-1")
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(Snapshot(
            SessionEventType.PlaybackProgress,
            positionMs * 10_000,
            audioIndex,
            langs,
            sessionId));
    }

    // ---- PLG-023 ----

    [Fact]
    public void MatchingLanguage_MuteFires()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600); // inside mute window (8500–12200)

        Assert.Single(_adapter.Mutes);
    }

    [Fact]
    public void UnknownTrackLanguage_LanguageMuteDegradesToReportOnly_SkipUnaffected()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        // No audio stream index reported → active track language unknown.
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, audioStreamIndex: null));

        Progress(8600, audioIndex: null);
        Assert.Empty(_adapter.Mutes); // language mute degraded — never fired
        Assert.Empty(_adapter.Unmutes);

        Progress(59300, audioIndex: null); // visual-category skip unaffected
        Assert.Single(_adapter.Seeks);
    }

    [Fact]
    public void MismatchedTrackLanguage_LanguageMuteDegradesToReportOnly()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, audioLanguages: new[] { "eng" }));

        Progress(8600, audioIndex: null, langs: new[] { "eng" });
        Assert.Empty(_adapter.Mutes);

        Progress(59300, audioIndex: null, langs: new[] { "eng" }); // skips keep enforcing in degrade mode
        Assert.Single(_adapter.Seeks);
    }

    [Fact]
    public void TrackChangeMidSession_Reevaluates_Binding()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        // Start on the wrong (eng) track → degraded.
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, audioLanguages: new[] { "eng" }));
        Progress(8600, audioIndex: null, langs: new[] { "eng" });
        Assert.Empty(_adapter.Mutes);

        // User switches to the jpn track (index 1) mid-session → binding ok.
        Progress(9000, audioIndex: 1, langs: new[] { "eng", "jpn" });
        Progress(9100, audioIndex: 1, langs: new[] { "eng", "jpn" });

        Assert.Single(_adapter.Mutes); // language mute now enforced again

        // Switch back to eng → degraded again; the mute releases and does not re-fire.
        Progress(9200, audioIndex: 0, langs: new[] { "eng", "jpn" });
        Progress(5000, audioIndex: 0, langs: new[] { "eng", "jpn" }); // outside mute window
        Assert.Single(_adapter.Mutes);
    }

    // ---- PLG-042 ----

    [Fact]
    public void StopMidMute_ExactlyOneUnmute_AndNoFurtherIntents()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600); // mute fires
        Assert.Single(_adapter.Mutes);

        _source.Raise(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: false));
        Assert.Single(_adapter.Unmutes); // reconciled exactly once

        // Late progress after teardown must produce no further intents.
        Progress(9000);
        Progress(12250);
        Assert.Single(_adapter.Mutes);
        Assert.Single(_adapter.Unmutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void DoubleStop_IsIdempotent_SingleTeardown()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600); // mute fires
        _source.Raise(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: false));
        _source.Raise(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: false)); // duplicate

        Assert.Single(_adapter.Unmutes);
        Assert.Empty(coordinator.ActiveSessions);
    }

    [Fact]
    public void SessionEnd_ClearsFiredSegments_SameIntervalRefiresNextSession()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(59300); // skip fires
        _source.Raise(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: true)); // ended

        // Same session id plays the same item again.
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        Progress(59300);

        Assert.Equal(2, _adapter.Seeks.Count); // fired-segment memory was cleared
    }

    [Fact]
    public void PluginUnload_TearsDownAllSessions_ReconcilesMutes()
    {
        var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, sessionId: "sess-1"));
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, sessionId: "sess-2"));

        Progress(8600, sessionId: "sess-1");
        Progress(8600, sessionId: "sess-2");
        Assert.Equal(2, _adapter.Mutes.Count);

        coordinator.Dispose(); // unload/disable

        Assert.Equal(2, _adapter.Unmutes.Count); // one reconciliation per session
        Assert.Empty(coordinator.ActiveSessions);
    }
}
