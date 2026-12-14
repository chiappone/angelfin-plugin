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

    [Theory]
    [InlineData("Female.Fight.Squad.A.K.A.Female.Fight.Club.2016.720p", 1999)] // conflicting year (live finding)
    [InlineData("Schooled S01E10 Theres No Fighting in Fight Club 1080p", 1999)] // TV episode
    [InlineData("Fight Club S02E05", 1999)]
    public void YearOrEpisodeConflicts_Fail(string name, int year)
    {
        Assert.False(TitleMatchGate.MatchesYear(name, year));
    }

    [Theory]
    [InlineData("Fight Club 1999 720p bluray", 1999)]
    [InlineData("Fight Club 720p bluray", 1999)] // no year in name — no conflict
    public void MatchingYearOrNoYear_Passes(string name, int year)
    {
        Assert.True(TitleMatchGate.MatchesYear(name, year));
    }

    [Fact]
    public void UnknownItemYear_NonEpisodeNames_Pass()
    {
        Assert.True(TitleMatchGate.MatchesYear("Fight Club 1999", null));
        Assert.False(TitleMatchGate.MatchesYear("Show S01E01", null)); // episode marker still fails
    }

    [Fact]
    public void Score_RanksCorrectMovieAboveTitleOnlyMatches()
    {
        // Live fixture from the "Fight Club" search results page.
        Assert.Equal(int.MinValue, TitleMatchGate.Score("Fight Club", "Fantasy Island B.J. Farley", 1999));
        Assert.Equal(int.MinValue, TitleMatchGate.Score("Fight Club", "Schooled S01E10 Theres No Fighting in Fight Club", 1999));
        Assert.Equal(int.MinValue, TitleMatchGate.Score("Fight Club", "Female.Fight.Squad.A.K.A.Female.Fight.Club.2016.720p", 1999));
        var correct = TitleMatchGate.Score("Fight Club", "Fight.Club.1999.REMASTERED.BDRip.x264", 1999);
        var weak = TitleMatchGate.Score("Fight Club", "Fight Club (translated from English)", 1999);
        Assert.True(correct > weak, $"correct={correct} should outrank weak={weak}");
        Assert.True(correct >= 3); // token(1) + year(2) + substring(1) — top of the list
    }
}
