namespace AngelFin.Plugin.Playback;

/// <summary>Time abstraction so the clock can be unit-tested with a fake timer.</summary>
public interface ITimeProvider
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemTimeProvider : ITimeProvider
{
    public static readonly SystemTimeProvider Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Clock state.</summary>
public enum PlaybackClockState
{
    /// <summary>No valid anchor yet (never reported, or invalidated).</summary>
    Invalid,

    /// <summary>Anchored to a fresh position report and extrapolating forward.</summary>
    Running,

    /// <summary>Paused: extrapolation stopped, last known position held.</summary>
    Paused
}

/// <summary>
/// Monotonic estimated playback clock (PLG-010, spec §5.3).
///
/// Moonfin reports progress roughly every second (i.e. the report itself lags
/// real playback by ~1s), so between reports the clock anchors to the latest
/// client-reported position and advances using elapsed wall time. Reports are
/// assumed to lag behind the wall clock by at most <see cref="Options.ReportLag"/>
/// plus transport delay; callers should pass the report's observation time.
///
/// Invalidation rules:
/// - pause: extrapolation stops, position held at last known value;
/// - seek: a fresh report whose position differs materially from the expected
///   position is treated as a seek (re-anchor, do not blend), including after
///   a paused or stale (> StalenessThreshold) gap — paused gaps compare
///   against the held anchor with no extrapolation, stale gaps clamp the
///   advance to StalenessThreshold so a same-position resume after an idle gap
///   is not flagged while a large jump still is;
/// - stale: a gap larger than <see cref="PlaybackClockOptions.StalenessThreshold"/>
///   since the last report clamps the expectation advance until a fresh report
///   arrives.
/// </summary>
public sealed class PlaybackClock
{
    private readonly ITimeProvider _time;

    public PlaybackClock(PlaybackClockOptions? options = null, ITimeProvider? time = null)
    {
        Options = options ?? new PlaybackClockOptions();
        _time = time ?? SystemTimeProvider.Instance;
    }

    public PlaybackClockOptions Options { get; }

    public PlaybackClockState State { get; private set; } = PlaybackClockState.Invalid;

    /// <summary>Last client-reported position in ticks.</summary>
    public long? AnchorPositionTicks { get; private set; }

    /// <summary>Wall time at which the anchor was (re-)established.</summary>
    public DateTimeOffset? AnchorTimeUtc { get; private set; }

    /// <summary>Wall time of the last accepted report (for staleness checks).</summary>
    public DateTimeOffset? LastReportTimeUtc { get; private set; }

    /// <summary>Number of seeks detected (diagnostics / tests).</summary>
    public int SeekCount { get; private set; }

    /// <summary>
    /// Current estimated position in ticks. Null when the clock is invalid
    /// (no anchor, stale, or invalidated after stop).
    /// </summary>
    public long? EstimateTicks()
    {
        if (State == PlaybackClockState.Invalid || AnchorPositionTicks is not long anchor || AnchorTimeUtc is not DateTimeOffset anchorTime)
        {
            return null;
        }

        if (State == PlaybackClockState.Paused)
        {
            return anchor;
        }

        var elapsed = _time.UtcNow - anchorTime;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var extrapolated = anchor + (long)(elapsed.Ticks * Options.Rate);
        return extrapolated >= 0 ? extrapolated : 0;
    }

    /// <summary>
    /// Feed a client position report. Detects seeks (position jumps, including
    /// after paused or stale gaps), handles resume after pause, and re-anchors
    /// on fresh reports after staleness.
    /// </summary>
    public void OnReport(long positionTicks, DateTimeOffset reportTimeUtc)
    {
        var wasPaused = State == PlaybackClockState.Paused;
        var hasAnchor = AnchorPositionTicks.HasValue && AnchorTimeUtc.HasValue;

        long? expected = null;
        long? fullElapsedExpected = null;
        var toleranceTicks = Options.SeekToleranceTicks;
        var staleGap = false;

        if (hasAnchor)
        {
            var prevAnchor = AnchorPositionTicks!.Value;
            var prevTime = AnchorTimeUtc!.Value;

            if (wasPaused)
            {
                // Held anchor position, no extrapolation: resuming at the same
                // position is not a seek, but a large jump (scrub while paused)
                // is classified as one.
                expected = prevAnchor;
            }
            else if (State == PlaybackClockState.Running)
            {
                var elapsed = reportTimeUtc - prevTime;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                fullElapsedExpected = prevAnchor + (long)(elapsed.Ticks * Options.Rate);

                if (elapsed > Options.StalenessThreshold)
                {
                    // Stale gap: clamp the advance used for the expectation to
                    // StalenessThreshold. The same slack widens the tolerance
                    // so a client resuming at the same position after an idle
                    // gap is NOT flagged as a seek, while a large jump IS.
                    var slack = (long)(Options.StalenessThreshold.Ticks * Options.Rate);
                    if (slack > toleranceTicks)
                    {
                        toleranceTicks = slack;
                    }

                    expected = prevAnchor + slack;
                    staleGap = true;
                }
                else
                {
                    expected = fullElapsedExpected;
                }
            }
        }

        var isSeek = expected is long exp
            && Math.Abs(positionTicks - exp) > toleranceTicks;

        // Continuous playback across a report gap (position advanced with wall
        // time) is normal, not a user seek — only a deviation from both the
        // clamped expectation and the full-elapsed expectation is a seek.
        if (isSeek
            && staleGap
            && fullElapsedExpected is long full
            && Math.Abs(positionTicks - full) <= Options.SeekToleranceTicks)
        {
            isSeek = false;
        }

        if (isSeek)
        {
            SeekCount++;
        }

        AnchorPositionTicks = positionTicks;
        AnchorTimeUtc = reportTimeUtc;
        LastReportTimeUtc = reportTimeUtc;

        // After a pause we assume playback resumed (a paused client that keeps
        // reporting the same position will keep re-anchoring harmlessly).
        State = PlaybackClockState.Running;
    }

    /// <summary>Stop extrapolating (client paused, buffering, or unreliable).</summary>
    public void Pause()
    {
        if (State == PlaybackClockState.Running && AnchorPositionTicks is long anchor && AnchorTimeUtc is DateTimeOffset anchorTime)
        {
            // Hold the extrapolated position at the moment of pause, so a later
            // estimate during pause reflects where the client actually was.
            var elapsed = _time.UtcNow - anchorTime;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            var held = anchor + (long)(elapsed.Ticks * Options.Rate);
            AnchorPositionTicks = held >= 0 ? held : 0;
            AnchorTimeUtc = _time.UtcNow;
        }

        if (State != PlaybackClockState.Invalid)
        {
            State = PlaybackClockState.Paused;
        }
    }

    /// <summary>Invalidate the anchor entirely (stop, session end, disconnect).</summary>
    public void Invalidate()
    {
        State = PlaybackClockState.Invalid;
        AnchorPositionTicks = null;
        AnchorTimeUtc = null;
        LastReportTimeUtc = null;
    }
}

/// <summary>Configuration for <see cref="PlaybackClock"/>.</summary>
public sealed class PlaybackClockOptions
{
    /// <summary>
    /// Reports older than this (measured between consecutive report times) are
    /// treated as stale and the anchor is reset on the next report. Moonfin
    /// reports ~every 1s, so 5s comfortably covers transport jitter.
    /// </summary>
    public TimeSpan StalenessThreshold { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How far a fresh report may deviate from the extrapolated position before
    /// it is classified as a seek rather than ordinary drift. Defaults to 2s
    /// of playback — comfortably above Moonfin's ~1s report lag.
    /// </summary>
    public long SeekToleranceTicks { get; set; } = TimeSpan.FromSeconds(2).Ticks;

    /// <summary>Extrapolation rate (1.0 = wall-clock speed; &lt;1 to compensate for report lag overshoot).</summary>
    public double Rate { get; set; } = 1.0;
}
