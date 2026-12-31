using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationAnalyzerTests
{
    private static SynchronizationSettings Settings() => new SynchronizationSettings().Clamp();

    private static List<SubtitleCue> ScaledCues(double scale, long offsetMs = 0, int anchorCount = 23)
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(anchorCount);
        var cues = new List<SubtitleCue>(anchorCount);
        for (var i = 0; i < starts.Length; i++)
        {
            var local = Math.Max(0, (long)Math.Round(starts[i] * scale + offsetMs, MidpointRounding.AwayFromZero));
            cues.Add(new SubtitleCue(i + 1, local, local + SyntheticFilterAndSubs.CueDurationMs, SyntheticFilterAndSubs.LabelFor(i)));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }

    [Fact]
    public void Case01_PerfectlyAligned_IsAlreadyAligned_WithHighConfidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(0);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.AlreadyAligned, outcome.Result.Status);
        Assert.Equal(0, outcome.Result.OffsetMs);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.False(outcome.Result.RequiresReview);
        Assert.Contains("\"inlierRatio\":1", outcome.Result.DiagnosticsJson);
    }

    [Theory]
    [InlineData(2400L)]
    [InlineData(-1800L)]
    [InlineData(12000L)]
    public void Case02_04_ConstantOffsets_Detected(long offset)
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(offset);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, offset - 1, offset + 1);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.Equal(1.0, outcome.Result.ScaleFactor);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.False(outcome.Result.RequiresReview);
        Assert.Equal(23, outcome.Result.MatchedAnchors);
        Assert.Equal(23, outcome.Result.TotalAnchors);
    }

    [Theory]
    [InlineData(23_976.0 / 24_000.0, 0L, SynchronizationState.LinearDrift)] // 23.976 → 24 fps
    [InlineData(25.0 / 23.976, 0L, SynchronizationState.LinearDrift)] // PAL speedup is a valid linear model
    [InlineData(25.0 / 23.976, 5000L, SynchronizationState.LinearDrift)] // combined offset + PAL drift
    public void Case05_07_LinearDrift_IsNotHighConfidenceConstantOffset(
        double scale, long offset, SynchronizationState expected)
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = ScaledCues(scale, offset);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        // W3 models drift: a pure linear drift must never produce a
        // high-confidence ConstantOffset. maxAutomaticScaleDelta is only an
        // application limit, so PAL and 25↔24 ratios are valid LinearDrift.
        Assert.NotNull(outcome.Result);
        Assert.Equal(expected, outcome.Result.Status);
        Assert.False(outcome.Result.Status == SynchronizationState.ConstantOffset && outcome.Result.Confidence >= 0.8);
        Assert.True(string.IsNullOrEmpty(outcome.Result.DiagnosticsJson)
            || outcome.Result.DiagnosticsJson!.Contains("failedGates", StringComparison.Ordinal)
            || outcome.Result.DiagnosticsJson!.Contains("\"drift\"", StringComparison.Ordinal));
        Assert.Equal(SynchronizationState.LinearDrift, outcome.Result.Status);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.False(outcome.Result.RequiresReview);
        Assert.InRange(outcome.Result.ScaleFactor, scale - 0.002, scale + 0.002);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.Contains("\"linearSelected\":true", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void Case08_RandomJitter_DetectedWithin100ms_WithHighConfidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400, jitterMs: 80, seed: 11);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 2300, 2500);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.True(outcome.Result.MedianResidualMs <= 200);
        Assert.True(outcome.Result.P95ResidualMs <= 500);
        Assert.False(outcome.Result.RequiresReview);
    }

    [Fact]
    public void Case09_MissingCues_StillDetectOffset()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400, dropFraction: 0.30);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
        Assert.True(outcome.Result.MatchedAnchors < 23);
        Assert.True(outcome.Result.MatchedAnchors >= 12);
        Assert.Contains("\"inlierRatio\":1", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void Case10_DuplicateDialogue_DisambiguationPicksRightOccurrence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var duplicateAnchorIndex = 6;
        var refTime = SyntheticFilterAndSubs.BuildReferenceStarts()[duplicateAnchorIndex];
        var text = SyntheticFilterAndSubs.LabelFor(duplicateAnchorIndex);
        cues.Add(new SubtitleCue(cues.Count + 1, refTime + 600_000, refTime + 601_500, text));
        cues.Add(new SubtitleCue(cues.Count + 2, refTime + 1_200_000, refTime + 1_201_500, text));
        cues.Add(new SubtitleCue(cues.Count + 3, refTime + 1_800_000, refTime + 1_801_500, text));
        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
        Assert.Equal(23, outcome.Result.MatchedAnchors);
        Assert.Equal(23, outcome.Result.TotalAnchors);
        Assert.False(outcome.Result.RequiresReview);
    }

    [Fact]
    public void Case11_RepeatedProfanityTerms_GenericLabelsIgnored_RepeatsResolvedByNeighbours()
    {
        var entries = new List<FilterEntry>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(15, 200_000, 6_800_000);
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(starts[i], SyntheticFilterAndSubs.LabelFor(i)));
        }

        // Generic labels are never anchors.
        for (var i = 0; i < 20; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(50_000 + i * 7_000, "profanity"));
        }

        // Repeated two-token profanity phrase appears four times.
        var repeatStarts = new long[] { 900_000, 2_400_000, 4_100_000, 5_800_000 };
        foreach (var start in repeatStarts)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(start, "fucking hell"));
        }

        var timeline = SyntheticFilterAndSubs.Filter(entries);
        var cues = SyntheticFilterAndSubs.Cues(1500, anchorCount: 15, firstMs: 200_000, lastMs: 6_800_000);
        foreach (var start in repeatStarts)
        {
            var correct = start + 1500;
            cues.Add(new SubtitleCue(cues.Count + 1, correct, correct + 1_500, "fucking hell"));
            var wrong = correct + 700_000;
            cues.Add(new SubtitleCue(cues.Count + 2, wrong, wrong + 1_500, "fucking hell"));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(19, outcome.Result.TotalAnchors);
        Assert.Equal(19, outcome.Result.MatchedAnchors);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 1499, 1501);
    }

    [Fact]
    public void Case12_FalseAnchorMatches_OutlierRejectionKeepsTrueOffset()
    {
        var entries = new List<FilterEntry>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(20, 200_000, 6_800_000);
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(starts[i], SyntheticFilterAndSubs.LabelFor(i)));
        }

        var wrongStarts = new long[] { 6_900_000, 6_950_000, 7_000_000, 7_050_000 };
        var wrongOffsets = new long[] { 600_000, 700_000, 900_000, 1_100_000 };
        for (var i = 0; i < wrongStarts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(
                wrongStarts[i], SyntheticFilterAndSubs.LabelFor(100 + i)));
        }

        var timeline = SyntheticFilterAndSubs.Filter(entries);
        var cues = SyntheticFilterAndSubs.Cues(2400, anchorCount: 20, firstMs: 200_000, lastMs: 6_800_000);
        for (var i = 0; i < wrongStarts.Length; i++)
        {
            var local = wrongStarts[i] + wrongOffsets[i];
            cues.Add(new SubtitleCue(cues.Count + 1, local, local + 1_500, SyntheticFilterAndSubs.LabelFor(100 + i)));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
        Assert.Equal(24, outcome.Result.MatchedAnchors);
        Assert.Contains("\"inlierRatio\":0.8333", outcome.Result.DiagnosticsJson);
        Assert.False(outcome.Result.RequiresReview);
    }

    [Fact]
    public void Case13_LowTemporalCoverage_IsLowConfidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline(firstMs: 100_000, lastMs: 1_500_000);
        var cues = SyntheticFilterAndSubs.Cues(2400, firstMs: 100_000, lastMs: 1_500_000);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.LowConfidence, outcome.Result.Status);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Contains("minTemporalCoverage", outcome.Result.DiagnosticsJson);
        Assert.True(outcome.Result.Confidence < 0.5);
    }

    [Fact]
    public void Case14_SparseGenericMetadata_IsInsufficientEvidence()
    {
        var entries = Enumerable.Range(0, 20)
            .Select(i => SyntheticFilterAndSubs.WordlistEntry(200_000 + i * 300_000, "profanity"))
            .ToList();
        var timeline = SyntheticFilterAndSubs.Filter(entries);
        var cues = SyntheticFilterAndSubs.Cues(2400, anchorCount: 10);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.Equal(0, outcome.Result.TotalAnchors);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Contains("no usable anchors", outcome.Result.ReviewReason);
    }

    [Fact]
    public void Case15_SingleMatchingEvent_IsInsufficientEvidence()
    {
        var entries = new List<FilterEntry>
        {
            SyntheticFilterAndSubs.WordlistEntry(1_000_000, SyntheticFilterAndSubs.LabelFor(0))
        };
        for (var i = 0; i < 5; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(100_000 + i * 200_000, "profanity"));
        }

        var timeline = SyntheticFilterAndSubs.Filter(entries);
        var cues = new List<SubtitleCue>
        {
            new(1, 1_000_000 + 2400, 1_001_500 + 2400, SyntheticFilterAndSubs.LabelFor(0))
        };

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.Equal(1, outcome.Result.MatchedAnchors);
        Assert.Equal(1, outcome.Result.TotalAnchors);
        Assert.True(outcome.Result.RequiresReview);
        Assert.True(outcome.Result.Confidence < 0.5);
    }

    [Fact]
    public void Case16_NoDialogueCues_IsInsufficientEvidence()
    {
        var outcome = SyntheticFilterAndSubs.Analyze(
            SyntheticFilterAndSubs.Timeline(), Array.Empty<SubtitleCue>());

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.Equal("no local subtitle cues", outcome.Error);
        Assert.True(outcome.Result.RequiresReview);
    }

    [Fact]
    public void Case18_ShuffledLabels_DoNotProduceHighConfidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400, shuffle: true, seed: 3);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.True(
            outcome.Result.Status is SynchronizationState.LowConfidence
                or SynchronizationState.InsufficientEvidence,
            $"expected low confidence, got {outcome.Result.Status}");
        Assert.True(outcome.Result.Confidence < 0.8);
        Assert.True(outcome.Result.RequiresReview);
    }

    [Fact]
    public void Case19_SingleLongUniqueWrongAnchor_WithGenericAnchors_RequiresReview()
    {
        var entries = new List<FilterEntry>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(6, 200_000, 6_800_000);
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(starts[i], SyntheticFilterAndSubs.LabelFor(i)));
        }

        entries.Add(SyntheticFilterAndSubs.WordlistEntry(
            4_500_000, "the extraordinarily long and utterly unique monologue about existence"));
        for (var i = 0; i < 20; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(300_000 + i * 250_000, "profanity"));
        }

        var timeline = SyntheticFilterAndSubs.Filter(entries);
        var cues = SyntheticFilterAndSubs.Cues(2400, anchorCount: 6, firstMs: 200_000, lastMs: 6_800_000);
        cues.Add(new SubtitleCue(
            cues.Count + 1, 4_500_000 + 900_000, 4_501_500 + 900_000,
            "the extraordinarily long and utterly unique monologue about existence"));
        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Contains("minMatchedAnchors", outcome.Result.DiagnosticsJson);
        Assert.True(outcome.Result.Confidence < 0.5);
    }

    [Fact]
    public void UnknownRuntime_CapsConfidenceAt075()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues, runtimeMs: null);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.True(outcome.Result.Confidence <= 0.75);
        Assert.True(outcome.Result.Confidence >= 0.70);
        Assert.Contains("\"runtimeUnknown\":true", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void LowerConfidenceProvenance_Only_RequiresReview_AndAppliesPenalty()
    {
        var timeline = SyntheticFilterAndSubs.Timeline(wordlistProvenance: false);
        var cues = SyntheticFilterAndSubs.Cues(2400);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
        Assert.True(outcome.Result.RequiresReview);
        Assert.InRange(outcome.Result.Confidence, 0.80, 0.90);
        Assert.Contains("lower-confidence", outcome.Result.ReviewReason);
    }

    [Fact]
    public void DryRun_DoesNotMutateTheTimelineOrItsEntries()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var originalSnapshot = string.Join(
            ";", timeline.Entries.Select(e => $"{e.StartMs}|{e.EndMs}|{e.Label}|{e.Provenance?.Source}"));
        var cues = SyntheticFilterAndSubs.Cues(2400);

        SyntheticFilterAndSubs.Analyze(timeline, cues);

        var afterSnapshot = string.Join(
            ";", timeline.Entries.Select(e => $"{e.StartMs}|{e.EndMs}|{e.Label}|{e.Provenance?.Source}"));
        Assert.Equal(originalSnapshot, afterSnapshot);
        Assert.Equal("flt_sync_synth", timeline.FilterId);
    }

    private static readonly string[] WakeMaskedLabels =
    {
        "G*d", "Sh*t", "d*mn", "h*ll", "*ss", "b*tch", "j*sus", "chr*st", "f*ck", "b*st*rd"
    };

    private static readonly Dictionary<string, string> WakePlainWords =
        new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["G*d"] = "god",
        ["Sh*t"] = "shit",
        ["d*mn"] = "damn",
        ["h*ll"] = "hell",
        ["*ss"] = "ass",
        ["b*tch"] = "bitch",
        ["j*sus"] = "jesus",
        ["chr*st"] = "christ",
        ["f*ck"] = "fuck",
        ["b*st*rd"] = "bastard"
    };

    private static FilterDocument WakeShapeTimeline()
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(15, 180_000, 6_800_000);
        var entries = new List<FilterEntry>();
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.ImportedLanguageEntry(
                starts[i], WakeMaskedLabels[i % WakeMaskedLabels.Length]));
        }

        // Imported descriptive visual labels (match no subtitle cue).
        for (var i = 0; i < 10; i++)
        {
            entries.Add(SyntheticFilterAndSubs.ImportedDescriptionEntry(
                250_000 + i * 600_000, $"A man punches another man in the face x{i}"));
        }

        return SyntheticFilterAndSubs.Filter(entries, filterId: "flt_a6k496fdp28bcye5st23ejyd");
    }

    private static List<SubtitleCue> WakeShapeProfanityCues(long offsetMs)
    {
        var timeline = WakeShapeTimeline();
        var anchors = AnchorExtractor.Extract(timeline)
            .Where(a => a.Kind == AnchorKind.TermToken)
            .ToList();
        var cues = new List<SubtitleCue>();
        var index = 1;
        foreach (var anchor in anchors)
        {
            var word = WakePlainWords[anchor.MatchForm];
            var start = anchor.ReferenceAnchorMs + offsetMs;
            cues.Add(new SubtitleCue(index, start, start + 1_500, $"we say {word} again"));
            index++;
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }

    [Fact]
    public void WakeShape_ImportedMaskedProfanityTerms_ConstantOffset_WithTermEvidence()
    {
        var timeline = WakeShapeTimeline();
        var cues = WakeShapeProfanityCues(2_400);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.InRange(outcome.Result.OffsetMs, 2_399, 2_401);
        Assert.Equal(15, outcome.Result.MatchedAnchors);
        Assert.Equal(15, outcome.Result.TotalAnchors);
        Assert.True(outcome.Result.Confidence >= 0.80 && outcome.Result.Confidence <= 0.86);
        Assert.Contains("\"evidenceSource\":\"term-anchors\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"termPeakSupport\":15", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"termPeakRatio\":", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"termSearchRangeMs\":120000", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"resolvedTokens\":", outcome.Result.DiagnosticsJson);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Contains("lower-confidence", outcome.Result.ReviewReason);
    }

    [Fact]
    public void WakeShape_UnrelatedCues_InsufficientEvidence()
    {
        var timeline = WakeShapeTimeline();
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < 12; i++)
        {
            var start = 200_000 + i * 500_000;
            cues.Add(new SubtitleCue(i + 1, start, start + 1_500, $"the weather is pleasant today x{i}"));
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.True(outcome.Result.RequiresReview);
    }

    [Fact]
    public void LabelPathPasses_PreferredOverTermAnchors()
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(15, 120_000, 6_800_000);
        var entries = new List<FilterEntry>();
        var cues = new List<SubtitleCue>();
        var cueIndex = 1;
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.WordlistEntry(starts[i], SyntheticFilterAndSubs.LabelFor(i)));
            var local = starts[i] + 2_400;
            cues.Add(new SubtitleCue(cueIndex, local, local + 1_500, SyntheticFilterAndSubs.LabelFor(i)));
            cueIndex++;
            entries.Add(SyntheticFilterAndSubs.ImportedLanguageEntry(starts[i], "G*d"));
        }

        var timeline = SyntheticFilterAndSubs.Filter(entries);
        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(15, outcome.Result.MatchedAnchors);
        Assert.Equal(15, outcome.Result.TotalAnchors);
        Assert.DoesNotContain("\"evidenceSource\":\"term-anchors\"", outcome.Result.DiagnosticsJson);
    }
}
