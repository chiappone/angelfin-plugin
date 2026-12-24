using System;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis;

/// <summary>
/// Item 10: reviewed inflected/compound/censored/elongated profanity forms at
/// the same severity as their base word, with strict whole-token/anchored
/// matching so innocent words and names never match.
/// </summary>
public sealed class WordlistInflectionTests
{
    private static SubtitleCue Cue(string text) => new(1, 1000, 2000, text);

    private static int SeverityOf(string text)
    {
        var entry = Assert.Single(WordlistClassifier.Classify([Cue(text)]));
        return entry.Severity;
    }

    [Theory]
    [InlineData("fucking", 5)]
    [InlineData("fucked", 5)]
    [InlineData("fuckers", 5)]
    [InlineData("fuckin", 5)]
    [InlineData("fuckin'", 5)]
    [InlineData("fuckface", 5)]
    [InlineData("fuckhead", 5)]
    [InlineData("fuckwad", 5)]
    [InlineData("clusterfuck", 5)]
    [InlineData("motherfuckers", 5)]
    [InlineData("motherfucking", 5)]
    [InlineData("cunts", 5)]
    [InlineData("cunting", 5)]
    [InlineData("f*ck", 5)]
    [InlineData("f**king", 5)]
    [InlineData("f***", 5)]
    [InlineData("fuuuck", 5)]
    [InlineData("fuuucking", 5)]
    [InlineData("sh*t", 4)]
    [InlineData("sh**", 4)]
    [InlineData("shitty", 4)]
    [InlineData("shittier", 4)]
    [InlineData("shittiest", 4)]
    [InlineData("shitting", 4)]
    [InlineData("shitted", 4)]
    [InlineData("shitters", 4)]
    [InlineData("shithead", 4)]
    [InlineData("shithole", 4)]
    [InlineData("shitstorm", 4)]
    [InlineData("dipshit", 4)]
    [InlineData("bullshitting", 4)]
    [InlineData("bullshitted", 4)]
    [InlineData("bullshitter", 4)]
    [InlineData("bullsh*t", 4)]
    [InlineData("assholes", 4)]
    [InlineData("a**hole", 4)]
    [InlineData("bitches", 4)]
    [InlineData("bitched", 4)]
    [InlineData("bitching", 4)]
    [InlineData("bitchy", 4)]
    [InlineData("bitchin'", 4)]
    [InlineData("b*tch", 4)]
    [InlineData("sonofabitch", 4)]
    [InlineData("goddammit", 4)]
    [InlineData("goddamnit", 4)]
    [InlineData("goddamned", 4)]
    [InlineData("shiiit", 4)]
    [InlineData("biiitch", 4)]
    [InlineData("bastards", 3)]
    [InlineData("dickheads", 3)]
    [InlineData("dicks", 3)]
    [InlineData("dickish", 3)]
    [InlineData("d*ck", 3)]
    [InlineData("pisses", 3)]
    [InlineData("pissed", 3)]
    [InlineData("pissing", 3)]
    [InlineData("pissant", 3)]
    [InlineData("pricks", 3)]
    [InlineData("douchebag", 3)]
    [InlineData("douchebags", 3)]
    [InlineData("douchey", 3)]
    [InlineData("damns", 2)]
    [InlineData("damned", 2)]
    [InlineData("dammit", 2)]
    [InlineData("damnit", 2)]
    [InlineData("d*mn", 2)]
    [InlineData("h*ll", 2)]
    [InlineData("crappy", 2)]
    [InlineData("crappier", 2)]
    [InlineData("crapped", 2)]
    [InlineData("crapping", 2)]
    [InlineData("cr*p", 2)]
    [InlineData("asses", 2)]
    [InlineData("jackass", 2)]
    [InlineData("dumbass", 2)]
    [InlineData("dumbasses", 2)]
    [InlineData("smartass", 2)]
    [InlineData("asshat", 2)]
    [InlineData("daaamn", 2)]
    public void InflectedCompoundCensoredAndElongatedForms_MatchAtBaseSeverity(string text, int severity)
    {
        Assert.Equal(severity, SeverityOf(text));
    }

    [Theory]
    [InlineData("class")]
    [InlineData("classes")]
    [InlineData("classic")]
    [InlineData("bass")]
    [InlineData("basses")]
    [InlineData("glass")]
    [InlineData("mass")]
    [InlineData("massive")]
    [InlineData("pass")]
    [InlineData("passed")]
    [InlineData("passing")]
    [InlineData("assassin")]
    [InlineData("assassins")]
    [InlineData("assault")]
    [InlineData("assume")]
    [InlineData("assistant")]
    [InlineData("embassy")]
    [InlineData("passage")]
    [InlineData("embarrass")]
    [InlineData("hello")]
    [InlineData("hello there")]
    [InlineData("shell")]
    [InlineData("Scunthorpe")]
    [InlineData("cockpit")]
    [InlineData("Dickens")]
    [InlineData("Dickinson")]
    [InlineData("Michelle")]
    [InlineData("Cassius")]
    [InlineData("scraping")]
    [InlineData("therapist")]
    [InlineData("bass guitar class")]
    [InlineData("I love this class")]
    [InlineData("damning")]
    [InlineData("damnable")]
    [InlineData("damnedest")]
    [InlineData("hellish")]
    [InlineData("hellbent")]
    [InlineData("hellhole")]
    [InlineData("hellholes")]
    [InlineData("hells")]
    [InlineData("helluva")]
    [InlineData("craps")]
    [InlineData("crapola")]
    [InlineData("pricked")]
    [InlineData("pricking")]
    [InlineData("bastardly")]
    [InlineData("badass")]
    [InlineData("badasses")]
    [InlineData("kickass")]
    [InlineData("daaamning")]
    [InlineData("craaaps")]
    [InlineData("priiicked")]
    [InlineData("heeeellish")]
    public void FalsePositiveWordsAndNames_DoNotMatch(string text)
    {
        Assert.Empty(WordlistClassifier.Classify([Cue(text)]));
    }

    [Fact]
    public void Bullshit_StillOneSeverity4Entry_AndInflectionsAreCovered()
    {
        var plain = Assert.Single(WordlistClassifier.Classify([Cue("total bullshit")]));
        Assert.Equal(4, plain.Severity);
        var inflected = Assert.Single(WordlistClassifier.Classify([Cue("stop bullshitting")]));
        Assert.Equal(4, inflected.Severity);
    }

    [Fact]
    public void MultiSeverityCue_TakesHighestSeverity()
    {
        // Review 3 item 3: the highest matching severity wins (fucking sev5
        // beats damn sev2), so a strong-language-only filter hears the cue.
        var entry = Assert.Single(WordlistClassifier.Classify([Cue("damn it, fucking hell")]));
        Assert.Equal(5, entry.Severity);
    }
}
