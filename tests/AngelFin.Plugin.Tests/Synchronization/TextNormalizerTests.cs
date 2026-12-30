using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class TextNormalizerTests
{
    [Fact]
    public void Normalize_CasePunctuationAndWhitespace()
    {
        Assert.Equal("hello world", TextNormalizer.Normalize("  Hello,   WORLD!  "));
        Assert.Null(TextNormalizer.Normalize(""));
        Assert.Null(TextNormalizer.Normalize("   "));
        Assert.Null(TextNormalizer.Normalize("!!! ??? ---"));
    }

    [Fact]
    public void Normalize_ReplacesTypographicQuotesAndApostrophes()
    {
        // Typographic apostrophe becomes ASCII then a separator on both sides.
        Assert.Equal("don t stop", TextNormalizer.Normalize("Don’t stop"));
        Assert.Equal("don t stop", TextNormalizer.Normalize("Don't stop"));
        Assert.Equal("she said hello", TextNormalizer.Normalize("She said “hello”"));
    }

    [Fact]
    public void Normalize_StripsHtmlTagsAndSdhAnnotations()
    {
        Assert.Equal("hello world", TextNormalizer.Normalize("Hello <i>world</i>"));
        Assert.Equal("hello world", TextNormalizer.Normalize("[door slams] Hello (laughing) world"));
        Assert.Equal("hello world", TextNormalizer.Normalize(">> Hello ♪ world <<"));
        Assert.Equal("hello there", TextNormalizer.Normalize("- Hello there"));
        Assert.Equal("hello there", TextNormalizer.Normalize("-- Hello there"));
    }

    [Fact]
    public void MatchForm_PreservesMaskCharacters()
    {
        Assert.Equal("f*ck you", TextNormalizer.MatchForm("F*ck you!"));
        Assert.Equal("sh*t", TextNormalizer.MatchForm("sh*t"));
        Assert.Equal("f ck you", TextNormalizer.Normalize("F*ck you!"));
    }

    [Theory]
    [InlineData("F*ck you", "Fuck you")]
    [InlineData("F*ck you", "F**k you")]
    [InlineData("F**k you", "Fuck you")]
    [InlineData("sh*t happens", "shit happens")]
    [InlineData("sh*t happens", "sh*t happens")]
    public void Matches_HandlesMaskedWildcards(string anchorRaw, string cueRaw)
    {
        var anchorNorm = TextNormalizer.Normalize(anchorRaw)!;
        var cueNorm = TextNormalizer.Normalize(cueRaw)!;
        Assert.True(TextNormalizer.Matches(
            anchorNorm, cueNorm, TextNormalizer.MatchForm(anchorRaw), TextNormalizer.IsTruncated(anchorRaw), TextNormalizer.MatchForm(cueRaw)));
    }

    [Fact]
    public void Matches_ExpandsElongation()
    {
        var anchor = TextNormalizer.Normalize("fuck you")!;
        var cue = TextNormalizer.Normalize("fuuuck you")!;
        Assert.True(TextNormalizer.Matches(anchor, cue));
        Assert.Equal("fuck you", TextNormalizer.CollapseElongation("fuuuck you"));
    }

    [Fact]
    public void Matches_HandlesEllipsisTruncationOnlyWhenFlagged()
    {
        var anchorRaw = "I am the danger...";
        var anchor = TextNormalizer.Normalize(anchorRaw)!;
        var cue = TextNormalizer.Normalize("I am the danger now")!;
        Assert.True(TextNormalizer.IsTruncated(anchorRaw));
        Assert.True(TextNormalizer.Matches(anchor, cue, TextNormalizer.MatchForm(anchorRaw), truncated: true));
        Assert.False(TextNormalizer.Matches(anchor, cue, TextNormalizer.MatchForm(anchorRaw), truncated: false));
    }

    [Fact]
    public void Matches_SingleTokenPrefixOrWildcard_IsNotAllowed()
    {
        Assert.False(TextNormalizer.Matches("hello", "hello world", truncated: true));
        Assert.False(TextNormalizer.Matches("hello", "hello there"));
        Assert.True(TextNormalizer.Matches("hello", "hello"));
    }

    [Theory]
    [InlineData("profanity")]
    [InlineData("language")]
    [InlineData("Language - profanity")]
    [InlineData("strong language")]
    [InlineData("dialogue")]
    [InlineData("mute")]
    [InlineData("swearing")]
    [InlineData("sexual references")]
    [InlineData("   ")]
    [InlineData(null)]
    public void GenericLabels_AreRejected(string? label)
    {
        Assert.True(TextNormalizer.IsGenericLabel(label));
        Assert.False(TextNormalizer.IsDistinctiveLabel(label, out _, out _));
    }

    [Theory]
    [InlineData("fuck")] // < 8 chars
    [InlineData("fuck me")] // 7 chars
    [InlineData("profanity")] // generic
    [InlineData("hello")] // 1 token
    public void ShortOrOneTokenLabels_AreNotDistinctive(string label)
    {
        Assert.False(TextNormalizer.IsDistinctiveLabel(label, out _, out _));
    }

    [Fact]
    public void DistinctiveDialogueLabel_IsAccepted()
    {
        Assert.True(TextNormalizer.IsDistinctiveLabel("Hold the door, please", out var canonical, out var matchForm));
        Assert.Equal("hold the door please", canonical);
        Assert.Equal("hold the door please", matchForm);
        Assert.Equal(4, TextNormalizer.TokenCount(canonical));
    }
}
