using AngelFin.Plugin.Generation.Subtitles;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

/// <summary>
/// Title-match gate for subtitlecat candidates: a wrong-title match is an
/// English file that passes the language gate while the classifiers silently
/// work on another movie's dialogue (live: "Fight Club" got Fantasy Island).
/// </summary>
public sealed class TitleMatchGateTests
{
    [Theory]
    [InlineData("Fight Club", "fight club 1999 720p bluray")]
    [InlineData("Fight Club", "Fight Club (translated from English)")]
    [InlineData("Fight Club", "Fight.Club.1999.REMASTERED")]
    [InlineData("The Dark Knight", "The Dark Knight 2008")]
    public void MatchingNames_Pass(string title, string name)
    {
        Assert.True(TitleMatchGate.Matches(title, name));
    }

    [Theory]
    [InlineData("Fight Club", "Fantasy Island B.J. Farley")]
    [InlineData("Fight Club", "The Fight")] // one token missing
    [InlineData("Wuthering Heights", "Wuthering")]
    public void WrongTitles_Fail(string title, string name)
    {
        Assert.False(TitleMatchGate.Matches(title, name));
    }

    [Fact]
    public void EmptyOrNullName_Fails()
    {
        Assert.False(TitleMatchGate.Matches("Fight Club", null));
        Assert.False(TitleMatchGate.Matches("Fight Club", ""));
        Assert.False(TitleMatchGate.Matches("Fight Club", "   "));
    }

    [Fact]
    public void TitleWithoutSignificantTokens_CannotBeGated_Passes()
    {
        // "It" — no token ≥ 3 chars; a gate would reject everything.
        Assert.True(TitleMatchGate.Matches("It", "some other movie"));
    }
}
