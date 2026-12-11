using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis;

/// <summary>
/// Wordlist fixtures hand-derived from the legacy TS
/// (AngelFinApp/src/lib/classifiers/wordlist.ts). Includes the JS
/// integer-key enumeration quirk: severity keys iterate ascending (2,3,4,5)
/// and the first matching pattern per cue wins.
/// </summary>
public sealed class WordlistClassifierTests
{
    private static SubtitleCue Cue(long startMs, long endMs, string text) =>
        new(1, startMs, endMs, text);

    [Fact]
    public void SampleScript_ProducesExpectedEntries()
    {
        // Hand-derived: each cue below hits exactly one wordlist entry.
        var cues = new[]
        {
            Cue(1000, 2000, "What the fuck was that"),          // sev 5
            Cue(4000, 5000, "This is such bullshit"),           // sev 4
            Cue(7000, 8000, "You bastard"),                     // sev 3
            Cue(9000, 10000, "Oh damn, not again"),             // sev 2
            Cue(11000, 12000, "Nothing to see here"),           // no hit
        };

        var entries = WordlistClassifier.Classify(cues);

        Assert.Equal(4, entries.Count);

        Assert.Equal("language", entries[0].Category);
        Assert.Equal("profanity", entries[0].Subcategory);
        Assert.Equal("mute", entries[0].RecommendedAction);
        Assert.Equal(5, entries[0].Severity);
        Assert.Equal("What the fuck was that", entries[0].Label);
        Assert.Equal(1000 - 120, entries[0].StartMs);
        Assert.Equal(2000 + 120, entries[0].EndMs);

        Assert.Equal(4, entries[1].Severity);
        Assert.Equal(4000 - 120, entries[1].StartMs);
        Assert.Equal(5120, entries[1].EndMs);

        Assert.Equal(3, entries[2].Severity);

        Assert.Equal(2, entries[3].Severity);
        Assert.Equal(9000 - 120, entries[3].StartMs);
        Assert.Equal(10120, entries[3].EndMs);
    }

    [Fact]
    public void Provenance_IsWordlistAndNotReviewed()
    {
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "hell no")]);

        var entry = Assert.Single(entries);
        Assert.NotNull(entry.Provenance);
        Assert.Equal("wordlist", entry.Provenance.Source);
        Assert.False(entry.Provenance.Reviewed);
    }

    [Fact]
    public void MultiSeverityCue_TakesLowestSeverityWord()
    {
        // JS quirk: severity keys enumerate 2,3,4,5 and the classifier breaks
        // after the first hit — "damn" (sev 2) beats "fuck" (sev 5).
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "damn it, fuck off")]);

        var entry = Assert.Single(entries);
        Assert.Equal(2, entry.Severity);
        Assert.Equal("damn it, fuck off", entry.Label);
    }

    [Fact]
    public void OneEntryPerCue_EvenWithMultipleHits()
    {
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "hell and damn and crap")]);

        var entry = Assert.Single(entries);
        Assert.Equal(2, entry.Severity); // "damn" is tested before "hell"/"crap"
    }

    [Fact]
    public void WordBoundaries_AvoidSubstrings()
    {
        // \bass\b must not fire inside "bass"/"class"; \bshit\b not in "bullshit".
        Assert.Empty(WordlistClassifier.Classify([Cue(0, 1000, "bass guitar class")]));
        Assert.Empty(WordlistClassifier.Classify([Cue(0, 1000, "classic glass")]));
    }

    [Fact]
    public void Bullshit_MatchesAtSeverity4_AndShoesOffBoundary()
    {
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "total bullshit")]);

        var entry = Assert.Single(entries);
        Assert.Equal(4, entry.Severity);
    }

    [Fact]
    public void CaseInsensitive_Matching()
    {
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "JESUS CHRIST, look at that")]);

        var entry = Assert.Single(entries);
        Assert.Equal(4, entry.Severity);
    }

    [Fact]
    public void MultiWordPhrases_Match()
    {
        Assert.Single(WordlistClassifier.Classify([Cue(0, 1000, "god damn it")]));
        Assert.Single(WordlistClassifier.Classify([Cue(0, 1000, "goddamn it")]));
    }

    [Fact]
    public void Padding_ClampedAtZero()
    {
        var entries = WordlistClassifier.Classify([Cue(50, 1000, "crap")]);

        var entry = Assert.Single(entries);
        Assert.Equal(0, entry.StartMs); // max(0, 50 - 120)
        Assert.Equal(1120, entry.EndMs);
    }

    [Fact]
    public void Action_AlwaysMute_EvenIfCategoryDefaultWereChanged()
    {
        // CategoryActions.ResolveAction(language, null) → 'mute' (spec §3.2).
        var entries = WordlistClassifier.Classify([Cue(0, 1000, "ass")]);

        var entry = Assert.Single(entries);
        Assert.Equal(CategoryActions.Language, entry.Category);
        Assert.Equal("mute", entry.RecommendedAction);
    }

    [Fact]
    public void EmptyCueList_ProducesNoEntries()
    {
        Assert.Empty(WordlistClassifier.Classify([]));
    }

    [Fact]
    public void CuesWithoutHits_ProduceNoEntries()
    {
        var cues = new[]
        {
            Cue(0, 1000, "perfectly clean dialogue"),
            Cue(2000, 3000, "hello there"),
        };

        Assert.Empty(WordlistClassifier.Classify(cues));
    }
}
