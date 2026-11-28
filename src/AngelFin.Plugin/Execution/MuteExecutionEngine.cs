using System;
using System.Collections.Generic;
using System.Linq;

namespace AngelFin.Plugin.Execution;

/// <summary>Command intents the Jellyfin adapter (PLG-012) will execute.</summary>
public enum MuteCommandIntent
{
    Mute,
    Unmute
}

/// <summary>Raised when the engine wants the adapter to mute or unmute the session.</summary>
public sealed record MuteCommandEventArgs
{
    public required MuteCommandIntent Intent { get; init; }

    /// <summary>The mute interval whose window triggered (or released) the command.</summary>
    public required long IntervalStartMs { get; init; }
    public required long IntervalEndMs { get; init; }
}

/// <summary>Mute padding preferences (spec §4 defaults).</summary>
public sealed record MutePreferences
{
    public long MuteLeadMs { get; init; } = 1500;
    public long MuteTailMs { get; init; } = 200;
}

/// <summary>A normalized mute interval (already preference-compiled).</summary>
public sealed record MuteInterval
{
    public required long StartMs { get; init; }
    public required long EndMs { get; init; }
}

/// <summary>
/// Mute execution engine (PLG-011, spec §5.3 / §4). Pure and unit-testable:
/// it raises command intents; the Jellyfin adapter executes them later.
///
/// Ground-truth mute state follows the watcher's pattern:
/// - <c>mutedByUs</c>: the plugin issued the mute — only then may we unmute;
/// - <c>userWasMuted</c>: the user was already muted before our window —
///   we never unmute a mute we did not issue;
/// - a user manual unmute mid-segment (client reports unmuted while
///   mutedByUs) is respected for that segment: we do not re-mute for the
///   remainder of any interval currently covered.
///
/// One engine instance per session. Call <see cref="Evaluate"/> on clock
/// updates (position in milliseconds; null when the clock is invalid),
/// <see cref="OnClientMuteStateChanged"/> when the client reports mute
/// state, and <see cref="Reset"/> on stop/seek/session end — Reset raises
/// UnmuteNeeded if the plugin owns an outstanding mute (reconciliation).
/// </summary>
public sealed class MuteExecutionEngine
{
    private readonly IReadOnlyList<MuteInterval> _intervals;
    private readonly MutePreferences _prefs;

    // Padded windows, clamped at zero on the leading edge.
    private readonly List<(long WindowStartMs, long WindowEndMs, MuteInterval Interval)> _windows = new();

    private readonly HashSet<MuteInterval> _manuallyUnmuted = new(ReferenceEqualityComparer.Instance);

    /// <summary>True while the plugin has an outstanding mute command.</summary>
    public bool MutedByUs { get; private set; }

    /// <summary>True when the user was already muted before our window (observable state).</summary>
    public bool UserWasMuted { get; private set; }

    /// <summary>Commands issued since the last reset (diagnostics/tests).</summary>
    public IReadOnlyList<MuteCommandEventArgs> IssuedCommands => _issuedCommands;
    private readonly List<MuteCommandEventArgs> _issuedCommands = new();

    /// <summary>Raised when the adapter should mute/unmute the session.</summary>
    public event EventHandler<MuteCommandEventArgs>? CommandRequested;

    public MuteExecutionEngine(
        IEnumerable<MuteInterval> muteIntervals,
        MutePreferences? preferences = null)
    {
        ArgumentNullException.ThrowIfNull(muteIntervals);
        _intervals = muteIntervals.ToList();
        _prefs = preferences ?? new MutePreferences();

        foreach (var interval in _intervals)
        {
            _windows.Add((
                Math.Max(0, interval.StartMs - _prefs.MuteLeadMs),
                interval.EndMs + _prefs.MuteTailMs,
                interval));
        }
    }

    /// <summary>
    /// Re-evaluate mute state against the estimated playback position.
    /// <paramref name="positionMs"/> is null when the clock is invalid
    /// (no anchor, paused with unknown position, invalidated after stop/seek) —
    /// in that case the engine holds state and raises nothing.
    /// </summary>
    public void Evaluate(long? positionMs)
    {
        if (positionMs is not long position)
        {
            return;
        }

        var covered = _windows.Where(w => position >= w.WindowStartMs && position < w.WindowEndMs).ToList();
        TrackCovered(covered);

        if (covered.Count == 0)
        {
            _lastCoveredIntervals.Clear();
            if (MutedByUs)
            {
                // Exited all mute windows — release the plugin-owned mute.
                MutedByUs = false;
                Raise(MuteCommandIntent.Unmute, _lastMutedInterval);
            }

            return;
        }

        _lastMutedInterval = covered[0].Interval;

        if (MutedByUs || UserWasMuted)
        {
            return; // already inaudible; overlapping mutes stay one continuous mute
        }

        if (covered.Any(w => _manuallyUnmuted.Contains(w.Interval)))
        {
            // User manually unmuted during this segment — respect it (documented
            // choice): no re-muting for the remainder of the covered interval(s).
            return;
        }

        MutedByUs = true;
        Raise(MuteCommandIntent.Mute, covered[0].Interval);
    }

    /// <summary>
    /// Feed observable client mute state (e.g. session IsMuted when available).
    /// - unmuted reported while <see cref="MutedByUs"/> → user manual unmute:
    ///   we stand down for the covered segment(s) and stop claiming our mute;
    /// - muted reported while we did not mute → <see cref="UserWasMuted"/>;
    /// - unmuted reported while only <see cref="UserWasMuted"/> → cleared.
    /// </summary>
    public void OnClientMuteStateChanged(bool? isMuted)
    {
        if (isMuted is not bool muted)
        {
            return;
        }

        if (!muted && MutedByUs)
        {
            // Manual unmute mid-mute: never fight the user. Mark every interval
            // currently covered as manually unmuted for the rest of the segment.
            MutedByUs = false;
            foreach (var interval in _lastCoveredIntervals)
            {
                _manuallyUnmuted.Add(interval);
            }
        }
        else if (muted && !MutedByUs)
        {
            UserWasMuted = true;
        }
        else if (!muted && !MutedByUs && UserWasMuted)
        {
            UserWasMuted = false;
        }
    }

    /// <summary>
    /// Cancel/reset on stop, seek or session end. If the plugin owns an
    /// outstanding mute, raises UnmuteNeeded for reconciliation; clears
    /// segment-scoped state (manual unmute memory, last interval).
    /// </summary>
    public void Reset()
    {
        if (MutedByUs)
        {
            MutedByUs = false;
            Raise(MuteCommandIntent.Unmute, _lastMutedInterval);
        }

        _manuallyUnmuted.Clear();
        _lastCoveredIntervals.Clear();
        _lastMutedInterval = null;
    }

    private MuteInterval? _lastMutedInterval;
    private readonly List<MuteInterval> _lastCoveredIntervals = new();

    private void Raise(MuteCommandIntent intent, MuteInterval? interval)
    {
        var intervalOrDefault = interval ?? new MuteInterval { StartMs = 0, EndMs = 0 };
        var args = new MuteCommandEventArgs
        {
            Intent = intent,
            IntervalStartMs = intervalOrDefault.StartMs,
            IntervalEndMs = intervalOrDefault.EndMs
        };
        _issuedCommands.Add(args);
        CommandRequested?.Invoke(this, args);
    }

    private void TrackCovered(List<(long WindowStartMs, long WindowEndMs, MuteInterval Interval)> covered)
    {
        _lastCoveredIntervals.Clear();
        _lastCoveredIntervals.AddRange(covered.Select(w => w.Interval));
    }
}
