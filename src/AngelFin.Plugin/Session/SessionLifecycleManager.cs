using System;
using System.Collections.Generic;
using System.Linq;

namespace AngelFin.Plugin.Session;

/// <summary>Lifecycle state of one playback session (PLG-042, spec §5.3).</summary>
public enum SessionLifecycleState
{
    /// <summary>No state yet (never seen, or torn down before first event).</summary>
    None,

    /// <summary>Playback reported as running.</summary>
    Active,

    /// <summary>Client reported paused.</summary>
    Paused,

    /// <summary>Stopped before completion (user stop / quit).</summary>
    Stopped,

    /// <summary>Playback ran to completion (session end).</summary>
    Ended
}

/// <summary>A lifecycle state change for one session.</summary>
public sealed record LifecycleTransition(
    string SessionId,
    SessionLifecycleState From,
    SessionLifecycleState To,
    string? Reason = null);

/// <summary>
/// Per-session lifecycle state machine over dispatcher events (PLG-042, spec §5.3).
///
/// States: <c>Active</c> (playing) → <c>Paused</c> → <c>Stopped</c> | <c>Ended</c>.
///
/// Terminal semantics:
/// - a stop / session-end / quit transitions to <c>Stopped</c> or <c>Ended</c>
///   and raises <see cref="SessionTornDown"/> exactly once — subscribers cancel
///   pending seek intents, reconcile plugin-owned mutes, and clear per-session
///   fired-segment and clock state;
/// - a repeated terminal event for an already-terminal session is a no-op
///   (idempotent double-stop);
/// - <see cref="TearDownAll"/> (plugin disable/unload) tears down every
///   non-terminal session.
/// </summary>
public sealed class SessionLifecycleManager
{
    private readonly object _lock = new();
    private readonly Dictionary<string, SessionLifecycleState> _states = new(StringComparer.Ordinal);

    /// <summary>Raised on every state change (including terminal transitions).</summary>
    public event Action<LifecycleTransition>? Transitioned;

    /// <summary>
    /// Raised exactly once per session when it leaves the active lifecycle —
    /// on stop, session end, or plugin teardown-all. Never raised twice for
    /// the same session without an intervening active state.
    /// </summary>
    public event Action<string, SessionLifecycleState>? SessionTornDown;

    /// <summary>Current lifecycle state of a session (<see cref="SessionLifecycleState.None"/> when unknown).</summary>
    public SessionLifecycleState GetState(string sessionId)
    {
        lock (_lock)
        {
            return _states.TryGetValue(sessionId, out var state) ? state : SessionLifecycleState.None;
        }
    }

    /// <summary>Session ids currently tracked, with their states (diagnostics/tests).</summary>
    public IReadOnlyDictionary<string, SessionLifecycleState> States
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, SessionLifecycleState>(_states, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Feed a dispatcher snapshot through the state machine. Terminal events
    /// for already-terminal sessions are ignored (idempotent).
    /// </summary>
    public void Observe(SessionSnapshot snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        LifecycleTransition? transition = null;
        SessionLifecycleState tornDownTo = default;
        var raiseTeardown = false;

        lock (_lock)
        {
            var current = _states.TryGetValue(snapshot.SessionId, out var s)
                ? s
                : SessionLifecycleState.None;

            var isTerminal = current is SessionLifecycleState.Stopped or SessionLifecycleState.Ended;

            SessionLifecycleState next;
            switch (snapshot.EventType)
            {
                case SessionEventType.PlaybackStart:
                    next = SessionLifecycleState.Active;
                    break;
                case SessionEventType.PlaybackProgress:
                    if (snapshot.IsPaused == true)
                    {
                        next = SessionLifecycleState.Paused;
                    }
                    else if (current is SessionLifecycleState.Paused or SessionLifecycleState.Active)
                    {
                        next = SessionLifecycleState.Active; // resume / keep active
                    }
                    else if (current == SessionLifecycleState.None)
                    {
                        // Progress without a start (session already running at
                        // plugin start): treat as active.
                        next = SessionLifecycleState.Active;
                    }
                    else
                    {
                        return; // progress after terminal — ignore
                    }

                    break;
                case SessionEventType.PlaybackStopped:
                    if (isTerminal)
                    {
                        return; // double stop / end — idempotent no-op
                    }

                    next = snapshot.PlayedToCompletion == true
                        ? SessionLifecycleState.Ended
                        : SessionLifecycleState.Stopped;
                    break;
                default:
                    return;
            }

            if (next == current)
            {
                return;
            }

            _states[snapshot.SessionId] = next;
            transition = new LifecycleTransition(snapshot.SessionId, current, next);

            if (next is SessionLifecycleState.Stopped or SessionLifecycleState.Ended)
            {
                tornDownTo = next;
                raiseTeardown = true;
            }
        }

        Transitioned?.Invoke(transition);
        if (raiseTeardown)
        {
            SessionTornDown?.Invoke(snapshot.SessionId, tornDownTo);
        }
    }

    /// <summary>
    /// Plugin disable/unload: transition every non-terminal session to
    /// <c>Stopped</c> and raise <see cref="SessionTornDown"/> for each.
    /// Terminal sessions are left untouched. Returns the transitions applied.
    /// </summary>
    public IReadOnlyList<LifecycleTransition> TearDownAll(string reason)
    {
        List<(string Id, SessionLifecycleState From)> toTearDown = new();

        lock (_lock)
        {
            foreach (var (id, state) in _states)
            {
                if (state is not (SessionLifecycleState.Stopped or SessionLifecycleState.Ended))
                {
                    toTearDown.Add((id, state));
                }
            }
        }

        var transitions = new List<LifecycleTransition>();
        foreach (var (id, from) in toTearDown)
        {
            lock (_lock)
            {
                // Re-check under lock in case a terminal event raced us.
                if (_states.TryGetValue(id, out var now)
                    && now is SessionLifecycleState.Stopped or SessionLifecycleState.Ended)
                {
                    continue;
                }

                _states[id] = SessionLifecycleState.Stopped;
            }

            var transition = new LifecycleTransition(id, from, SessionLifecycleState.Stopped, reason);
            transitions.Add(transition);
            Transitioned?.Invoke(transition);
            SessionTornDown?.Invoke(id, SessionLifecycleState.Stopped);
        }

        return transitions;
    }
}
