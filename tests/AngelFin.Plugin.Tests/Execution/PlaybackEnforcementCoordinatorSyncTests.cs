using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Tests.Playback;
using AngelFin.Plugin.Tests.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Execution;

/// <summary>
/// Wave 1 playback integration: the synchronization correction is applied ONCE
/// per session (before plan compile), progress events never re-apply it, two
/// sessions resolve independently, a null service preserves today's behaviour,
/// and a clipping manual offset still compiles and logs.
/// </summary>
public sealed class PlaybackEnforcementCoordinatorSyncTests : IDisposable
{
    private static readonly Guid ItemA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid ItemB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private const string FilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "sync-filter",
          "work": { "tmdbId": 12345, "title": "Sync Test Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 60000, "endMs": 61000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 }
          ]
        }
        """;

    private const string ClippingFilterJson = """
        {
          "schemaVersion": 1,
          "filterId": "sync-filter",
          "work": { "tmdbId": 12345, "title": "Sync Clipping Movie", "year": 2026, "mediaType": "movie" },
          "edition": { "name": "default", "runtimeMs": 7200000 },
          "entries": [
            { "startMs": 60000, "endMs": 61000, "recommendedAction": "skip", "category": "sexNudity", "severity": 4 },
            { "startMs": 7198500, "endMs": 7199900, "recommendedAction": "skip", "category": "violence", "severity": 4 }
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
    private readonly string _syncDir;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeSessionEventSource _source = new();
    private readonly FakeAdapter _adapter = new();
    private readonly Dictionary<string, long> _lastProgressMs = new();

    public PlaybackEnforcementCoordinatorSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-coordinator-sync-tests", Guid.NewGuid().ToString("N"));
        _syncDir = Path.Combine(_tempDir, "sync");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "filter.json"), FilterJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private FilterLoader NewLoader(string? json = null)
    {
        if (json is not null)
        {
            _tempDirTag = Guid.NewGuid().ToString("N");
            var sub = Path.Combine(_tempDir, "filters-" + _tempDirTag);
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "filter.json"), json);
            return new FilterLoader(
                NullLogger<FilterLoader>.Instance,
                new FilterLoadOptions { FilterDataDirectory = sub });
        }

        return new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
    }

    private string? _tempDirTag;

    private FilterSynchronizationService NewSyncService(Action<string>? warn = null)
    {
        var store = new JsonSynchronizationStore(_syncDir, warn ?? (_ => { }));
        return new FilterSynchronizationService(store, warn: warn);
    }

    private PlaybackEnforcementCoordinator NewCoordinator(
        FilterLoader? loader = null,
        IFilterSynchronizationService? sync = null) =>
        new(_source, loader ?? NewLoader(), _adapter, TestPrefs,
            NullLogger<PlaybackEnforcementCoordinator>.Instance, _time,
            synchronization: sync);

    private static SynchronizationKey KeyFor(Guid itemId) => new(
        itemId, string.Empty, string.Empty, "sync-filter", null);

    private static SessionSnapshot Snapshot(
        SessionEventType type,
        Guid itemId,
        string sessionId,
        long? positionTicks = null) => new()
    {
        EventType = type,
        SessionId = sessionId,
        ItemId = itemId,
        PositionTicks = positionTicks,
        AudioStreamIndex = 0,
        AudioLanguages = new[] { "eng" },
        TmdbId = "12345",
        RuntimeMs = 7_200_000,
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    private void Start(Guid itemId, string sessionId)
    {
        _source.Raise(Snapshot(SessionEventType.PlaybackStart, itemId, sessionId, 0) with
        {
            ObservedAtUtc = _time.UtcNow
        });
    }

    private void Progress(Guid itemId, string sessionId, long positionMs)
    {
        var last = _lastProgressMs.TryGetValue(sessionId, out var value) ? value : 0L;
        var deltaMs = Math.Max(positionMs - last, 100);
        _time.Advance(TimeSpan.FromMilliseconds(deltaMs));
        _lastProgressMs[sessionId] = positionMs;
        _source.Raise(Snapshot(SessionEventType.PlaybackProgress, itemId, sessionId, positionMs * 10_000) with
        {
            ObservedAtUtc = _time.UtcNow
        });
    }

    [Fact]
    public void ManualOffset_ShiftsPlanSkipInterval_AndProgressDoesNotReapply()
    {
        var sync = NewSyncService();
        sync.SetManualOffset(KeyFor(ItemA), 2400, null, string.Empty);
        using var coordinator = NewCoordinator(sync: sync);
        coordinator.Start();
        Start(ItemA, "sess-1");

        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);

        // Original trigger window: 60000 - 800 = 59200. Adjusted: 62400 - 800 = 61600.
        Progress(ItemA, "sess-1", 59_300);
        Assert.Empty(_adapter.Seeks);

        // Triggered once the adjusted window opens -> seek to adjusted end + landing.
        Progress(ItemA, "sess-1", 61_700);
        var seek = Assert.Single(_adapter.Seeks);
        Assert.Equal(63_900, seek); // 61000 + 2400 + 500

        // Landing reconciles in-flight; more progress events emit no second seek.
        Progress(ItemA, "sess-1", 63_900);
        Progress(ItemA, "sess-1", 64_200);
        Progress(ItemA, "sess-1", 65_000);
        Assert.Single(_adapter.Seeks);
    }

    [Fact]
    public void ApplyForPlayback_IsCalledOncePerSession_NotPerProgressEvent()
    {
        var counting = new CountingSyncService(NewSyncService());
        counting.Inner.SetManualOffset(KeyFor(ItemA), 2400, null, string.Empty);
        using var coordinator = NewCoordinator(sync: counting);
        coordinator.Start();
        Start(ItemA, "sess-1");

        for (var i = 0; i < 10; i++)
        {
            Progress(ItemA, "sess-1", 1_000 + (i * 200));
        }

        Progress(ItemA, "sess-1", 61_700);
        Progress(ItemA, "sess-1", 61_800);

        Assert.Equal(1, counting.Calls);
        Assert.Single(_adapter.Seeks);
        Assert.Equal(63_900, _adapter.Seeks[0]);
    }

    [Fact]
    public void TwoConcurrentSessions_ResolveIndependently()
    {
        var sync = NewSyncService();
        sync.SetManualOffset(KeyFor(ItemA), 2400, null, string.Empty);
        using var coordinator = NewCoordinator(sync: sync);
        coordinator.Start();
        Start(ItemA, "sess-a");
        Start(ItemB, "sess-b");

        Assert.Equal(2, coordinator.ActiveSessions.Count);

        // Session A: manual +2400 -> trigger 61600, seek 63900.
        Progress(ItemA, "sess-a", 61_700);
        // Session B: no manual -> original trigger 59200, seek 61500.
        Progress(ItemB, "sess-b", 59_300);

        Assert.Equal(2, _adapter.Seeks.Count);
        Assert.Contains(63_900, _adapter.Seeks);
        Assert.Contains(61_500, _adapter.Seeks);
    }

    [Fact]
    public void NullSyncService_PreservesTodaysBehaviour()
    {
        using var coordinator = NewCoordinator(sync: null);
        coordinator.Start();
        Start(ItemA, "sess-1");

        Progress(ItemA, "sess-1", 59_300);

        var seek = Assert.Single(_adapter.Seeks);
        Assert.Equal(61_500, seek); // 61000 + 500 landing
    }

    [Fact]
    public void ThrowingSyncService_DegradesToIdentity_WithoutBreakingPlayback()
    {
        using var coordinator = NewCoordinator(sync: new ThrowingSyncService());
        coordinator.Start();
        Start(ItemA, "sess-1");

        Progress(ItemA, "sess-1", 59_300);

        // Identity fallback -> original trigger window fires normally.
        Assert.Equal(61_500, Assert.Single(_adapter.Seeks));
    }

    [Fact]
    public void ManualOffsetClippingPastRuntime_StillCompilesAndLogs()
    {
        var sync = NewSyncService();
        sync.SetManualOffset(KeyFor(ItemA), 500, null, string.Empty);
        using var coordinator = NewCoordinator(NewLoader(ClippingFilterJson), sync);
        coordinator.Start();
        Start(ItemA, "sess-1");

        Assert.Equal(new[] { "sess-1" }, coordinator.ActiveSessions);

        // Second skip: 7198500-7199900 + 500 -> 7199000-7200400, end clamped to 7200000.
        // Trigger window starts at 7199000 - 800 = 7198200; seek target = 7200000 + 500 = 7200500.
        Progress(ItemA, "sess-1", 200_000);
        Progress(ItemA, "sess-1", 7_198_300);
        Assert.Contains(7_200_500L, _adapter.Seeks);
    }

    [Fact]
    public void PlaybackMatch_AutoEnqueuesAnalysis_OnceWhenNoResult()
    {
        var queue = new SynchronizationAnalysisQueue(_syncDir);
        var kicks = 0;
        var store = new JsonSynchronizationStore(_syncDir, _ => { });
        var sync = new FilterSynchronizationService(
            store,
            warn: _ => { },
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        using var coordinator = NewCoordinator(sync: sync);
        coordinator.Start();

        Start(ItemA, "sess-1");
        Progress(ItemA, "sess-1", 1_000);
        Progress(ItemA, "sess-1", 65_000);

        Assert.Equal(1, queue.Counts().Total);
        Assert.Equal(1, kicks);
    }

    [Fact]
    public void PlaybackMatch_AutoEnqueue_SkippedWhenCurrentResultExists()
    {
        var queue = new SynchronizationAnalysisQueue(_syncDir);
        var kicks = 0;
        var store = new JsonSynchronizationStore(_syncDir, _ => { });
        var key = new SynchronizationKey(ItemA, string.Empty, string.Empty, "sync-filter", null);
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = ItemA.ToString("D"),
            MediaSourceId = string.Empty,
            EpisodeKey = string.Empty,
            FilterId = "sync-filter",
            RevisionId = null,
            Status = SynchronizationState.ConstantOffset,
            AlgorithmVersion = 1,
            SettingsVersion = 1
        });
        var sync = new FilterSynchronizationService(
            store,
            warn: _ => { },
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        using var coordinator = NewCoordinator(sync: sync);
        coordinator.Start();

        Start(ItemA, "sess-1");

        Assert.Equal(0, queue.Counts().Total);
        Assert.Equal(0, kicks);
        Assert.NotNull(store.GetResult(key));
    }

    [Fact]
    public void PlaybackMatch_AutoEnqueue_SkippedWhenAutoAnalyzeOnMatchFalse()
    {
        var queue = new SynchronizationAnalysisQueue(_syncDir);
        var kicks = 0;
        var store = new JsonSynchronizationStore(_syncDir, _ => { });
        store.SaveSettings(new SynchronizationSettings { AutoAnalyzeOnMatch = false }.Clamp());
        var sync = new FilterSynchronizationService(
            store,
            warn: _ => { },
            analysisQueue: queue,
            analysisTaskKicker: () => kicks++);
        using var coordinator = NewCoordinator(sync: sync);
        coordinator.Start();

        Start(ItemA, "sess-1");

        Assert.Equal(0, queue.Counts().Total);
        Assert.Equal(0, kicks);
    }

    [Fact]
    public void PlaybackMatch_CallsTryEnqueueForPlayback_OncePerSession()
    {
        var counting = new CountingSyncService(NewSyncService());
        using var coordinator = NewCoordinator(sync: counting);
        coordinator.Start();

        Start(ItemA, "sess-1");
        Progress(ItemA, "sess-1", 1_000);
        Progress(ItemA, "sess-1", 65_000);

        Assert.Equal(1, counting.EnqueueCalls);
    }

    private sealed class FakeAdapter : IPlaybackCommandAdapter
    {
        public List<string> Mutes { get; } = new();
        public List<string> Unmutes { get; } = new();
        public List<long> Seeks { get; } = new();

        public void ExecuteMute(string sessionId) => Mutes.Add(sessionId);
        public void ExecuteUnmute(string sessionId) => Unmutes.Add(sessionId);
        public void ExecuteSeek(string sessionId, long targetMs) => Seeks.Add(targetMs);
    }

    private sealed class CountingSyncService : IFilterSynchronizationService
    {
        public CountingSyncService(IFilterSynchronizationService inner) => Inner = inner;

        public IFilterSynchronizationService Inner { get; }

        public int Calls { get; private set; }

        public int EnqueueCalls { get; private set; }

        public SynchronizationSettings Settings => Inner.Settings;

        public SynchronizationApplication ApplyForPlayback(SyncContext context, FilterDocument timeline)
        {
            Calls++;
            return Inner.ApplyForPlayback(context, timeline);
        }

        public void TryEnqueueForPlayback(
            SyncContext context, FilterDocument timeline, string? episodeKey, FilterDocument document)
        {
            EnqueueCalls++;
        }

        public ManualTimingAdjustment SetManualOffset(SynchronizationKey key, long offsetMs, long? localRuntimeMs, string fileIdentity) =>
            Inner.SetManualOffset(key, offsetMs, localRuntimeMs, fileIdentity);

        public bool ResetManualOffset(SynchronizationKey key) => Inner.ResetManualOffset(key);

        public ManualTimingAdjustment SetDisabled(SynchronizationKey key, bool disabled, long? localRuntimeMs, string fileIdentity) =>
            Inner.SetDisabled(key, disabled, localRuntimeMs, fileIdentity);

        public SynchronizationResult? GetResult(SynchronizationKey key) => Inner.GetResult(key);

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) => Inner.GetManual(key);

        public IReadOnlyList<SynchronizationResult> ListResults() => Inner.ListResults();

        public IReadOnlyList<ManualTimingAdjustment> ListManual() => Inner.ListManual();

        public Task<SynchronizationResult> AnalyzeAsync(
            SynchronizationKey key, Guid itemId, long? runtimeMs, CancellationToken cancellationToken = default) =>
            Inner.AnalyzeAsync(key, itemId, runtimeMs, cancellationToken);

        public Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key) => Inner.ApproveAsync(key);

        public bool Invalidate(SynchronizationKey key) => Inner.Invalidate(key);
    }

    private sealed class ThrowingSyncService : IFilterSynchronizationService
    {
        public SynchronizationSettings Settings => new();

        public SynchronizationApplication ApplyForPlayback(SyncContext context, FilterDocument timeline) =>
            throw new InvalidOperationException("boom");

        public ManualTimingAdjustment SetManualOffset(SynchronizationKey key, long offsetMs, long? localRuntimeMs, string fileIdentity) =>
            throw new InvalidOperationException("boom");

        public bool ResetManualOffset(SynchronizationKey key) => throw new InvalidOperationException("boom");

        public ManualTimingAdjustment SetDisabled(SynchronizationKey key, bool disabled, long? localRuntimeMs, string fileIdentity) =>
            throw new InvalidOperationException("boom");

        public SynchronizationResult? GetResult(SynchronizationKey key) => throw new InvalidOperationException("boom");

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) => throw new InvalidOperationException("boom");

        public IReadOnlyList<SynchronizationResult> ListResults() => throw new InvalidOperationException("boom");

        public IReadOnlyList<ManualTimingAdjustment> ListManual() => throw new InvalidOperationException("boom");

        public Task<SynchronizationResult> AnalyzeAsync(
            SynchronizationKey key, Guid itemId, long? runtimeMs, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("boom");

        public Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key) =>
            throw new InvalidOperationException("boom");

        public bool Invalidate(SynchronizationKey key) => throw new InvalidOperationException("boom");
    }
}
