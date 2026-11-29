using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Session;

namespace AngelFin.Plugin.Tests.Session;

/// <summary>PLG-042: per-session lifecycle state machine over dispatcher events.</summary>
public class SessionLifecycleManagerTests
{
    private static SessionSnapshot Snapshot(
        SessionEventType type,
        string sessionId = "sess-1",
        bool? isPaused = null,
        bool? playedToCompletion = null) => new()
    {
        EventType = type,
        SessionId = sessionId,
        ItemId = Guid.NewGuid(),
        IsPaused = isPaused,
        PlayedToCompletion = playedToCompletion,
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Start_Active_Paused_Resume_Active()
    {
        var manager = new SessionLifecycleManager();

        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        Assert.Equal(SessionLifecycleState.Active, manager.GetState("sess-1"));

        manager.Observe(Snapshot(SessionEventType.PlaybackProgress, isPaused: true));
        Assert.Equal(SessionLifecycleState.Paused, manager.GetState("sess-1"));

        manager.Observe(Snapshot(SessionEventType.PlaybackProgress, isPaused: false));
        Assert.Equal(SessionLifecycleState.Active, manager.GetState("sess-1"));
    }

    [Fact]
    public void ProgressWithoutStart_TreatedAsActive()
    {
        var manager = new SessionLifecycleManager();
        manager.Observe(Snapshot(SessionEventType.PlaybackProgress));

        Assert.Equal(SessionLifecycleState.Active, manager.GetState("sess-1"));
    }

    [Fact]
    public void Stop_TransitionsToStopped_RaisesTeardownExactlyOnce()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<(string, SessionLifecycleState)>();
        manager.SessionTornDown += (id, state) => tornDown.Add((id, state));

        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: false));

        Assert.Equal(SessionLifecycleState.Stopped, manager.GetState("sess-1"));
        Assert.Equal(new[] { ("sess-1", SessionLifecycleState.Stopped) }, tornDown);
    }

    [Fact]
    public void PlayedToCompletion_TransitionsToEnded()
    {
        var manager = new SessionLifecycleManager();
        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped, playedToCompletion: true));

        Assert.Equal(SessionLifecycleState.Ended, manager.GetState("sess-1"));
    }

    [Fact]
    public void DoubleStop_IsIdempotent_NoSecondTeardown()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<string>();
        manager.SessionTornDown += (id, _) => tornDown.Add(id);

        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped)); // duplicate stop event

        Assert.Single(tornDown);
        Assert.Equal(SessionLifecycleState.Stopped, manager.GetState("sess-1"));
    }

    [Fact]
    public void ProgressAfterTerminal_IsIgnored()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<string>();
        manager.SessionTornDown += (id, _) => tornDown.Add(id);

        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped));
        manager.Observe(Snapshot(SessionEventType.PlaybackProgress));

        Assert.Equal(SessionLifecycleState.Stopped, manager.GetState("sess-1"));
        Assert.Single(tornDown);
    }

    [Fact]
    public void RestartAfterStop_TransitionsBackToActive_AndCanStopAgain()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<string>();
        manager.SessionTornDown += (id, _) => tornDown.Add(id);

        manager.Observe(Snapshot(SessionEventType.PlaybackStart));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped));
        manager.Observe(Snapshot(SessionEventType.PlaybackStart)); // next session, same id
        Assert.Equal(SessionLifecycleState.Active, manager.GetState("sess-1"));

        manager.Observe(Snapshot(SessionEventType.PlaybackStopped));
        Assert.Equal(2, tornDown.Count); // teardown fires once per session epoch
    }

    [Fact]
    public void TearDownAll_TransitionsEveryActiveSession_StopsTerminalUnouched()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<string>();
        manager.SessionTornDown += (id, _) => tornDown.Add(id);

        manager.Observe(Snapshot(SessionEventType.PlaybackStart, "a"));
        manager.Observe(Snapshot(SessionEventType.PlaybackStart, "b"));
        manager.Observe(Snapshot(SessionEventType.PlaybackProgress, "c", isPaused: true));
        manager.Observe(Snapshot(SessionEventType.PlaybackStart, "d"));
        manager.Observe(Snapshot(SessionEventType.PlaybackStopped, "d")); // already terminal

        var transitions = manager.TearDownAll("plugin unloaded");

        Assert.Equal(3, transitions.Count); // a, b, c — d already terminal
        // d was torn down by its own stop event; a, b, c by teardown-all.
        Assert.Equal(new[] { "a", "b", "c", "d" }, tornDown.OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(
            new[] { "a", "b", "c" },
            id => Assert.Equal(SessionLifecycleState.Stopped, manager.GetState(id)));
        Assert.Equal(SessionLifecycleState.Stopped, manager.GetState("d"));
    }

    [Fact]
    public void TearDownAll_IsIdempotent()
    {
        var manager = new SessionLifecycleManager();
        var tornDown = new List<string>();
        manager.SessionTornDown += (id, _) => tornDown.Add(id);

        manager.Observe(Snapshot(SessionEventType.PlaybackStart, "a"));
        manager.TearDownAll("plugin unloaded");
        manager.TearDownAll("plugin unloaded again");

        Assert.Single(tornDown);
    }
}
