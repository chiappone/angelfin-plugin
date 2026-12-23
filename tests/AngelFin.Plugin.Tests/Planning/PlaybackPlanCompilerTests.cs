using System;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Planning;

namespace AngelFin.Plugin.Tests.Planning;

public class PlaybackPlanCompilerTests
{
    private static FilterDocument Doc(params FilterEntry[] entries)
    {
        return new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt_test",
            Edition = new EditionInfo { RuntimeMs = 600_000 }, // 10 min
            Entries = entries.ToList()
        };
    }

    private static FilterEntry Entry(
        long startMs,
        long endMs,
        string action = "mute",
        string category = "language",
        int severity = 3,
        bool? reviewed = true,
        string? subcategory = null)
    {
        return new FilterEntry
        {
            StartMs = startMs,
            EndMs = endMs,
            RecommendedAction = action,
            Category = category,
            Subcategory = subcategory,
            Severity = severity,
            Provenance = new ProvenanceInfo { Source = "test", Reviewed = reviewed }
        };
    }

    [Fact]
    public void CategoryToggle_DisabledCategoryDropped_SubstancesDefaultFalse()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, category: "language"),
            Entry(20_000, 25_000, category: "substances")));

        // language stays (enabled by default), substances dropped (default false)
        var mute = Assert.Single(plan.MuteIntervals);
        Assert.Equal(10_000, mute.StartMs);
        Assert.Empty(plan.SkipIntervals);
    }

    [Fact]
    public void CategoryToggle_AllEntriesInDisabledCategory_ProduceNoOpPlan()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(20_000, 25_000, category: "substances")));

        Assert.Empty(plan.MuteIntervals);
        Assert.Empty(plan.SkipIntervals);
    }

    [Fact]
    public void CategoryToggle_ExplicitEnable_OverridesDefault()
    {
        var prefs = new FilterPreferences
        {
            Categories = new CategoryToggles { Substances = true }
        };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(20_000, 25_000, category: "substances")), prefs);

        Assert.Single(plan.MuteIntervals);
    }

    [Fact]
    public void SeverityFloor_DropsEntriesBelowThreshold()
    {
        var prefs = new FilterPreferences { MinSeverity = 3 };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, severity: 2),
            Entry(20_000, 22_000, severity: 3),
            Entry(30_000, 32_000, severity: 5)), prefs);

        Assert.Equal(2, plan.MuteIntervals.Count);
        Assert.DoesNotContain(plan.MuteIntervals, i => i.StartMs == 10_000);
    }

    [Fact]
    public void OnlyReviewed_DropsUnreviewedEntries()
    {
        var prefs = new FilterPreferences { OnlyReviewed = true };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, reviewed: false),
            Entry(20_000, 22_000, reviewed: true),
            Entry(30_000, 32_000, reviewed: null)), prefs);

        Assert.Single(plan.MuteIntervals);
        Assert.Equal(20_000, plan.MuteIntervals[0].StartMs);
    }

    [Fact]
    public void OnlyReviewed_False_KeepsUnreviewed()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, reviewed: false)));

        Assert.Single(plan.MuteIntervals);
    }

    [Fact]
    public void ActionOverride_ByCategory_RemapsAction()
    {
        var prefs = new FilterPreferences
        {
            ActionOverrides = new System.Collections.Generic.Dictionary<string, string>
            {
                ["sexNudity"] = "mute"
            }
        };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, action: "skip", category: "sexNudity")), prefs);

        Assert.Single(plan.MuteIntervals);
        Assert.Empty(plan.SkipIntervals);
    }

    [Fact]
    public void ActionOverride_BySubcategory_TakesPrecedenceOverCategory()
    {
        var prefs = new FilterPreferences
        {
            ActionOverrides = new System.Collections.Generic.Dictionary<string, string>
            {
                ["violence"] = "mute",
                ["violence/graphic"] = "skip"
            }
        };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, category: "violence", subcategory: "graphic"),
            Entry(20_000, 22_000, category: "violence", subcategory: "mild")), prefs);

        Assert.Single(plan.MuteIntervals);  // mild violence → category override
        Assert.Single(plan.SkipIntervals);  // graphic violence → subcategory override
    }

    [Fact]
    public void Override_None_DropsEntry()
    {
        var prefs = new FilterPreferences
        {
            ActionOverrides = new System.Collections.Generic.Dictionary<string, string>
            {
                ["misc"] = "none"
            }
        };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 12_000, category: "misc")), prefs);

        Assert.Empty(plan.MuteIntervals);
    }

    [Fact]
    public void OverlapMerge_TouchingAndOverlappingSameActionIntervalsUnify()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 20_000),
            Entry(20_000, 30_000),   // touching
            Entry(28_000, 40_000))); // overlapping

        Assert.Single(plan.MuteIntervals);
        Assert.Equal(10_000, plan.MuteIntervals[0].StartMs);
        Assert.Equal(40_000, plan.MuteIntervals[0].EndMs);
    }

    [Fact]
    public void SkipPrecedence_MuteOverlappingSkip_IsSplitAroundSkip()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 50_000, action: "mute"),
            Entry(20_000, 30_000, action: "skip")));

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal((20_000, 30_000), (skip.StartMs, skip.EndMs));

        Assert.Equal(2, plan.MuteIntervals.Count);
        Assert.Equal((10_000, 20_000), (plan.MuteIntervals[0].StartMs, plan.MuteIntervals[0].EndMs));
        Assert.Equal((30_000, 50_000), (plan.MuteIntervals[1].StartMs, plan.MuteIntervals[1].EndMs));
    }

    [Fact]
    public void SkipPrecedence_MuteFullyInsideSkip_Dropped()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 60_000, action: "skip"),
            Entry(20_000, 30_000, action: "mute")));

        Assert.Single(plan.SkipIntervals);
        Assert.Empty(plan.MuteIntervals);
    }

    [Fact]
    public void PaddingMetadata_ClampedToRuntime()
    {
        // Late entry: 599_900 + 200 tail exceeds the 600_000 runtime → clamped.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(598_000, 599_900, action: "mute"),
            Entry(500, 1_500, action: "mute")));

        var late = plan.MuteIntervals.Single(i => i.StartMs == 598_000);
        Assert.Equal(596_500, late.PaddedStartMs); // start − 1500
        Assert.Equal(600_000, late.PaddedEndMs);   // end + 200 clamped to runtime

        var early = plan.MuteIntervals.Single(i => i.StartMs == 500);
        Assert.Equal(0, early.PaddedStartMs);      // start − 1500 clamped to 0
        Assert.Equal(1_700, early.PaddedEndMs);
    }

    [Fact]
    public void SkipPaddingMetadata_UsesSkipLeadAndLanding()
    {
        var prefs = new FilterPreferences { SkipLeadMs = 800, SkipLandingMs = 500 };
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(10_000, 20_000, action: "skip")), prefs);

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal((9_200, 20_500), (skip.PaddedStartMs, skip.PaddedEndMs));
    }

    [Fact]
    public void CumulativeSkipWarning_AtFifteenPercent()
    {
        // 100_000 ms of skips over a 600_000 ms runtime ≈ 16.7% > 15%.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 100_000, action: "skip")));

        Assert.Contains(plan.Warnings, w => w.Contains("skip", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SkipHardCap_ExcessEntriesDroppedWithWarning()
    {
        // 200_000 + 150_000 = 350_000 / 600_000 ≈ 58.3% > 50% cap. Both
        // overlap nothing, so the later one is dropped to fit the 300_000 ms budget.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 200_000, action: "skip"),
            Entry(250_000, 400_000, action: "skip")));

        Assert.Single(plan.SkipIntervals);
        Assert.Equal((0, 200_000), (plan.SkipIntervals[0].StartMs, plan.SkipIntervals[0].EndMs));
        Assert.Contains(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("50%", plan.Warnings.Single(w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void SkipHardCap_OverlappingCuesKeepEarliestWithinBudget()
    {
        // Cues 0–200k and 50–250k overlap → union 250k; adding 350–420k gives
        // 320k / 600k ≈ 53.3% > 50%. Budget 300k keeps the first two cues
        // (merged span 0–250k) and drops the third.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 200_000, action: "skip"),
            Entry(50_000, 250_000, action: "skip"),
            Entry(350_000, 420_000, action: "skip")));

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal((0, 250_000), (skip.StartMs, skip.EndMs));
        Assert.Contains(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SkipCap_ExactlyFiftyPercent_IsKept_NoHardCapWarning()
    {
        // 300_000 / 600_000 = exactly 50% → at the boundary, not over the cap.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 300_000, action: "skip")));

        var skip = Assert.Single(plan.SkipIntervals);
        Assert.Equal((0, 300_000), (skip.StartMs, skip.EndMs));
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Warnings, w => w.Contains("warning threshold", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SkipCap_BelowFiftyPercent_ZeroCuesDropped()
    {
        // 4 × 40_000 = 160_000 / 600_000 ≈ 26.7% (was over the old 30% cap
        // when clustered, but the unclustered union is what counts).
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 40_000, action: "skip"),
            Entry(100_000, 140_000, action: "skip"),
            Entry(200_000, 240_000, action: "skip"),
            Entry(500_000, 540_000, action: "skip")));

        Assert.Equal(4, plan.SkipIntervals.Count);
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClusterAfterCap_DenseCues_CapUsesUnclusteredUnion_AllBlocksMax120s()
    {
        // 20 dense same-category cues: 8s of skip every 10s from 0 to 200s.
        // Raw union = 160_000 ms / 600_000 = 26.7% (under 50% → zero drops),
        // while the clustered span (~200s) would have been 33% under the old
        // pre-cluster cap basis. Clustering is applied AFTER the cap and no
        // block may exceed 120s.
        var entries = Enumerable.Range(0, 20)
            .Select(i => Entry(i * 10_000, i * 10_000 + 8_000, action: "skip", category: "sexNudity"))
            .ToArray();
        var prefs = new FilterPreferences { ClusterSkipGapMs = 60_000 };
        var plan = new PlaybackPlanCompiler().Compile(
            Doc(entries),
            prefs,
            new PlaybackPlanCompileOptions { ClusterSkipGapMs = prefs.ClusterSkipGapMs });

        Assert.DoesNotContain(plan.Warnings, w => w.Contains("hard cap", StringComparison.OrdinalIgnoreCase));
        Assert.True(plan.SkipIntervals.Count >= 2);
        Assert.All(plan.SkipIntervals, i =>
        {
            Assert.True(i.EndMs - i.StartMs <= Clustering.MaxBlockSpanMs,
                $"block span {i.EndMs - i.StartMs} exceeds 120000 ms");
        });
        // The union of the clustered blocks still covers every cue's range.
        Assert.Equal(entries[0].StartMs, plan.SkipIntervals[0].StartMs);
        Assert.Equal(entries[^1].EndMs, plan.SkipIntervals[^1].EndMs);
    }

    [Fact]
    public void MuteCap_ExcessMutesDroppedWithWarning()
    {
        // 100_000 + 100_000 = 200_000 / 600_000 ≈ 33% > 30%.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 100_000, action: "mute"),
            Entry(200_000, 300_000, action: "mute")));

        Assert.Single(plan.MuteIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("mute duration exceeded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CapsEvaluatedOnUnion_AfterSkipPrecedenceSplitting()
    {
        // A skip splits the mute; the mute union drops below the cap so no
        // mute-cap warning fires even though raw annotation durations exceed it.
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(0, 200_000, action: "mute"),
            Entry(50_000, 150_000, action: "skip")));

        Assert.DoesNotContain(plan.MuteIntervals, m => m.StartMs >= 50_000 && m.EndMs <= 150_000);
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("mute duration exceeded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OversizedEntry_TrimmedWithWarning()
    {
        // 700_000 ms single interval exceeds the 600_000 ms limit (§7).
        // Runtime is large enough that the mute cap does not interfere.
        var doc = Doc(Entry(0, 700_000, action: "mute"));
        doc.Edition.RuntimeMs = 5_000_000;
        var plan = new PlaybackPlanCompiler().Compile(doc);

        var mute = Assert.Single(plan.MuteIntervals);
        Assert.Equal(600_000, mute.EndMs);
        Assert.Contains(plan.Warnings, w => w.Contains("trimmed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InvalidEntry_DroppedWithWarning()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc(
            Entry(50_000, 50_000))); // empty range

        Assert.Empty(plan.MuteIntervals);
        Assert.Contains(plan.Warnings, w => w.Contains("invalid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EmptyDocument_ProducesNoOpPlan()
    {
        var plan = new PlaybackPlanCompiler().Compile(Doc());

        Assert.Empty(plan.MuteIntervals);
        Assert.Empty(plan.SkipIntervals);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void ZeroRuntime_SkipsCapChecks_ButKeepsPadding()
    {
        var doc = Doc(Entry(10_000, 20_000));
        doc.Edition.RuntimeMs = 0;
        var plan = new PlaybackPlanCompiler().Compile(doc);

        var mute = Assert.Single(plan.MuteIntervals);
        Assert.Equal(8_500, mute.PaddedStartMs);
        Assert.Equal(20_200, mute.PaddedEndMs);
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("cap", StringComparison.OrdinalIgnoreCase));
    }
}
