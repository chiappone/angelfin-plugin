using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis;

/// <summary>
/// Coverage-gate fixtures for spec §6.3/§7: 15% warning / 50% hard cap of
/// runtime, evaluated at draft time. Boundaries are inclusive (≥).
/// </summary>
public sealed class DraftCoverageGatesTests
{
    private const long RuntimeMs = 100_000;

    private static FilterEntry Skip(long startMs, long endMs, string category = "violence") => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = "skip",
        Category = category,
        Severity = 3,
    };

    private static FilterEntry Mute(long startMs, long endMs) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = "mute",
        Category = "language",
        Severity = 3,
    };

    [Fact]
    public void NoEntries_ZeroCoverage_NoMessages()
    {
        var decision = DraftCoverageGates.Evaluate([], RuntimeMs);

        Assert.Equal(0.0, decision.SkipCoverage);
        Assert.False(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        Assert.Empty(decision.Messages);
    }

    [Fact]
    public void JustBelow15Percent_DoesNotTrip()
    {
        // 14_999 / 100_000 = 0.14999
        var decision = DraftCoverageGates.Evaluate([Skip(0, 14_999)], RuntimeMs);

        Assert.Equal(0.14999, decision.SkipCoverage, precision: 5);
        Assert.False(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        Assert.Empty(decision.Messages);
    }

    [Fact]
    public void Exactly15Percent_TripsWarningOnly()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 15_000)], RuntimeMs);

        Assert.Equal(0.15, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        var message = Assert.Single(decision.Messages);
        Assert.Contains("15%", message);
    }

    [Fact]
    public void BetweenThresholds_TripsWarningOnly()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 22_500)], RuntimeMs);

        Assert.Equal(0.225, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        Assert.Single(decision.Messages);
    }

    [Fact]
    public void Exactly50Percent_TripsBoth()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 50_000)], RuntimeMs);

        Assert.Equal(0.50, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.True(decision.ExceedsHardCap);
        Assert.Equal(2, decision.Messages.Count);
        Assert.Contains("15%", decision.Messages[0]);
        Assert.Contains("50%", decision.Messages[1]);
    }

    [Fact]
    public void Above30PercentBelow50Percent_TripsWarningOnly()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 45_000)], RuntimeMs);

        Assert.Equal(0.45, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        Assert.Single(decision.Messages);
    }

    [Fact]
    public void Above50Percent_TripsBoth()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 60_000)], RuntimeMs);

        Assert.Equal(0.60, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.True(decision.ExceedsHardCap);
    }

    [Fact]
    public void MultipleSkips_SumIntoCoverage()
    {
        var decision = DraftCoverageGates.Evaluate(
            [Skip(0, 10_000), Skip(20_000, 25_000), Skip(60_000, 70_000)], RuntimeMs);

        // 10_000 + 5_000 + 10_000 = 25_000 → 25%.
        Assert.Equal(0.25, decision.SkipCoverage, precision: 10);
        Assert.True(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
    }

    [Fact]
    public void MuteEntries_DoNotCountTowardSkipCoverage()
    {
        var decision = DraftCoverageGates.Evaluate(
            [Mute(0, 50_000), Skip(60_000, 70_000)], RuntimeMs);

        Assert.Equal(0.10, decision.SkipCoverage, precision: 10);
        Assert.False(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
    }

    [Fact]
    public void NonSkipUnknownAction_DoesNotCount()
    {
        var weird = new FilterEntry
        {
            StartMs = 0,
            EndMs = 50_000,
            RecommendedAction = "fade",
            Category = "misc",
            Severity = 2,
        };

        var decision = DraftCoverageGates.Evaluate([weird], RuntimeMs);

        Assert.Equal(0.0, decision.SkipCoverage);
    }

    [Fact]
    public void ZeroRuntime_DoesNotTrip_AndReportsZero()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 90_000)], 0);

        Assert.Equal(0.0, decision.SkipCoverage);
        Assert.False(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
        Assert.Single(decision.Messages);
    }

    [Fact]
    public void NegativeRuntime_DoesNotTrip()
    {
        var decision = DraftCoverageGates.Evaluate([Skip(0, 90_000)], -5_000);

        Assert.Equal(0.0, decision.SkipCoverage);
        Assert.False(decision.ExceedsWarning);
        Assert.False(decision.ExceedsHardCap);
    }

    [Fact]
    public void NegativeDurationEntry_ClampsToZero()
    {
        var malformed = new FilterEntry
        {
            StartMs = 50_000,
            EndMs = 10_000, // inverted interval
            RecommendedAction = "skip",
            Category = "violence",
            Severity = 3,
        };

        var decision = DraftCoverageGates.Evaluate([malformed], RuntimeMs);

        Assert.Equal(0.0, decision.SkipCoverage);
        Assert.False(decision.ExceedsWarning);
    }

    [Fact]
    public void Thresholds_MatchSharedConstants()
    {
        Assert.Equal(0.15, AngelFin.Plugin.Generation.Pipeline.CoverageGateDecision.WarningThreshold);
        Assert.Equal(0.50, AngelFin.Plugin.Generation.Pipeline.CoverageGateDecision.HardCapThreshold);
    }
}
