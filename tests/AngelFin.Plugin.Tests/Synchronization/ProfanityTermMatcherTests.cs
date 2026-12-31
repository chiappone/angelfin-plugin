using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class ProfanityTermMatcherTests
{
    private static readonly string[] MaskedLabels =
    {
        "G*d", "Sh*t", "F*ck", "B*tch", "d*mn", "h*ll", "b*st*rd", "p*ssy"
    };

    private static readonly Dictionary<string, string> PlainWords =
        BuildPlainWords();

    private static Dictionary<string, string> BuildPlainWords() => new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["G*d"] = "god",
        ["Sh*t"] = "shit",
        ["F*ck"] = "fuck",
        ["B*tch"] = "bitch",
        ["d*mn"] = "damn",
        ["h*ll"] = "hell",
        ["b*st*rd"] = "bastard",
        ["p*ssy"] = "pussy"
    };

    private static List<AnchorCandidate> BuildTermAnchors(
        int count,
        long firstMs = 120_000,
        long lastMs = 6_800_000,
        string? singleLabel = null)
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(count, firstMs, lastMs);
        var entries = new List<FilterEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var label = singleLabel ?? MaskedLabels[i % MaskedLabels.Length];
            entries.Add(SyntheticFilterAndSubs.ImportedLanguageEntry(starts[i], label));
        }

        return AnchorExtractor.Extract(SyntheticFilterAndSubs.Filter(entries))
            .Where(a => a.Kind == AnchorKind.TermToken)
            .ToList();
    }

    private static List<SubtitleCue> BuildCues(
        IReadOnlyList<AnchorCandidate> anchors,
        long offsetMs,
        bool usePlainWords = true)
    {
        var cues = new List<SubtitleCue>();
        var index = 1;
        foreach (var anchor in anchors)
        {
            var word = usePlainWords
                ? PlainWords[anchor.MatchForm]
                : anchor.MatchForm;
            var start = anchor.ReferenceAnchorMs + offsetMs;
            cues.Add(new SubtitleCue(index, start, start + 1_500, $"well {word} indeed"));
            index++;
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }

    private static SynchronizationSettings Settings() => new SynchronizationSettings().Clamp();

    [Fact]
    public void ConstantOffset_WithStructuredAnchors_PeakFound_AndMatchesCorrect()
    {
        var anchors = BuildTermAnchors(14);
        var cues = BuildCues(anchors, 2_400);
        var settings = Settings();

        var result = ProfanityTermMatcher.Match(anchors, cues, SyntheticFilterAndSubs.RuntimeMs, settings);

        Assert.Equal(14, result.PeakSupport);
        Assert.True(result.PeakRatio >= 1.5);
        Assert.Equal("exact", result.PassUsed);
        Assert.Equal(14, result.Matched.Count);
        Assert.All(result.Matched, m => Assert.Equal(2_400, m.OffsetMs));
        Assert.All(result.Matched, m => Assert.Equal(0.6, m.Weight));
        Assert.True(result.ResolvedTokens >= 6);
        Assert.Equal(anchors.Count, result.TotalAnchors);
    }

    [Fact]
    public void RepeatedProfanity_SameTermInManyCues_DisambiguatedByDistinctAnchorPeak()
    {
        var anchors = BuildTermAnchors(12, singleLabel: "G*d");
        var cues = BuildCues(anchors, 2_400);

        // 30 extra "god" cues spread over the first minutes (repeated word).
        var nextIndex = cues.Count + 1;
        for (var i = 0; i < 30; i++)
        {
            var start = 10_000 + i * 7_000;
            cues.Add(new SubtitleCue(nextIndex, start, start + 1_200, "oh god yes"));
            nextIndex++;
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var result = ProfanityTermMatcher.Match(anchors, cues, SyntheticFilterAndSubs.RuntimeMs, Settings());

        Assert.True(result.PeakSupport >= 12);
        Assert.True(result.PeakRatio >= 1.5);
        Assert.Equal(12, result.Matched.Count);
        Assert.All(result.Matched, m => Assert.Equal(2_400, m.OffsetMs));
    }

    [Fact]
    public void AdversarialWrongSpacing_ProfanityInNearlyEveryCue_FailsPeakRatio()
    {
        var anchors = BuildTermAnchors(15, singleLabel: "Sh*t");
        var cues = new List<SubtitleCue>();
        var index = 1;
        for (var start = 30_000L; start + 1_500 < SyntheticFilterAndSubs.RuntimeMs; start += 37_000)
        {
            cues.Add(new SubtitleCue(index, start, start + 1_000, "what the shit was that"));
            index++;
        }

        var result = ProfanityTermMatcher.Match(anchors, cues, SyntheticFilterAndSubs.RuntimeMs, Settings());

        Assert.True(
            result.Matched.Count == 0 || result.PeakRatio < 1.5,
            $"expected failed peak ratio, got matched={result.Matched.Count} ratio={result.PeakRatio} peak={result.PeakSupport} second={result.SecondPeakSupport}");
    }

    [Fact]
    public void NoCandidates_ReturnsEmpty()
    {
        var anchors = BuildTermAnchors(12);
        var cues = new List<SubtitleCue>
        {
            new(1, 130_000, 131_500, "nothing relevant here at all"),
            new(2, 2_000_000, 2_001_500, "another harmless line")
        };

        var result = ProfanityTermMatcher.Match(anchors, cues, SyntheticFilterAndSubs.RuntimeMs, Settings());

        Assert.Empty(result.Matched);
        Assert.Equal(0, result.PeakSupport);
    }

    [Fact]
    public void SearchRange_DefaultExcludesDistantOffset_AndRaisedRangeIncludesIt()
    {
        var anchors = BuildTermAnchors(12);
        var cues = BuildCues(anchors, 150_000);

        var defaultResult = ProfanityTermMatcher.Match(
            anchors, cues, SyntheticFilterAndSubs.RuntimeMs, Settings());
        Assert.Empty(defaultResult.Matched);
        Assert.Equal(120_000, defaultResult.SearchRangeMs);

        var wide = Settings();
        wide.TermAnchorSearchRangeMs = 200_000;
        var wideResult = ProfanityTermMatcher.Match(
            anchors, cues, SyntheticFilterAndSubs.RuntimeMs, wide);
        Assert.Equal(12, wideResult.Matched.Count);
        Assert.All(wideResult.Matched, m => Assert.Equal(150_000, m.OffsetMs));
    }

    [Fact]
    public void SharedCue_OneCuePerAnchor_AndChronologyEnforced()
    {
        var entries = new List<FilterEntry>
        {
            SyntheticFilterAndSubs.ImportedLanguageEntry(100_000, "G*d"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(100_000, "Sh*t")
        };
        var anchors = AnchorExtractor.Extract(SyntheticFilterAndSubs.Filter(entries))
            .Where(a => a.Kind == AnchorKind.TermToken)
            .ToList();
        var sharedCue = new List<SubtitleCue>
        {
            new(1, 102_000, 103_000, "god and shit together")
        };

        var settings = Settings();
        settings.MinMatchedAnchors = 1;
        var sharedResult = ProfanityTermMatcher.Match(
            anchors, sharedCue, SyntheticFilterAndSubs.RuntimeMs, settings);

        Assert.Single(sharedResult.Matched);
        Assert.True(sharedResult.DuplicateCueDropped >= 1);

        // Chronology: two anchors ~100 ms apart, two separate cues that share
        // the same local start -> strictly increasing local times drops one.
        var orderedEntries = new List<FilterEntry>
        {
            SyntheticFilterAndSubs.ImportedLanguageEntry(100_000, "G*d"),
            SyntheticFilterAndSubs.ImportedLanguageEntry(100_100, "Sh*t")
        };
        var orderedAnchors = AnchorExtractor.Extract(SyntheticFilterAndSubs.Filter(orderedEntries))
            .Where(a => a.Kind == AnchorKind.TermToken)
            .ToList();
        var tiedCues = new List<SubtitleCue>
        {
            new(1, 102_000, 103_000, "god here"),
            new(2, 102_000, 103_000, "shit here")
        };
        settings.MinMatchedAnchors = 2;
        var tiedResult = ProfanityTermMatcher.Match(
            orderedAnchors, tiedCues, SyntheticFilterAndSubs.RuntimeMs, settings);

        Assert.Single(tiedResult.Matched);
        Assert.Equal(1, tiedResult.ChronologyDropped);
    }
}
