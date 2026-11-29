using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;
using Xunit;

namespace AngelFin.Plugin.Tests.Enforcement;

/// <summary>PLG-033: coverage statuses + status line rules.</summary>
public class CoverageStatusServiceTests
{
    private static FilterDocument Document(CoverageInfo? coverage, string? revisionId = "rev-7") => new()
    {
        FilterId = "f1",
        RevisionId = revisionId,
        Coverage = coverage
    };

    private readonly CoverageStatusService _service = new();

    [Theory]
    [InlineData(null, CoverageStatusService.CoverageState.NotAnalyzed)]
    [InlineData("", CoverageStatusService.CoverageState.NotAnalyzed)]
    [InlineData("weird", CoverageStatusService.CoverageState.NotAnalyzed)]
    [InlineData("partial", CoverageStatusService.CoverageState.Partial)]
    [InlineData("Complete", CoverageStatusService.CoverageState.Complete)]
    [InlineData("full", CoverageStatusService.CoverageState.Complete)]
    public void Evaluate_MapsCoverageValues(string? raw, CoverageStatusService.CoverageState expected)
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Language = raw }), "enforce");

        Assert.Equal(expected, report.Categories.Single(c => c.Category == "language").State);
    }

    [Fact]
    public void Evaluate_NullCoverage_AllNotAnalyzed()
    {
        var report = _service.Evaluate(Document(null), "enforce");

        Assert.All(report.Categories, c => Assert.Equal(
            CoverageStatusService.CoverageState.NotAnalyzed, c.State));
    }

    [Fact]
    public void StatusLine_Enforce_CompleteAndPartial_Format()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Language = "complete", SexNudity = "partial" }),
            "enforce");

        Assert.Contains("AngelFin: enforcing", report.StatusLine);
        Assert.Contains("language: complete", report.StatusLine);
        Assert.Contains("sexNudity: partial", report.StatusLine);
        Assert.Contains("revision: rev-7", report.StatusLine);
    }

    [Fact]
    public void StatusLine_ReportOnly_NeverClaimsFilteringSucceeded()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Language = "complete" }),
            "report-only");

        Assert.Contains("report-only", report.StatusLine);
        Assert.Contains("no filtering actions are being executed", report.StatusLine);
    }

    [Fact]
    public void StatusLine_Notify_NeverClaimsFilteringSucceeded()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Language = "complete" }),
            "notify");

        Assert.Contains("no filtering actions are being executed", report.StatusLine);
    }

    [Fact]
    public void StatusLine_NotAnalyzedButEnabled_SaysNoFilteringApplied()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Violence = "complete" }),
            "enforce");

        Assert.Contains("language: not analyzed — NO filtering applied for this category",
            report.StatusLine);
    }

    [Fact]
    public void StatusLine_NotAnalyzedAndDisabled_NotesDisabled()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo()),
            "enforce",
            new CategoryToggles { Substances = false });

        Assert.Contains("substances: not analyzed (disabled in preferences)",
            report.StatusLine);
    }

    [Fact]
    public void Evaluate_ReportsEnabledFlags()
    {
        var report = _service.Evaluate(
            Document(new CoverageInfo { Language = "complete" }),
            "enforce",
            new CategoryToggles { Substances = false });

        Assert.False(report.Categories.Single(c => c.Category == "substances").EnabledInPrefs);
        Assert.True(report.Categories.Single(c => c.Category == "language").EnabledInPrefs);
        Assert.Equal("rev-7", report.RevisionId);
    }
}

/// <summary>PLG-034: §7 sanity caps final pass — padding clamps, union math, caps, forward-only.</summary>
public class SanityCapServiceTests
{
    private static PlanInterval Interval(long start, long end, long paddedStart, long paddedEnd) => new()
    {
        StartMs = start,
        EndMs = end,
        PaddedStartMs = paddedStart,
        PaddedEndMs = paddedEnd
    };

    private static PlaybackPlan Plan(
        PlanInterval[]? mutes = null, PlanInterval[]? skips = null) => new()
    {
        MuteIntervals = mutes ?? Array.Empty<PlanInterval>(),
        SkipIntervals = skips ?? Array.Empty<PlanInterval>(),
        Warnings = new[] { "original" }
    };

    private readonly SanityCapService _service = new();

    [Fact]
    public void Clamp_NegativePadding_ToZero()
    {
        var plan = _service.Apply(
            Plan(skips: new[] { Interval(1000, 2000, -500, 2500) }), 60_000);

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal(0, skip.PaddedStartMs);
        Assert.Equal(2500, skip.PaddedEndMs);
    }

    [Fact]
    public void Clamp_PaddingBeyondRuntime_ToRuntime()
    {
        var plan = _service.Apply(
            Plan(skips: new[] { Interval(59_000, 59_500, 58_200, 65_000) }), 60_000);

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal(60_000, skip.PaddedEndMs);
    }

    [Fact]
    public void Clamp_ZeroRuntime_LeavesPaddingUnclamped()
    {
        var plan = _service.Apply(
            Plan(skips: new[] { Interval(1000, 2000, 500, 9000) }), 0);

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal(9000, skip.PaddedEndMs);
    }

    [Fact]
    public void UnionMath_OverlappingIntervals_NotDoubleCounted()
    {
        // Two overlapping padded skips 0–5000 and 3000–8000 → disjoint union
        // 0–5000 + 5000–8000 = 8000. Runtime 20_000 → fraction 0.40 > 0.30 hard
        // cap → only the first 6000ms fits: the 0–5000 entry is kept, 5000–8000
        // is dropped with a warning.
        var plan = _service.Apply(
            Plan(skips: new[]
            {
                Interval(0, 5000, 0, 5000),
                Interval(3000, 8000, 3000, 8000)
            }),
            20_000);

        var kept = Assert.Single(plan.SkipIntervals);
        Assert.Equal(0, kept.PaddedStartMs);
        Assert.Equal(5000, kept.PaddedEndMs);
        Assert.Contains(plan.Warnings, w => w.Contains("hard cap"));
    }

    [Fact]
    public void UnionMath_ClusteredOverlaps_AtWarningThreshold()
    {
        // Overlapping spans union to exactly 1500ms of 10_000 → 15% → warning, kept.
        var plan = _service.Apply(
            Plan(skips: new[]
            {
                Interval(0, 1000, 0, 1000),
                Interval(500, 2000, 500, 2000)
            }),
            10_000,
            new SanityCapService.Options { SkipWarning = 0.15, SkipHardCap = 0.30, MuteCap = 0.30 });

        Assert.Equal(2, plan.SkipIntervals.Count);
        Assert.Contains(plan.Warnings, w => w.Contains("warning threshold"));
    }

    [Fact]
    public void SkipHardCap_DropsLatestEntries_KeepsUnderCap()
    {
        // Runtime 10_000, cap 3000ms. Intervals 0–2000, 3000–5000, 6000–9000 (3000ms).
        // Greedy keeps 0–2000 (2000) + 3000–5000 (2000 → 4000 > 3000, dropped)
        // then 6000–9000 (3000 → union 5000 > 3000, dropped)... wait:
        // order: 2000 ok; 2000+2000=4000 > 3000 dropped; 2000+3000=5000 > 3000 dropped.
        var plan = _service.Apply(
            Plan(skips: new[]
            {
                Interval(0, 2000, 0, 2000),
                Interval(3000, 5000, 3000, 5000),
                Interval(6000, 9000, 6000, 9000)
            }),
            10_000);

        var kept = Assert.Single(plan.SkipIntervals);
        Assert.Equal(0, kept.PaddedStartMs);
        Assert.Contains(plan.Warnings, w => w.Contains("hard cap"));
    }

    [Fact]
    public void SkipCap_ExactlyAtBoundary_NotDropped()
    {
        // Union 3000 of 10_000 = exactly 30% → not over the cap.
        var plan = _service.Apply(
            Plan(skips: new[] { Interval(0, 3000, 0, 3000) }), 10_000);

        Assert.Single(plan.SkipIntervals);
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("hard cap"));
    }

    [Fact]
    public void MuteCap_DropsBeyondCap()
    {
        // Mute union 4000 of 10_000 = 40% > 30% → keep first 3000ms only.
        var plan = _service.Apply(
            Plan(mutes: new[]
            {
                Interval(0, 3000, 0, 3000),
                Interval(5000, 6000, 5000, 6000)
            }),
            10_000);

        var kept = Assert.Single(plan.MuteIntervals);
        Assert.Equal(0, kept.PaddedStartMs);
        Assert.Contains(plan.Warnings, w => w.Contains("mute duration exceeded"));
    }

    [Fact]
    public void ForwardOnly_OverlappingPaddedSkips_ClippedInTimeOrder()
    {
        // Second interval starts (padded) before the first ends → clipped.
        var plan = _service.Apply(
            Plan(skips: new[]
            {
                Interval(5000, 6000, 5000, 7000),
                Interval(6500, 8000, 6500, 8500)
            }),
            60_000);

        Assert.Equal(2, plan.SkipIntervals.Count);
        Assert.True(plan.SkipIntervals[0].PaddedEndMs <= plan.SkipIntervals[1].PaddedStartMs);
    }

    [Fact]
    public void ForwardOnly_ContainedInterval_Dropped()
    {
        var plan = _service.Apply(
            Plan(skips: new[]
            {
                Interval(5000, 9000, 5000, 9000),
                Interval(6000, 7000, 6000, 7000)
            }),
            60_000);

        var kept = Assert.Single(plan.SkipIntervals);
        Assert.Equal(5000, kept.PaddedStartMs);
    }

    [Fact]
    public void Apply_KeepsOriginalWarnings_AndAppends()
    {
        var plan = _service.Apply(Plan(), 60_000);

        Assert.Contains("original", plan.Warnings);
    }

    [Fact]
    public void Apply_CustomMuteCap()
    {
        var plan = _service.Apply(
            Plan(mutes: new[] { Interval(0, 2000, 0, 2000) }),
            10_000,
            new SanityCapService.Options { MuteCap = 0.10 });

        Assert.Empty(plan.MuteIntervals);
    }

    [Fact]
    public void Apply_IsIdempotent()
    {
        var input = Plan(
            mutes: new[] { Interval(0, 3000, -100, 3500) },
            skips: new[]
            {
                Interval(5000, 6000, 5000, 7000),
                Interval(6500, 8000, 6500, 8500)
            });

        var once = _service.Apply(input, 60_000);
        var twice = _service.Apply(once, 60_000);

        Assert.Equal(once.MuteIntervals, twice.MuteIntervals);
        Assert.Equal(once.SkipIntervals, twice.SkipIntervals);
    }
}
