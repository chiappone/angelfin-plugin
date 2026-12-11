using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis;

/// <summary>
/// Scene-merge fixtures hand-derived from legacy <c>mergeSkipEntries</c>
/// (AngelFinApp/src/lib/vision-classifier.ts) and spec §6.3.
/// </summary>
public sealed class SceneMergeServiceTests
{
    private readonly SceneMergeService _service = new();

    private static FilterEntry Entry(long startMs, long endMs, string action, string category,
        int severity = 3, string? label = "label") => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = action,
        Category = category,
        Severity = severity,
        Label = label,
    };

    [Fact]
    public void Gap_Exactly60000_Merges()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence"),
            Entry(70_000, 80_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(1, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(80_000, entry.EndMs);
    }

    [Fact]
    public void Gap_60001_DoesNotMerge()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence"),
            Entry(70_001, 80_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(0, result.MergedCount);
        Assert.Equal(2, result.Entries.Count);
    }

    [Fact]
    public void CustomGap_IsHonored()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence"),
            Entry(20_000, 30_000, "skip", "violence"),
        };

        var merged = _service.Merge(entries, mergeGapMs: 10_000);
        var unmerged = _service.Merge(entries, mergeGapMs: 9_999);

        Assert.Equal(1, merged.MergedCount);
        Assert.Equal(0, unmerged.MergedCount);
        Assert.Equal(2, unmerged.Entries.Count);
    }

    [Fact]
    public void CrossCategorySkips_NeverMerge()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "sexNudity"),
            Entry(15_000, 20_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(0, result.MergedCount);
        Assert.Equal(2, result.Entries.Count);
        Assert.Equal("sexNudity", result.Entries[0].Category);
        Assert.Equal("violence", result.Entries[1].Category);
    }

    [Fact]
    public void MuteEntries_NeverMerge()
    {
        var entries = new[]
        {
            Entry(0, 3_000, "mute", "language"),
            Entry(3_001, 6_000, "mute", "language"),
            Entry(6_002, 9_000, "mute", "language"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(0, result.MergedCount);
        Assert.Equal(3, result.Entries.Count);
        Assert.All(result.Entries, e => Assert.Equal("mute", e.RecommendedAction));
    }

    [Fact]
    public void MuteBetweenSkips_DoesNotBridgeThem()
    {
        // The mute is not a skip, so the two skips are compared directly:
        // gap 100_000 > 60_000 → no merge.
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence"),
            Entry(10_100, 13_000, "mute", "language"),
            Entry(110_100, 120_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(0, result.MergedCount);
        Assert.Equal(3, result.Entries.Count);
    }

    [Fact]
    public void MergedSpan_CoversFirstStartToLastEnd()
    {
        var entries = new[]
        {
            Entry(100_000, 110_000, "skip", "sexNudity"),
            Entry(130_000, 140_000, "skip", "sexNudity"),
            Entry(155_000, 160_000, "skip", "sexNudity"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(2, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(100_000, entry.StartMs);
        Assert.Equal(160_000, entry.EndMs);
    }

    [Fact]
    public void MergedSpan_EndIsMax_NotLastEntryEnd()
    {
        // Second entry is fully contained in the first: merged end stays 50_000.
        var entries = new[]
        {
            Entry(0, 50_000, "skip", "violence"),
            Entry(10_000, 20_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(1, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(50_000, entry.EndMs);
    }

    [Fact]
    public void MergedSeverity_IsMaximum()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence", severity: 2),
            Entry(20_000, 30_000, "skip", "violence", severity: 5),
            Entry(40_000, 50_000, "skip", "violence", severity: 3),
        };

        var result = _service.Merge(entries);

        Assert.Equal(5, Assert.Single(result.Entries).Severity);
    }

    [Fact]
    public void MergedLabel_ConcatenatesWithPlus()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence", label: "Fight A"),
            Entry(20_000, 30_000, "skip", "violence", label: "Fight B"),
        };

        var result = _service.Merge(entries);

        Assert.Equal("Fight A + Fight B", Assert.Single(result.Entries).Label);
    }

    [Fact]
    public void MergedLabel_StripsSingleReviewMarker()
    {
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "sexNudity", label: "[REVIEW] Bed scene"),
            Entry(20_000, 30_000, "skip", "sexNudity", label: "[REVIEW] Shower scene"),
        };

        var result = _service.Merge(entries);

        // TS replaces only the FIRST '[REVIEW] ' occurrence of the incoming label.
        Assert.Equal("[REVIEW] Bed scene + Shower scene", Assert.Single(result.Entries).Label);
    }

    [Fact]
    public void MergedLabel_LongCombination_FallsBackToCueCount()
    {
        var longA = new string('a', 80);
        var longB = new string('b', 80); // combined length 80 + 3 + 80 > 120
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence", label: longA),
            Entry(20_000, 30_000, "skip", "violence", label: longB),
        };

        var result = _service.Merge(entries);

        Assert.Equal(1, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal($"{longA} (+1 cues)", entry.Label);
    }

    [Fact]
    public void Output_IsSortedByStartMs_IncludingMutes()
    {
        var entries = new[]
        {
            Entry(90_000, 100_000, "skip", "violence"),
            Entry(0, 5_000, "mute", "language"),
            Entry(30_000, 40_000, "skip", "sexNudity"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(0, result.MergedCount);
        Assert.Equal(new long[] { 0, 30_000, 90_000 }, result.Entries.Select(e => e.StartMs).ToArray());
        Assert.Equal("mute", result.Entries[0].RecommendedAction);
    }

    [Fact]
    public void UnorderedSkips_AreSortedBeforeMerging()
    {
        var entries = new[]
        {
            Entry(40_000, 50_000, "skip", "violence"),
            Entry(0, 10_000, "skip", "violence"),
            Entry(20_000, 30_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(2, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(50_000, entry.EndMs);
    }

    [Fact]
    public void OverlappingSkips_NegativeGap_Merge()
    {
        var entries = new[]
        {
            Entry(0, 30_000, "skip", "violence"),
            Entry(20_000, 40_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(1, result.MergedCount);
        var entry = Assert.Single(result.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(40_000, entry.EndMs);
    }

    [Fact]
    public void ChainBreaks_WhenCategoryChanges_ThenResumesAcrossTheBridge()
    {
        // A, B (violence, merge), C (sexNudity, breaks the chain), D (violence,
        // starts a NEW merged group — TS compares against the LAST merged skip).
        var entries = new[]
        {
            Entry(0, 10_000, "skip", "violence"),
            Entry(20_000, 30_000, "skip", "violence"),
            Entry(40_000, 50_000, "skip", "sexNudity"),
            Entry(60_000, 70_000, "skip", "violence"),
        };

        var result = _service.Merge(entries);

        Assert.Equal(1, result.MergedCount);
        Assert.Equal(3, result.Entries.Count);
        Assert.Equal(0, result.Entries[0].StartMs);
        Assert.Equal("sexNudity", result.Entries[1].Category);
        Assert.Equal(60_000, result.Entries[2].StartMs);
    }

    [Fact]
    public void InputEntries_AreNotMutated()
    {
        var original = Entry(0, 10_000, "skip", "violence", severity: 2, label: "A");
        var entries = new[] { original, Entry(20_000, 30_000, "skip", "violence", severity: 5, label: "B") };

        _service.Merge(entries);

        Assert.Equal(10_000, original.EndMs);
        Assert.Equal(2, original.Severity);
        Assert.Equal("A", original.Label);
    }

    [Fact]
    public void EmptyInput_ProducesEmptyResult()
    {
        var result = _service.Merge([]);

        Assert.Equal(0, result.MergedCount);
        Assert.Empty(result.Entries);
    }
}
