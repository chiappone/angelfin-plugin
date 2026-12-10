using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Enforcement;

/// <summary>One enforcement activity event (PLG-025 ACTIVITY section).</summary>
public sealed record ActivityEvent
{
    public required DateTimeOffset TimestampUtc { get; init; }

    /// <summary>MUTE, UNMUTE or SKIP.</summary>
    public required string EventType { get; init; }

    public required string SessionId { get; init; }

    /// <summary>Filter/work title the interval came from (no sensitive data).</summary>
    public string? ItemTitle { get; init; }

    /// <summary>Playback position (ms) at which the event fired, when known.</summary>
    public long? PositionMs { get; init; }

    /// <summary>Report-only sessions log intents that were NOT executed.</summary>
    public bool ReportOnly { get; init; }
}

/// <summary>
/// PLG-025: in-memory ring buffer (last 200 events) of enforcement events,
/// written by the <see cref="Execution.PlaybackEnforcementCoordinator"/> on
/// every MUTE/UNMUTE/SKIP and rendered by the management dashboard. No keys,
/// tokens or user names are recorded.
/// </summary>
public sealed class ActivityLog
{
    public const int Capacity = 200;

    /// <summary>Shared instance used by the coordinator and the dashboard.</summary>
    public static ActivityLog Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Queue<ActivityEvent> _events = new(Capacity);

    public void Record(ActivityEvent @event)
    {
        lock (_lock)
        {
            if (_events.Count == Capacity)
            {
                _events.Dequeue();
            }

            _events.Enqueue(@event);
        }
    }

    /// <summary>Most recent events last; optionally filtered per session.</summary>
    public IReadOnlyList<ActivityEvent> Recent(int count = Capacity, string? sessionId = null)
    {
        lock (_lock)
        {
            IEnumerable<ActivityEvent> source = _events;
            if (!string.IsNullOrEmpty(sessionId))
            {
                source = source.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal));
            }

            // TakeLast applies AFTER the session filter, so "last N events per
            // session" counts that session's events only.
            return source.TakeLast(Math.Max(0, count)).ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _events.Clear();
        }
    }
}
