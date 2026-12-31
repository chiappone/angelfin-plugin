using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class AnchorExtractorTests
{
    [Fact]
    public void WordlistEntry_UsesCuePadAndHighWeight()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(12_000, "hold the door open please")
        });

        var anchors = AnchorExtractor.Extract(doc);

        var anchor = Assert.Single(anchors);
        Assert.Equal(12_000, anchor.ReferenceAnchorMs);
        Assert.Equal(12_000 + SyntheticFilterAndSubs.CueDurationMs, anchor.ReferenceEndMs);
        Assert.Equal(WordlistClassifier.CuePadMs, 120);
        Assert.Equal(12_000 - 120 + WordlistClassifier.CuePadMs, anchor.ReferenceAnchorMs);
        Assert.False(anchor.LowerConfidence);
        Assert.Equal("wordlist", anchor.ProvenanceSource);
        Assert.Equal(AnchorKind.LabelText, anchor.Kind);
        Assert.Equal(5, anchor.TokenCount);
        Assert.InRange(anchor.Weight, 0.9, 1.0);
    }

    [Fact]
    public void DescriptiveEntry_IsLowerConfidence_WithOwnStartAsReference()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.DescriptiveEntry(20_000, "a quiet conversation about the weather", source: "llm")
        });

        var anchor = Assert.Single(AnchorExtractor.Extract(doc));

        Assert.Equal(20_000, anchor.ReferenceAnchorMs);
        Assert.Equal(20_000 + SyntheticFilterAndSubs.CueDurationMs, anchor.ReferenceEndMs);
        Assert.True(anchor.LowerConfidence);
        Assert.Equal(0.5, anchor.Weight);
        Assert.Equal("llm", anchor.ProvenanceSource);
    }

    [Fact]
    public void GenericAndNonDistinctiveLabels_AreSkipped()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(10_000, "profanity"),
            SyntheticFilterAndSubs.WordlistEntry(11_000, "language - profanity"),
            SyntheticFilterAndSubs.WordlistEntry(12_000, "strong language"),
            SyntheticFilterAndSubs.WordlistEntry(13_000, "dialogue"),
            SyntheticFilterAndSubs.WordlistEntry(14_000, "mute"),
            SyntheticFilterAndSubs.WordlistEntry(15_000, "swearing"),
            SyntheticFilterAndSubs.WordlistEntry(16_000, "sexual references"),
            SyntheticFilterAndSubs.WordlistEntry(17_000, "fuck"),
            SyntheticFilterAndSubs.WordlistEntry(18_000, "fuck me"),
            SyntheticFilterAndSubs.WordlistEntry(19_000, "   "),
            SyntheticFilterAndSubs.WordlistEntry(20_000, "the signal comes from the northern tower xa")
        });

        var anchors = AnchorExtractor.Extract(doc);

        var anchorsByKind = anchors.ToLookup(a => a.Kind);
        var label = Assert.Single(anchorsByKind[AnchorKind.LabelText]);
        Assert.Equal(20_000, label.ReferenceAnchorMs);
        Assert.Empty(anchorsByKind[AnchorKind.DescriptionLabel]);
        // "fuck" and "fuck me" are profanity-term labels (Wave 6) — generic
        // labels above remain skipped.
        Assert.Equal(
            new long[] { 17_000, 18_000 },
            anchorsByKind[AnchorKind.TermToken].Select(a => a.ReferenceAnchorMs).ToArray());
    }

    [Fact]
    public void NonLanguageEntry_WithDistinctiveDialogueLabel_IsIncluded()
    {
        var entry = SyntheticFilterAndSubs.WordlistEntry(30_000, "the signal comes from the northern tower xa");
        entry.Category = "misc";
        var doc = SyntheticFilterAndSubs.Filter(new[] { entry });

        var anchor = Assert.Single(AnchorExtractor.Extract(doc));
        Assert.Equal(30_000, anchor.ReferenceAnchorMs);
        Assert.Equal(AnchorKind.DescriptionLabel, anchor.Kind);
    }

    [Fact]
    public void MaskedProfanityLabels_BecomeTermTokenAnchors()
    {
        var labels = new[] { "G*d", "Sh*t", "F*ck", "A**hole", "B**ch", "d*mn" };
        var entries = new List<FilterEntry>();
        for (var i = 0; i < labels.Length; i++)
        {
            entries.Add(SyntheticFilterAndSubs.ImportedLanguageEntry(10_000 + i * 5_000, labels[i]));
        }

        var anchors = AnchorExtractor.Extract(SyntheticFilterAndSubs.Filter(entries));

        Assert.Equal(labels.Length, anchors.Count);
        Assert.All(anchors, a => Assert.Equal(AnchorKind.TermToken, a.Kind));
        Assert.All(anchors, a => Assert.True(a.LowerConfidence));
        Assert.All(anchors, a => Assert.Equal(0.6, a.Weight));
        Assert.All(anchors, a => Assert.Equal("imported", a.ProvenanceSource));
        Assert.Equal(new long[] { 10_000, 15_000, 20_000, 25_000, 30_000, 35_000 },
            anchors.Select(a => a.ReferenceAnchorMs).ToArray());
        Assert.Equal("g*d", anchors[0].MatchForm);
        Assert.Equal("sh*t", anchors[1].MatchForm);
        Assert.Equal("a**hole", anchors[3].MatchForm);
    }

    [Fact]
    public void MaskedMultiRunLabel_IsTermToken_NotLabelText()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.ImportedLanguageEntry(10_000, "b*llsh*t"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(20_000, "th* h*ll")
        });

        var anchors = AnchorExtractor.Extract(doc);

        Assert.Equal(2, anchors.Count);
        Assert.All(anchors, a => Assert.Equal(AnchorKind.TermToken, a.Kind));
        Assert.Equal("b*llsh*t", anchors[0].MatchForm);
        Assert.Equal("th* h*ll", anchors[1].MatchForm);
    }

    [Fact]
    public void PlainProfanityWordlistLabel_UsesWordlistPad_AsTermToken()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(40_000, "god"),
            SyntheticFilterAndSubs.WordlistEntry(45_000, "damn")
        });

        var anchors = AnchorExtractor.Extract(doc);

        Assert.Equal(2, anchors.Count);
        Assert.All(anchors, a => Assert.Equal(AnchorKind.TermToken, a.Kind));
        Assert.Equal(
            new long[] { 40_000, 45_000 },
            anchors.Select(a => a.ReferenceAnchorMs).ToArray());
    }

    [Fact]
    public void GenericSingleTokenLabels_AreNotTermAnchors()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.ImportedLanguageEntry(10_000, "profanity"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(12_000, "language"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(14_000, "mute"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(16_000, "swearing"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(18_000, "sexual references")
        });

        Assert.Empty(AnchorExtractor.Extract(doc));
    }

    [Fact]
    public void Output_IsSortedByReferenceTime_AndDeterministic()
    {
        var doc = SyntheticFilterAndSubs.Filter(new[]
        {
            SyntheticFilterAndSubs.WordlistEntry(50_000, "the signal comes from the northern tower xc"),
            SyntheticFilterAndSubs.WordlistEntry(10_000, "the signal comes from the northern tower xa"),
            SyntheticFilterAndSubs.WordlistEntry(30_000, "the signal comes from the northern tower xb")
        });

        var first = AnchorExtractor.Extract(doc);
        var second = AnchorExtractor.Extract(doc);

        Assert.Equal(new long[] { 10_000, 30_000, 50_000 }, first.Select(a => a.ReferenceAnchorMs).ToArray());
        Assert.Equal(first.Select(a => a.ReferenceAnchorMs), second.Select(a => a.ReferenceAnchorMs));
        Assert.Equal(first.Select(a => a.NormalizedText), second.Select(a => a.NormalizedText));
    }

    [Fact]
    public void NullOrEmptyTimeline_ReturnsEmpty()
    {
        Assert.Empty(AnchorExtractor.Extract(null));
        Assert.Empty(AnchorExtractor.Extract(SyntheticFilterAndSubs.Filter(System.Array.Empty<FilterEntry>())));
    }
}
