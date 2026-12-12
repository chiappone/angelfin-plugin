using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Trigger;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>Records trigger calls; optionally throws (fail-open tests).</summary>
public sealed class RecordingGenerationTrigger : IGenerationTrigger
{
    public List<(string ItemId, string? EditionInfo, IReadOnlyList<string> Categories)> Calls { get; } = new();

    public Func<bool> Result { get; set; } = () => true;
    public Exception? Throw { get; set; }

    public bool TryEnqueueForUncoveredItem(string itemId, string? editionInfo, IReadOnlyList<string> requestedCategories)
    {
        Calls.Add((itemId, editionInfo, requestedCategories));
        if (Throw is not null)
        {
            throw Throw;
        }

        return Result();
    }
}

/// <summary>
/// PLG-110 coordinator wiring: when a playing item resolves to NO acceptable
/// filter, the generation trigger is offered a job — exactly once per
/// session+item — and trigger failures never affect enforcement.
/// </summary>
public class CoordinatorGenerationTriggerTests : IDisposable
{
    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "test-filter",
          "work": { "tmdbId": 12345, "title": "Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 10000, "endMs": 12000, "recommendedAction": "mute", "category": "language", "severity": 3 }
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
    private readonly RecordingGenerationTrigger _trigger = new();
    private readonly Guid _itemId = Guid.NewGuid();

    public CoordinatorGenerationTriggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-coordinator-trigger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private PlaybackEnforcementCoordinator CreateCoordinator(bool withFilter = true, RecordingGenerationTrigger? trigger = null)
    {
        if (!withFilter)
        {
            File.Delete(Path.Combine(_tempDir, "filter.json"));
        }

        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
        return new PlaybackEnforcementCoordinator(
            _source, loader, _adapter, TestPrefs, NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            generationTrigger: trigger ?? _trigger);
    }

    private SessionSnapshot Snapshot(SessionEventType type, long? positionTicks = null, Guid? itemId = null) => new()
    {
        EventType = type,
        SessionId = "sess-1",
        ItemId = itemId ?? _itemId,
        PositionTicks = positionTicks,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = "12345",
        RuntimeMs = 7_200_000,
        MediaSourceId = "ms-1",
        ObservedAtUtc = _time.UtcNow
    };

    [Fact]
    public void NoAcceptableFilter_TriggerCalledOnce_WithItemEditionAndCategories()
    {
        using var coordinator = CreateCoordinator(withFilter: false);
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        var call = Assert.Single(_trigger.Calls);
        Assert.Equal(_itemId.ToString("N"), call.ItemId);
        Assert.Equal("runtimeMs=7200000;mediaSourceId=ms-1", call.EditionInfo);
        // Server-default toggles: substances disabled.
        Assert.Equal(new[] { "language", "sexNudity", "violence", "misc" }, call.Categories);
    }

    [Fact]
    public void ProgressEventsForUnfilteredSession_TriggerNotCalledAgain()
    {
        using var coordinator = CreateCoordinator(withFilter: false);
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 1_000_000));
        _time.Advance(TimeSpan.FromSeconds(1));
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 2_000_000));

        _ = Assert.Single(_trigger.Calls);
    }

    [Fact]
    public void PlaybackRestart_SameSession_TriggerAttemptedAgainPerStart()
    {
        using var coordinator = CreateCoordinator(withFilter: false);
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Assert.Equal(2, _trigger.Calls.Count);
    }

    [Fact]
    public void MatchingFilter_TriggerNotCalled()
    {
        using var coordinator = CreateCoordinator(); // filter matches tmdbId 12345
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));

        Assert.Empty(_trigger.Calls);
        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);
    }

    [Fact]
    public void NoTriggerWired_UnfilteredPlaybackUnaffected()
    {
        using var coordinator = CreateCoordinator(withFilter: false, trigger: null);
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 1_000_000));

        Assert.Empty(coordinator.ActiveSessions); // no filter → no state, no crash
    }

    [Fact]
    public void TriggerThrows_PlaybackUnaffected()
    {
        _trigger.Throw = new IOException("jobs.json exploded");
        using var coordinator = CreateCoordinator(withFilter: false);
        coordinator.Start();

        // OnSnapshot's catch-all swallows handler faults; the event pipeline
        // keeps delivering snapshots afterwards.
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 1_000_000));

        _ = Assert.Single(_trigger.Calls);
    }

    [Fact]
    public void TriggerDeclines_UnfilteredPlaybackUnaffected()
    {
        _trigger.Result = () => false; // e.g. generation disabled / cooldown
        using var coordinator = CreateCoordinator(withFilter: false);
        coordinator.Start();

        _source.Raise(Snapshot(SessionEventType.PlaybackStart, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, 1_000_000));

        _ = Assert.Single(_trigger.Calls);
        Assert.Empty(coordinator.ActiveSessions);
    }
}
