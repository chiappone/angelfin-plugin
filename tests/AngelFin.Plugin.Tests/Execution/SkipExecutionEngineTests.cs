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

    // ---- BUG 1: manual-seek grace period ----

    [Fact]
    public void UserSeekIntoBlock_SuppressesFire_DuringGrace_AndWhileInside()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        // User seeks into the middle of the block.
        engine.OnUserSeek(75_000);

        // Inside grace: no fire even though the position is in the trigger window.
        Assert.Null(engine.Evaluate(75_000));

        // After grace expires, still inside the block: no fire (user chose to be there).
        time.AdvanceSeconds(11);
        Assert.Null(engine.Evaluate(75_500));
        Assert.Equal(0, engine.FiredCount);
    }

    [Fact]
    public void UserSeekNearBlockStart_WithinLeadWindow_IsSuppressed()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(Scene.StartMs - 100); // inside the lead window
        time.AdvanceSeconds(11);

        Assert.Null(engine.Evaluate(Scene.StartMs - 50));
        Assert.Null(engine.Evaluate(Scene.StartMs + 1_000));
        Assert.Equal(0, engine.FiredCount);
    }

    [Fact]
    public void UserSeekBeforeBlock_BlockStillFires_OnEntryAfterGrace()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        // User seeks backward to well before the block.
        engine.OnUserSeek(30_000);

        // During grace: even the lead window does not fire.
        time.AdvanceSeconds(5);
        Assert.Null(engine.Evaluate(Scene.StartMs - 800));

        // After grace: playhead reaches the lead window → fires as normal (M5 semantics).
        time.AdvanceSeconds(6);
        var seek = engine.Evaluate(Scene.StartMs - 500);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void LandedSuppression_Clears_WhenPlayheadExitsBlock()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);

        // Playhead exits past the target: landed-suppression drops...
        engine.OnPositionReport(Scene.EndMs + 500);

        // ...and a backward re-arm re-enables the block (a later user seek backward
        // before the block re-arms it; a NEW user seek landing inside re-suppresses).
        engine.OnPositionReport(Scene.StartMs - 2_000);
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
    }

    [Fact]
    public void UserSeek_DoesNotAffectOtherBlocks_Ahead()
    {
        var time = new FakeTimeProvider();
        var second = new SkipInterval(120_000, 130_000, "violence");
        var engine = new SkipExecutionEngine([Scene, second], new SkipExecutionEngineOptions(), time);

        // User seeks into the first block; the second block is untouched.
        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);

        var seek = engine.Evaluate(120_500);
        Assert.NotNull(seek);
        Assert.Equal(130_500, seek!.TargetMs);
    }

    [Fact]
    public void Stop_ClearsGraceAndLandedSuppression()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);
        engine.Stop();

        var seek = engine.Evaluate(75_000);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void LandedBlock_SuppressesOnlyContainingBlock_UntilExit()
    {
        var second = new SkipInterval(120_000, 130_000, "violence");
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene, second], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000); // inside A
        time.AdvanceSeconds(11);

        Assert.Null(engine.Evaluate(75_000));     // A suppressed
        var seek = engine.Evaluate(120_500);      // B unaffected
        Assert.NotNull(seek);
        Assert.Equal(130_500, seek!.TargetMs);
    }

    [Fact]
    public void LandedBlock_SuppressionClears_WhenSeekingBackBeforeBlock()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000); // lands inside A → A suppressed
        time.AdvanceSeconds(11);
        Assert.Null(engine.Evaluate(75_000));

        // A new user seek backwards before A clears the landed suppression and
        // starts a fresh grace window.
        engine.OnUserSeek(30_000);
        engine.OnPositionReport(30_000);
        time.AdvanceSeconds(11);

        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void LandedBlock_SuppressionClears_WhenReportDropsBelowWindow()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);
        Assert.Null(engine.Evaluate(75_000));

        // A fresh report before start − lead clears suppression without a
        // separate OnUserSeek call.
        engine.OnPositionReport(Scene.StartMs - 801);
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void LandedBlock_SuppressionClears_WhenReportPassesEnd()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);
        Assert.Null(engine.Evaluate(75_000));

        engine.OnPositionReport(Scene.EndMs + 500);
        engine.OnPositionReport(Scene.StartMs - 2_000);
        var seek = engine.Evaluate(Scene.StartMs - 800);
        Assert.NotNull(seek);
        Assert.Equal(Scene.EndMs + 500, seek!.TargetMs);
    }

    [Fact]
    public void LandedBlock_StillSuppressed_WhileInsideWindowAfterGrace()
    {
        var time = new FakeTimeProvider();
        var engine = new SkipExecutionEngine([Scene], new SkipExecutionEngineOptions(), time);

        engine.OnUserSeek(75_000);
        time.AdvanceSeconds(11);

        // Position reports still inside the block window keep the suppression.
        engine.OnPositionReport(Scene.StartMs - 100);
        Assert.Null(engine.Evaluate(Scene.StartMs - 100));

        engine.OnPositionReport(Scene.EndMs + 499);
        Assert.Null(engine.Evaluate(Scene.EndMs + 499));
    }
}
