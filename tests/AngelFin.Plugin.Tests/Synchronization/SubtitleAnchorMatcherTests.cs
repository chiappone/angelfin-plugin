using System.Linq;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SubtitleAnchorMatcherTests
{
    private const long Offset = 1000;

    private static (System.Collections.Generic.IReadOnlyList<AnchorCandidate> Anchors, System.Collections.Generic.List<SubtitleCue> Cues) Build(
        int anchorCount = 12, long offset = Offset, long firstMs = 120_000, long lastMs = 6_840_000)
    {
        var doc = SyntheticFilterAndSubs.Timeline(anchorCount, firstMs, lastMs);
        var anchors = AnchorExtractor.Extract(doc);
        var cues = SyntheticFilterAndSubs.Cues(offset, anchorCount, firstMs: firstMs, lastMs: lastMs);
        return (anchors, cues);
    }

    [Fact]
    public void ExactMatches_ComputeOffsetsInReferenceOrder()
    {
        var (anchors, cues) = Build();

        var result = SubtitleAnchorMatcher.Match(anchors, cues, 400);

        Assert.Equal(12, result.TotalAnchors);
        Assert.Equal(12, result.Matched.Count);
        Assert.Equal(0, result.AmbiguousDropped);
        Assert.Equal(0, result.ChronologyDropped);
        Assert.Equal(0, result.DuplicateCueDropped);
        Assert.All(result.Matched, m => Assert.Equal(Offset, m.OffsetMs));
        Assert.All(result.Matched, m => Assert.False(m.ResolvedFromAmbiguity));
    }

    [Fact]
    public void AmbiguousAnchor_ResolvedByPreliminaryMedian_WithReducedWeight()
    {
        var (anchors, cues) = Build();
        var duplicateAnchor = anchors[5];
        var wrongStart = cues[5].StartMs + 500_000;
        cues.Add(new SubtitleCue(cues.Count + 1, wrongStart, wrongStart + 1_500, duplicateAnchor.NormalizedText));
        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var result = SubtitleAnchorMatcher.Match(anchors, cues, 400);

        var match = result.Matched.Single(m => m.Anchor.NormalizedText == duplicateAnchor.NormalizedText);
        Assert.Equal(Offset, match.OffsetMs);
        Assert.True(match.ResolvedFromAmbiguity);
        Assert.InRange(match.Weight, 0.59, 0.61);
        Assert.Equal(0, result.AmbiguousDropped);
    }

    [Fact]
    public void AmbiguousAnchors_AreDroppedWhenTooFewUnambiguousMatches()
    {
        var (anchors, cues) = Build(anchorCount: 2);
        var duplicateAnchor = anchors[1];
        var wrongStart = cues[1].StartMs + 500_000;
        cues.Add(new SubtitleCue(cues.Count + 1, wrongStart, wrongStart + 1_500, duplicateAnchor.NormalizedText));
        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));

        var result = SubtitleAnchorMatcher.Match(anchors, cues, 400);

        Assert.Equal(1, result.AmbiguousDropped);
        Assert.Single(result.Matched);
    }

    [Fact]
    public void DuplicateCueIndex_IsUsedByAtMostOneAnchor_HigherWeightWins()
    {
        var doc2 = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(100_000, "hold the door open please"),
            SyntheticFilterAndSubs.WordlistEntry(300_000, "hold the door open please")
        });
        var anchors2 = AnchorExtractor.Extract(doc2);
        var cues2 = new System.Collections.Generic.List<SubtitleCue>
        {
            new(1, 100_000 + Offset, 101_500 + Offset, "hold the door open please")
        };

        var result = SubtitleAnchorMatcher.Match(anchors2, cues2, 400);

        var only = Assert.Single(result.Matched);
        Assert.Equal(100_000, only.Anchor.ReferenceAnchorMs);
        Assert.Equal(1, result.DuplicateCueDropped);
    }

    [Fact]
    public void Chronology_Contradiction_DropsLaterReferenceAnchor()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(100_000, "hold the door open please"),
            SyntheticFilterAndSubs.WordlistEntry(300_000, "a quiet conversation about the weather")
        });
        var anchors = AnchorExtractor.Extract(doc);
        var cues = new System.Collections.Generic.List<SubtitleCue>
        {
            new(1, 100_000 + 10_000, 111_500 + 10_000, "a quiet conversation about the weather"),
            new(2, 300_000 + 10_000, 311_500 + 10_000, "hold the door open please")
        };

        var result = SubtitleAnchorMatcher.Match(anchors, cues, 400);

        var only = Assert.Single(result.Matched);
        Assert.Equal(100_000, only.Anchor.ReferenceAnchorMs);
        Assert.Equal(1, result.ChronologyDropped);
    }

    [Fact]
    public void MaskedAndElongatedMatches_ArePrefixMatched()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(100_000, "F*ck you now"),
            SyntheticFilterAndSubs.WordlistEntry(300_000, "the signal comes from the northern tower xa")
        });
        var anchors = AnchorExtractor.Extract(doc);
        Assert.Equal(2, anchors.Count);
        var cues = new System.Collections.Generic.List<SubtitleCue>
        {
            new(1, 100_000 + Offset, 101_500 + Offset, "Fuck you now"),
            new(2, 300_000 + Offset, 301_500 + Offset, "the signal comes from the northern tower xa")
        };

        var result = SubtitleAnchorMatcher.Match(anchors, cues, 400);

        Assert.Equal(2, result.Matched.Count);
        Assert.Equal(1, result.PrefixMatched);
        Assert.All(result.Matched, m => Assert.Equal(Offset, m.OffsetMs));
    }

    [Fact]
    public void SingleWord_IsNeverMatchedByLooseContainment()
    {
        var anchor = new AnchorCandidate(
            5_000, 6_500, "hello", "hello", false, 1, 1.0, false, "wordlist");
        var cues = new System.Collections.Generic.List<SubtitleCue>
        {
            new(1, 6_000, 7_000, "hello there friend")
        };

        var result = SubtitleAnchorMatcher.Match(new[] { anchor }, cues, 400);

        Assert.Empty(result.Matched);
    }

    [Fact]
    public void UnmatchedAnchors_AreCounted()
    {
        var (anchors, cues) = Build();
        var trimmed = cues.Take(5).ToList();

        var result = SubtitleAnchorMatcher.Match(anchors, trimmed, 400);

        Assert.Equal(12, result.TotalAnchors);
        Assert.Equal(5, result.Matched.Count);
    }
}
