using AngelFin.Plugin.Playback;

namespace AngelFin.Plugin.Tests.Playback;

/// <summary>1 tick = 100ns; 1 second = 10,000,000 ticks.</summary>
public static class Ticks
{
    public const long PerSecond = 10_000_000;
}

/// <summary>Manually-advanceable fake clock.</summary>
public sealed class FakeTimeProvider : ITimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow => _now;

    public void Advance(TimeSpan delta) => _now += delta;

    public void AdvanceSeconds(double seconds) => Advance(TimeSpan.FromSeconds(seconds));
}

public class PlaybackClockTests
{
    [Fact]
    public void NoReports_StateInvalid_EstimateIsNull()
    {
        var clock = new PlaybackClock();

        Assert.Equal(PlaybackClockState.Invalid, clock.State);
        Assert.Null(clock.EstimateTicks());
    }

    [Fact]
    public void RegularReportCadence_ExtrapolatesMonotonically()
    {
        // Simulates Moonfin's ~1s report cadence: reports lag real playback,
        // so between reports the clock advances with wall time (PLG-010).
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(0.5);
        Assert.Equal((long)(0.5 * Ticks.PerSecond), clock.EstimateTicks());

        time.AdvanceSeconds(0.5); // next report arrives at t=1s reporting 1s of playback
        clock.OnReport(Ticks.PerSecond, time.UtcNow);
        time.AdvanceSeconds(0.5);
        Assert.Equal((long)(1.5 * Ticks.PerSecond), clock.EstimateTicks());

        // Monotonicity: estimate never decreases while running.
        var prev = clock.EstimateTicks()!.Value;
        for (var i = 0; i < 5; i++)
        {
            time.AdvanceSeconds(0.1);
            var next = clock.EstimateTicks()!.Value;
            Assert.True(next >= prev);
            prev = next;
        }
    }

    [Fact]
    public void PauseMidInterval_StopsExtrapolation()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(0.5);
        clock.Pause();

        var pausedEstimate = clock.EstimateTicks();
        Assert.Equal(PlaybackClockState.Paused, clock.State);
        Assert.Equal((long)(0.5 * Ticks.PerSecond), pausedEstimate);

        time.AdvanceSeconds(10);
        Assert.Equal(pausedEstimate, clock.EstimateTicks());
    }

    [Fact]
    public void ResumeAfterPause_ReanchorsOnFreshReport()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(0.5);
        clock.Pause();
        time.AdvanceSeconds(5); // paused for a while
        clock.OnReport((long)(0.5 * Ticks.PerSecond), time.UtcNow); // client resumes and reports

        Assert.Equal(PlaybackClockState.Running, clock.State);
        time.AdvanceSeconds(1);
        Assert.Equal((long)(1.5 * Ticks.PerSecond), clock.EstimateTicks());
    }

    [Fact]
    public void PositionJump_IsDetectedAsSeek()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(1);
        Assert.Equal(Ticks.PerSecond, clock.EstimateTicks());

        // User seeks forward 60s; new report lands far from extrapolation.
        clock.OnReport(60 * Ticks.PerSecond, time.UtcNow);

        Assert.Equal(1, clock.SeekCount);
        Assert.Equal(60 * Ticks.PerSecond, clock.EstimateTicks()); // re-anchored, not blended
    }

    [Fact]
    public void SmallDrift_IsNotASeek()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(1);
        // 1.4s reported vs 1.0s extrapolated: drift of 0.4s < 2s tolerance.
        clock.OnReport((long)(1.4 * Ticks.PerSecond), time.UtcNow);

        Assert.Equal(0, clock.SeekCount);
    }

    [Fact]
    public void StaleReportGap_InhibitsSeekDetection_AndReanchors()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(new PlaybackClockOptions
        {
            StalenessThreshold = TimeSpan.FromSeconds(5)
        }, time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(30); // client stalled/buffered for 30s: gap far exceeds 5s threshold

        // Fresh report after a long gap re-anchors regardless of jump distance
        // (no meaningful extrapolation to compare against after staleness).
        clock.OnReport(45 * Ticks.PerSecond, time.UtcNow);

        Assert.Equal(PlaybackClockState.Running, clock.State);
        Assert.Equal(45 * Ticks.PerSecond, clock.EstimateTicks());
        Assert.Equal(0, clock.SeekCount); // not classified as a seek: state was stale
    }

    [Fact]
    public void OutOfOrderReport_IsTreatedAsBackwardSeek_EstimateNeverNegative()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(5 * Ticks.PerSecond, time.UtcNow);
        // Client reports an earlier position (backward seek): classified as a
        // seek and re-anchored; the estimate must never go negative while
        // extrapolating forward from the re-anchor.
        clock.OnReport(0, time.UtcNow);
        Assert.Equal(1, clock.SeekCount);
        Assert.Equal(PlaybackClockState.Running, clock.State);

        time.AdvanceSeconds(1);
        Assert.Equal(Ticks.PerSecond, clock.EstimateTicks());
    }

    [Fact]
    public void Invalidate_ClearsState()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        clock.Invalidate();

        Assert.Equal(PlaybackClockState.Invalid, clock.State);
        Assert.Null(clock.EstimateTicks());
        Assert.Null(clock.AnchorPositionTicks);
    }

    [Fact]
    public void CustomStalenessThreshold_IsRespected()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(new PlaybackClockOptions
        {
            StalenessThreshold = TimeSpan.FromSeconds(1)
        }, time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(2); // gap exceeds the tight 1s threshold

        // Re-anchor: report far ahead is accepted without seek classification.
        clock.OnReport(10 * Ticks.PerSecond, time.UtcNow);
        Assert.Equal(0, clock.SeekCount);
        Assert.Equal(10 * Ticks.PerSecond, clock.EstimateTicks());
    }

    [Fact]
    public void SeekWhilePaused_ThenFreshReport_ReanchorsWithoutSeekCount()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);

        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(1);
        clock.Pause();
        time.AdvanceSeconds(3);
        // Resume report lands at a position far from the paused one.
        clock.OnReport(90 * Ticks.PerSecond, time.UtcNow);

        Assert.Equal(0, clock.SeekCount); // paused-state jump is a resume, not a live seek
        Assert.Equal(PlaybackClockState.Running, clock.State);
    }
}
