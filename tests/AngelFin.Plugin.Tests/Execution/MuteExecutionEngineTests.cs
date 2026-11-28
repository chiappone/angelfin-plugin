using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Execution;

namespace AngelFin.Plugin.Tests.Execution;

public class MuteExecutionEngineTests
{
    private static MuteInterval Interval(long startMs, long endMs) => new() { StartMs = startMs, EndMs = endMs };

    private static List<MuteCommandEventArgs> Capture(MuteExecutionEngine engine)
    {
        var commands = new List<MuteCommandEventArgs>();
        engine.CommandRequested += (_, e) => commands.Add(e);
        return commands;
    }

    [Fact]
    public void LeadPadding_MutesBeforeStart_AndUnmutesAfterTail()
    {
        // Interval 60_000–65_000, lead 1500, tail 200 → window 58_500–65_200.
        var engine = new MuteExecutionEngine(
            new[] { Interval(60_000, 65_000) },
            new MutePreferences { MuteLeadMs = 1500, MuteTailMs = 200 });
        var commands = Capture(engine);

        engine.Evaluate(58_499);
        Assert.Empty(commands);

        engine.Evaluate(58_500); // lead boundary (inclusive)
        Assert.Single(commands);
        Assert.Equal(MuteCommandIntent.Mute, commands[0].Intent);
        Assert.True(engine.MutedByUs);

        engine.Evaluate(62_000); // inside — no duplicate mute
        Assert.Single(commands);

        engine.Evaluate(65_200); // tail boundary (exclusive end)
        Assert.Equal(2, commands.Count);
        Assert.Equal(MuteCommandIntent.Unmute, commands[1].Intent);
        Assert.False(engine.MutedByUs);

        engine.Evaluate(65_200); // stable — no repeated unmute
        Assert.Equal(2, commands.Count);
    }

    [Fact]
    public void OverlappingMutes_SingleMuteUntilLastEnds()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000), Interval(15_000, 30_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(10_000);
        Assert.Single(commands); // one mute for both overlapping windows

        engine.Evaluate(25_000); // past first interval's end, still in second
        Assert.Single(commands);

        engine.Evaluate(30_000); // past both
        Assert.Equal(2, commands.Count);
        Assert.Equal(MuteCommandIntent.Unmute, commands[1].Intent);
    }

    [Fact]
    public void UserWasMuted_NeverUnmutesMuteWeDidNotIssue()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.OnClientMuteStateChanged(true); // user already muted
        engine.Evaluate(15_000);               // our window: no command needed

        Assert.Empty(commands);
        Assert.False(engine.MutedByUs);
        Assert.True(engine.UserWasMuted);

        engine.Evaluate(25_000); // window exited — must NOT unmute the user's mute
        Assert.Empty(commands);
    }

    [Fact]
    public void UserManualMuteWhilePluginMuted_PluginMuteStatePreserved()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        Capture(engine);

        engine.Evaluate(15_000);
        Assert.True(engine.MutedByUs);

        // Client reports muted (may be user action on top of ours): we keep
        // ownership; on exit we still unmute because the mute started as ours.
        engine.OnClientMuteStateChanged(true);
        engine.Evaluate(25_000);

        Assert.False(engine.MutedByUs);
        Assert.False(engine.UserWasMuted);
    }

    [Fact]
    public void ManualUnmuteMidSegment_StopsReMutingForThatSegment()
    {
        // Documented choice (PLG-011): once the user manually unmutes during a
        // mute window, the plugin respects it and does not re-mute for the
        // remainder of that segment.
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 30_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(15_000);
        Assert.Equal(MuteCommandIntent.Mute, commands.Single().Intent);

        engine.OnClientMuteStateChanged(false); // user manually unmuted
        Assert.False(engine.MutedByUs);

        engine.Evaluate(20_000); // still inside the window — no re-mute
        Assert.Single(commands);

        engine.Evaluate(35_000); // exit — no spurious unmute (already unmuted)
        Assert.Single(commands);
    }

    [Fact]
    public void ManualUnmute_EarlierSegment_DoesNotAffectNextSegment()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000), Interval(40_000, 50_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(15_000);
        engine.OnClientMuteStateChanged(false); // manual unmute in segment 1
        engine.Evaluate(25_000);                // exit segment 1
        engine.Evaluate(45_000);                // next segment: mute again

        Assert.Equal(2, commands.Count);
        Assert.All(commands, c => Assert.Equal(MuteCommandIntent.Mute, c.Intent));
    }

    [Fact]
    public void InvalidClockPosition_HoldsStateAndRaisesNothing()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(null);   // invalid clock before any mute
        Assert.Empty(commands);

        engine.Evaluate(15_000);
        engine.Evaluate(null);   // invalid mid-mute: hold, do not release
        Assert.Single(commands);
        Assert.True(engine.MutedByUs);
    }

    [Fact]
    public void Reset_OnStop_ReconcilesPluginOwnedMute()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(15_000);
        engine.Reset();

        Assert.Equal(2, commands.Count);
        Assert.Equal(MuteCommandIntent.Unmute, commands[1].Intent);
        Assert.False(engine.MutedByUs);
    }

    [Fact]
    public void Reset_AfterManualUnmute_DoesNotDoubleUnmute()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(15_000);
        engine.OnClientMuteStateChanged(false); // user unmuted; ownership released
        engine.Reset();                          // stop reconciliation

        Assert.Single(commands);
    }

    [Fact]
    public void Reset_ClearsManualUnmuteMemory()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        var commands = Capture(engine);

        engine.Evaluate(15_000);
        engine.OnClientMuteStateChanged(false);
        engine.Reset();

        // Same engine reused after a seek backward (fresh session state).
        engine.Evaluate(15_000);
        Assert.Equal(2, commands.Count);
        Assert.Equal(MuteCommandIntent.Mute, commands[1].Intent);
        Assert.True(engine.MutedByUs);
    }

    [Fact]
    public void UserMuteState_ClearedWhenUserUnmutes()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(10_000, 20_000), Interval(40_000, 50_000) },
            new MutePreferences { MuteLeadMs = 0, MuteTailMs = 0 });
        Capture(engine);

        engine.OnClientMuteStateChanged(true);
        engine.Evaluate(15_000);   // user muted, no command
        engine.OnClientMuteStateChanged(false);
        engine.Evaluate(45_000);   // user no longer muted → plugin mutes

        Assert.True(engine.MutedByUs);
        Assert.False(engine.UserWasMuted);
    }

    [Fact]
    public void LeadClampedAtZero_ForIntervalNearStart()
    {
        var engine = new MuteExecutionEngine(
            new[] { Interval(500, 2_000) },
            new MutePreferences { MuteLeadMs = 1500, MuteTailMs = 200 });

        engine.Evaluate(0); // padded start clamps to 0, so position 0 is inside
        Assert.True(engine.MutedByUs);
    }
}
