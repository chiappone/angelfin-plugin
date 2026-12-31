using System.Linq;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class MaskedTokenResolverTests
{
    [Theory]
    [InlineData("G*d", "god")]
    [InlineData("Sh*t", "shit")]
    [InlineData("F*ck", "fuck")]
    [InlineData("F**k", "fuck")]
    [InlineData("B**ch", "bitch")]
    [InlineData("A**hole", "asshole")]
    [InlineData("*ss", "ass")]
    [InlineData("b*st*rd", "bastard")]
    [InlineData("f*ck*ng", "fucking")]
    [InlineData("j*sus", "jesus")]
    [InlineData("chr*st", "christ")]
    [InlineData("L*rd", "lord")]
    [InlineData("p*ssy", "pussy")]
    [InlineData("D*psh*t", "dipshit")]
    [InlineData("G*dd*mn", "goddamn")]
    [InlineData("*ssh*l*", "asshole")]
    [InlineData("th*", "the")]
    public void Resolve_MaskedToken_ReturnsCanonicalWord(string token, string expected)
    {
        var resolved = MaskedTokenResolver.Resolve(token);

        Assert.Contains(expected, resolved);
    }

    [Fact]
    public void Resolve_UnresolvableMask_ReturnsEmpty()
    {
        Assert.Empty(MaskedTokenResolver.Resolve("z*z*z"));
        Assert.Empty(MaskedTokenResolver.Resolve("***x***"));
        Assert.Empty(MaskedTokenResolver.Resolve("plain"));
    }

    [Fact]
    public void BuildMaskPattern_ExactLength_OneClassPerMaskCharacter()
    {
        Assert.Equal("g[a-z]{1}d", MaskedTokenResolver.BuildMaskPattern("G*d", flexibleRuns: false));
        Assert.Equal("b[a-z]{2}ch", MaskedTokenResolver.BuildMaskPattern("B**ch", flexibleRuns: false));
        Assert.Equal("g[a-z]{1,2}d", MaskedTokenResolver.BuildMaskPattern("G*d", flexibleRuns: true));
        Assert.Equal("b[a-z]{1,3}ch", MaskedTokenResolver.BuildMaskPattern("B**ch", flexibleRuns: true));
    }

    [Fact]
    public void BuildTokenPattern_ResolvedToken_UsesExactCandidateAlternation()
    {
        var pattern = MaskedTokenResolver.BuildTokenPattern("G*d", flexibleRuns: false);

        Assert.Equal("(?:god)", pattern);
    }

    [Fact]
    public void Vocabulary_ExposesWordlistWords_AndCuratedSupplement()
    {
        var vocabulary = MaskedTokenResolver.Vocabulary;

        Assert.Contains("shit", vocabulary);
        Assert.Contains("fuck", vocabulary);
        Assert.Contains("motherfucker", vocabulary);
        Assert.Contains("god", vocabulary);
        Assert.Contains("pussy", vocabulary);
        Assert.Contains("the", vocabulary);
        Assert.DoesNotContain("profanity", vocabulary);
        Assert.True(vocabulary.Distinct().Count() == vocabulary.Count);
    }

    [Fact]
    public void WordlistClassifier_Vocabulary_ContainsBaseWords_WithoutChangingClassification()
    {
        var vocabulary = WordlistClassifier.Vocabulary;

        Assert.Contains("shit", vocabulary);
        Assert.Contains("fuck", vocabulary);
        Assert.Contains("god", vocabulary);
        Assert.Contains("jesus", vocabulary);
        Assert.Contains("christ", vocabulary);
        Assert.DoesNotContain(" ", vocabulary);
    }
}
