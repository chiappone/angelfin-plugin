using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// End-to-end coordinator enforcement for a schema-v3 series filter document
/// (series filters contract §2.5): confirmed match compiles the plan from the
/// matched episode's entries, unconfirmed match is report-only and can be
/// accepted into a binding, titles carry SxxEyy, and bindings record the
/// episode edition's runtime/label.
/// </summary>
public class SeriesPlaybackEnforcementCoordinatorTests : IDisposable
{
    private const long Episode1RuntimeMs = 3_480_000;
    private const string FilterId = "flt_breaking-bad_2008";
    private const string RevisionId = "rev-1";
    private static readonly Guid ItemId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private const string SeriesFilterJson = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking-bad_2008",
          "revisionId": "rev-1",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
          "episodes": [
            {
              "seasonNumber": 1, "episodeNumber": 1, "episodeTitle": "Pilot", "episodeTmdbId": 62085,
              "edition": { "name": "theatrical", "runtimeMs": 3480000, "audioLanguage": "eng" },
              "entries": [
                { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 },
                { "startMs": 60000, "endMs": 70000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
              ]
            },
            {
              "seasonNumber": 1, "episodeNumber": 2,
              "edition": { "name": "theatrical", "runtimeMs": 3000000 },
              "entries": [
                { "startMs": 2000000, "endMs": 2010000, "recommendedAction": "skip", "category": "violence", "severity": 3 }
              ]
            }
          ],
          "meta": { "label": "Breaking Bad filter" }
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
    private readonly string _bindingDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly PlaybackEnforcementCoordinatorTests.FakeSessionCommandAdapter _adapter = new();
    private readonly SessionClaimRegistry _claims = new();
    private long _lastProgressMs;

    public SeriesPlaybackEnforcementCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-series-coord-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _bindingDir = Path.Combine(_tempDir, "bindings");
        File.WriteAllText(Path.Combine(_tempDir, "series-filter.json"), SeriesFilterJson);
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
            _source, loader, _adapter, TestPrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            new JsonBindingStore(_bindingDir), _claims);
    }

    private SessionSnapshot Snapshot(
        SessionEventType type,
        long? positionTicks = null,
        long runtimeMs = Episode1RuntimeMs,
        string? seriesTmdbId = "1396",
        int? seasonNumber = 1,
        int? episodeNumber = 1,
        int? audioStreamIndex = 0,
        string[]? audioLanguages = null,
        string sessionId = "series-sess-1") => new()
    {
        EventType = type,
        SessionId = sessionId,
        ItemId = ItemId,
        PositionTicks = positionTicks,
        AudioStreamIndex = audioStreamIndex,
        AudioLanguages = audioLanguages ?? new[] { "eng" },
        TmdbId = "62085",
        Title = "Pilot",
        SeriesTmdbId = seriesTmdbId,
        SeasonNumber = seasonNumber,
        EpisodeNumber = episodeNumber,
        RuntimeMs = runtimeMs,
        ObservedAtUtc = _time.UtcNow
    };

    private void Progress(
        long positionMs,
        long runtimeMs = Episode1RuntimeMs,
        int? seasonNumber = 1,
        int? episodeNumber = 1,
        int? audioStreamIndex = 0,
        string[]? audioLanguages = null,
        string sessionId = "series-sess-1",
        string? seriesTmdbId = "1396")
    {
        var delta = positionMs - _lastProgressMs;
        _time.Advance(TimeSpan.FromMilliseconds(Math.Max(delta, 100)));
        _lastProgressMs = positionMs;
        _source.Raise(Snapshot(
            SessionEventType.PlaybackProgress,
            positionMs * 10_000,
            runtimeMs,
            seriesTmdbId: seriesTmdbId,
            seasonNumber: seasonNumber,
            episodeNumber: episodeNumber,
            audioStreamIndex: audioStreamIndex,
            audioLanguages: audioLanguages,
            sessionId: sessionId));
    }

    // ---- confirmed match: plan compiled from the episode's entries ----

    [Fact]
    public void ConfirmedSeriesMatch_CompilesPlanFromEpisodeEntries_AndSavesEpisodeBinding()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Progress(8600); // inside episode 1's language mute window (8500–12200)
        Assert.Single(_adapter.Mutes);

        Progress(59300); // episode 1 skip trigger window (60s–70s, lead 800ms)
        var seek = Assert.Single(_adapter.Seeks);
        Assert.Equal(70_500, seek);

        // Binding saved with the EPISODE edition runtime/label, series tmdb id.
        var binding = new JsonBindingStore(_bindingDir).Get(ItemId, string.Empty);
        Assert.NotNull(binding);
        Assert.Equal(FilterId, binding!.FilterId);
        Assert.Equal(RevisionId, binding.RevisionId);
        Assert.Equal(MatchOutcome.Confirmed, binding.MatchOutcome);
        Assert.Equal(Episode1RuntimeMs, binding.Edition!.RuntimeMs);
        Assert.Equal("theatrical", binding.Edition.Label);
        Assert.Equal("1396", binding.Edition.TmdbId);
        Assert.Equal(Episode1RuntimeMs, binding.Edition.ItemRuntimeMs);
        Assert.True(_claims.IsClaimed("series-sess-1"));
    }

    [Fact]
    public void SeriesTitle_CarriesSxxEyy_InActivity()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, sessionId: "series-title-sess"));

        Progress(8600, sessionId: "series-title-sess");

        var muteEvent = ActivityLog.Shared
            .Recent(count: 50, sessionId: "series-title-sess")
            .Last(e => e.EventType == "MUTE");
        Assert.Equal("Breaking Bad S01E01", muteEvent.ItemTitle);
    }

    // ---- unconfirmed match: report-only + acceptable binding ----

    [Fact]
    public void UnconfirmedSeriesMatch_IsReportOnly_ThenAcceptedBindingEnforces()
    {
        var mismatchedRuntime = Episode1RuntimeMs + 120_000;

        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, runtimeMs: mismatchedRuntime));

            Progress(8600, runtimeMs: mismatchedRuntime);
            Progress(59300, runtimeMs: mismatchedRuntime);

            Assert.Equal(new[] { "series-sess-1" }, coordinator.ActiveSessions);
            Assert.Empty(_adapter.Mutes);
            Assert.Empty(_adapter.Unmutes);
            Assert.Empty(_adapter.Seeks);
            Assert.False(_claims.IsClaimed("series-sess-1"));

            // Accept the pending candidate: binding must record the episode edition.
            Assert.True(coordinator.AcceptBinding("series-sess-1"));
        }

        var binding = new JsonBindingStore(_bindingDir).Get(ItemId, string.Empty);
        Assert.NotNull(binding);
        Assert.Equal(FilterId, binding!.FilterId);
        Assert.Equal(MatchOutcome.Unconfirmed, binding.MatchOutcome);
        Assert.Equal(Episode1RuntimeMs, binding.Edition!.RuntimeMs);
        Assert.Equal("theatrical", binding.Edition.Label);
        Assert.Equal("1396", binding.Edition.TmdbId);
        Assert.Equal(mismatchedRuntime, binding.Edition.ItemRuntimeMs);

        // Fresh coordinator: the persisted binding now allows enforcement.
        _lastProgressMs = 0;
        _adapter.Mutes.Clear();
        _adapter.Seeks.Clear();
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, runtimeMs: mismatchedRuntime));
            Progress(8600, runtimeMs: mismatchedRuntime);

            Assert.Single(_adapter.Mutes);
            Assert.True(_claims.IsClaimed("series-sess-1"));
        }
    }

    [Fact]
    public void AcceptedSeriesBinding_GoesStale_WhenPlayingFileChanges()
    {
        var mismatchedRuntime = Episode1RuntimeMs + 120_000;

        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, runtimeMs: mismatchedRuntime));
            Assert.True(coordinator.AcceptBinding("series-sess-1"));
        }

        // Different file runtime again (bound item runtime 3,600,000 vs 4,000,000).
        var changedRuntime = Episode1RuntimeMs + 520_000;
        _lastProgressMs = 0;
        using (var coordinator = CreateCoordinator())
        {
            coordinator.Start();
            _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, runtimeMs: changedRuntime));

            Progress(8600, runtimeMs: changedRuntime);

            Assert.Equal(new[] { "series-sess-1" }, coordinator.ActiveSessions);
            Assert.Empty(_adapter.Mutes);
            Assert.Empty(_adapter.Seeks);
            Assert.False(_claims.IsClaimed("series-sess-1"));
        }
    }

    // ---- incompatible: episode not covered ----

    [Fact]
    public void EpisodeNotCovered_CreatesNoState()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, seasonNumber: 1, episodeNumber: 9));

        Progress(8600, seasonNumber: 1, episodeNumber: 9);

        Assert.Empty(coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
        Assert.Empty(_adapter.Seeks);
    }

    [Fact]
    public void MissingSeriesTmdbId_CreatesNoState()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, seriesTmdbId: null));

        Progress(8600, seriesTmdbId: null);

        Assert.Empty(coordinator.ActiveSessions);
        Assert.Empty(_adapter.Mutes);
    }

    // ---- audio track binding uses the EPISODE edition's audioLanguage ----

    [Fact]
    public void AudioTrackChange_ReevaluatesAgainstEpisodeEditionAudioLanguage()
    {
        using var coordinator = CreateCoordinator();
        coordinator.Start();
        // Episode 1 edition declares audioLanguage "eng"; start on the eng track.
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0, sessionId: "series-audio-sess"));

        Progress(8600, sessionId: "series-audio-sess", audioStreamIndex: 0, audioLanguages: new[] { "eng" });
        Assert.Single(_adapter.Mutes);

        // Switch to jpn (index 1) → episode audioLanguage "eng" no longer matches → degrade.
        Progress(9000, sessionId: "series-audio-sess", audioStreamIndex: 1, audioLanguages: new[] { "eng", "jpn" });
        Progress(9100, sessionId: "series-audio-sess", audioStreamIndex: 1, audioLanguages: new[] { "eng", "jpn" });
        Assert.Single(_adapter.Mutes);

        // Switch back to eng (index 0) → binding ok again → language mute re-fires.
        Progress(9200, sessionId: "series-audio-sess", audioStreamIndex: 0, audioLanguages: new[] { "eng", "jpn" });
        Assert.Equal(2, _adapter.Mutes.Count);
    }
}
