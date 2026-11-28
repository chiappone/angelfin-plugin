using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Tests.Execution;

using AngelFin.Plugin.Tests.Playback;

/// <summary>Tests for the PLG-013 skip execution engine (fake clock, pure).</summary>
public class SkipExecutionEngineTests
{
    private static readonly SkipInterval Scene = new(60_000, 90_000, "sexNudity");

    [Fact]
    public void FiresOnce_LeadBeforeStart_WithLandingTarget()
    {
        var engine = new SkipExecutionEngine([Scene]);

        // 400ms before the 800ms lead window opens: nothing.
        Assert.Null(engine.Evaluate(Scene.StartMs - 801));
        // Entering [start − 800, …]: fires, targeting end + 500.
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
        // Same position again (no report reconciled): no duplicate.
        Assert.Null(engine.Evaluate(Scene.StartMs - 799));
        Assert.Equal(1, engine.FiredCount);
    }

    [Fact]
    public void NoRefire_AfterPositionReportsNearLanding()
    {
        var engine = new SkipExecutionEngine([Scene]);
        Assert.NotNull(engine.Evaluate(Scene.StartMs - 800));

        // Client lands near end + 500; further reports must not re-seek.
        engine.OnPositionReport(Scene.EndMs + 500);
        Assert.False(engine.SeekInFlight);
        Assert.Null(engine.Evaluate(Scene.EndMs + 499));
        Assert.Null(engine.Evaluate(Scene.StartMs - 100));
        Assert.Equal(1, engine.FiredCount);
    }

    [Fact]
    public void SeekInFlight_SuppressesFurtherSeeks_UntilNextReport_EvenWithLag()
    {
        var engine = new SkipExecutionEngine(
        [
            Scene,
            new SkipInterval(120_000, 130_000, "violence")
        ]);

        Assert.NotNull(engine.Evaluate(Scene.StartMs - 800));

        // Clock extrapolates wildly past the second interval (lag scenario):
        // suppressed because the first seek is still in flight.
        Assert.Null(engine.Evaluate(120_500));
        Assert.True(engine.SeekInFlight);

        engine.OnPositionReport(Scene.EndMs + 500);
        Assert.False(engine.SeekInFlight);
        // Now the second interval can fire.
        var seek = engine.Evaluate(120_500);
        Assert.NotNull(seek);
        Assert.Equal(130_500, seek!.TargetMs);
    }

    [Fact]
    public void BackwardSeekBeyondStart_ReArmsInterval()
    {
        var engine = new SkipExecutionEngine([Scene]);
        Assert.NotNull(engine.Evaluate(Scene.StartMs - 800));
        engine.OnPositionReport(Scene.EndMs + 500);
        Assert.Equal(1, engine.FiredCount);

        // Deliberate backward seek well below start − (landing + lead).
        engine.OnPositionReport(Scene.StartMs - (500 + 800) - 1);
        Assert.Equal(0, engine.FiredCount);

        // Fires again on the next approach.
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
        Assert.Equal(1, engine.FiredCount);
    }

    [Fact]
    public void BackwardSeekWithinHysteresis_DoesNotReArm()
    {
        var engine = new SkipExecutionEngine([Scene]);
        Assert.NotNull(engine.Evaluate(Scene.StartMs - 800));
        engine.OnPositionReport(Scene.EndMs + 500);

        // Small jitter near start (inside landing + lead hysteresis): stays fired.
        engine.OnPositionReport(Scene.StartMs - 1_000);
        Assert.Equal(1, engine.FiredCount);
        Assert.Null(engine.Evaluate(Scene.StartMs - 100));
    }

    [Fact]
    public void Stop_CancelsPendingSeekIntent_AndResetsSessionState()
    {
        var engine = new SkipExecutionEngine([Scene]);
        Assert.NotNull(engine.Evaluate(Scene.StartMs - 800));
        Assert.True(engine.SeekInFlight);

        engine.Stop();
        Assert.False(engine.SeekInFlight);
        Assert.Equal(0, engine.FiredCount);

        // Fresh session state: the interval can fire again immediately.
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void Evaluate_WithPlaybackClock_UsesEstimate_AndIgnoresInvalidClock()
    {
        var time = new FakeTimeProvider();
        var clock = new PlaybackClock(time: time);
        var engine = new SkipExecutionEngine([Scene]);

        // Invalid clock: nothing fires.
        Assert.Null(engine.Evaluate(clock));

        // Anchor at t=0; after 60.4s of wall time the estimate is inside the lead window.
        clock.OnReport(0, time.UtcNow);
        time.AdvanceSeconds(60.4);
        var seek = engine.Evaluate(clock);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void IntervalAlreadyPastTarget_IsNeverSeeked()
    {
        var engine = new SkipExecutionEngine([Scene]);
        Assert.Null(engine.Evaluate(Scene.EndMs + 500));
        Assert.Null(engine.Evaluate(Scene.EndMs + 100_000));
        Assert.Equal(0, engine.FiredCount);
    }
}
