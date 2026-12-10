using System;
using System.Linq;
using AngelFin.Plugin.Enforcement;

namespace AngelFin.Plugin.Tests.Enforcement;

/// <summary>
/// PLG-025 acceptance: the activity log retains the last N events (ring
/// buffer, 200 capacity) and events are queryable per session — the dashboard
/// ACTIVITY section reads from this log, so retention and session filtering
/// must hold without any live playback session.
/// </summary>
public class ActivityLogTests : IDisposable
{
    private readonly ActivityLog _log = new();

    public void Dispose() => ActivityLog.Shared.Clear();

    private static ActivityEvent Ev(int i, string sessionId = "sess-1") => new()
    {
        TimestampUtc = DateTimeOffset.UtcNow.AddSeconds(i),
        EventType = i % 2 == 0 ? "MUTE" : "SKIP",
        SessionId = sessionId,
        ItemTitle = $"Title {i}",
        PositionMs = i * 1_000,
        ReportOnly = false
    };

    [Fact]
    public void RetainsLastNEvents_EvictingOldest_AtCapacity()
    {
        for (var i = 0; i < ActivityLog.Capacity + 5; i++)
        {
            _log.Record(Ev(i));
        }

        var recent = _log.Recent();
        Assert.Equal(ActivityLog.Capacity, recent.Count);
        Assert.Equal(5L, recent[0].PositionMs / 1_000); // first 5 evicted
        Assert.Equal(ActivityLog.Capacity + 4L, recent[^1].PositionMs / 1_000); // newest last
    }

    [Fact]
    public void Recent_Count_ReturnsOnlyTheLastCountEvents()
    {
        for (var i = 0; i < 10; i++)
        {
            _log.Record(Ev(i));
        }

        var recent = _log.Recent(3);
        Assert.Equal(new long[] { 7_000, 8_000, 9_000 }, recent.Select(e => e.PositionMs!.Value));
    }

    [Fact]
    public void Recent_SessionFilter_ReturnsOnlyThatSessionsEvents()
    {
        for (var i = 0; i < 6; i++)
        {
            _log.Record(Ev(i, sessionId: i % 2 == 0 ? "sess-a" : "sess-b"));
        }

        var a = _log.Recent(sessionId: "sess-a");
        var b = _log.Recent(sessionId: "sess-b");

        Assert.Equal(new long[] { 0, 2_000, 4_000 }, a.Select(e => e.PositionMs!.Value));
        Assert.Equal(new long[] { 1_000, 3_000, 5_000 }, b.Select(e => e.PositionMs!.Value));
        Assert.All(a, e => Assert.Equal("sess-a", e.SessionId));
        Assert.All(b, e => Assert.Equal("sess-b", e.SessionId));
    }

    [Fact]
    public void Recent_SessionFilter_PlusCount_AppliesBothConstraints()
    {
        for (var i = 0; i < 6; i++)
        {
            _log.Record(Ev(i, sessionId: "sess-a"));
        }

        _log.Record(Ev(100, sessionId: "sess-b"));

        var recent = _log.Recent(2, "sess-a");
        Assert.Equal(new long[] { 4_000, 5_000 }, recent.Select(e => e.PositionMs!.Value));
    }

    [Fact]
    public void Clear_RemovesAllEvents()
    {
        _log.Record(Ev(0));
        _log.Record(Ev(1, "sess-2"));
        _log.Clear();

        Assert.Empty(_log.Recent());
        Assert.Empty(_log.Recent(sessionId: "sess-2"));
    }

    [Fact]
    public void Shared_LogRecordsFromCoordinatorPath_AndPerSessionViewWorks()
    {
        // Exercises the same shared instance the coordinator + dashboard use.
        ActivityLog.Shared.Clear();
        ActivityLog.Shared.Record(Ev(1, "shared-sess"));
        ActivityLog.Shared.Record(Ev(2, "other-sess"));

        Assert.Single(ActivityLog.Shared.Recent(sessionId: "shared-sess"));
        Assert.Equal(2, ActivityLog.Shared.Recent().Count);
    }
}
