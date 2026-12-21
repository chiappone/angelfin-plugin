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

    // ---- episode-aware gates (series filters wave 2a) ----

    [Theory]
    [InlineData("Breaking Bad S01E02 720p", 1, 2)]
    [InlineData("Breaking.Bad.S01E02.1080p.BluRay", 1, 2)]
    [InlineData("Breaking Bad S01-E02", 1, 2)]
    [InlineData("Breaking Bad S01_E02", 1, 2)]
    [InlineData("breaking bad s1e2", 1, 2)]
    [InlineData("Breaking Bad 1x02 720p", 1, 2)]
    [InlineData("Breaking Bad 01x2", 1, 2)]
    [InlineData("Breaking Bad Season 1 Episode 2", 1, 2)]
    [InlineData("Breaking Bad Season 01 Episode 02 720p", 1, 2)]
    [InlineData("Show S10E11", 10, 11)]
    public void MatchesEpisode_SameEpisodeMarker_Passes(string name, int season, int episode)
    {
        Assert.True(TitleMatchGate.MatchesEpisode(name, season, episode));
    }

    [Theory]
    [InlineData("Breaking Bad S01E01", 1, 2)]
    [InlineData("Breaking Bad S02E02", 1, 2)]
    [InlineData("Breaking Bad S01E03 720p", 1, 2)]
    [InlineData("Breaking Bad 1x03", 1, 2)]
    [InlineData("Breaking Bad Season 2 Episode 2", 1, 2)]
    [InlineData("Breaking Bad S01E01E02", 1, 2)]   // multi-episode release -> non-matching
    [InlineData("Breaking Bad S01E01-S01E02", 1, 1)] // multiple markers -> non-matching
    [InlineData("Fight Club 1999 720p", 1, 2)]     // no marker
    [InlineData("Fight Club", 1, 2)]
    public void MatchesEpisode_DifferentOrMissingMarker_Fails(string name, int season, int episode)
    {
        Assert.False(TitleMatchGate.MatchesEpisode(name, season, episode));
    }

    [Fact]
    public void MatchesEpisode_NullOrBlank_Fails()
    {
        Assert.False(TitleMatchGate.MatchesEpisode(null, 1, 2));
        Assert.False(TitleMatchGate.MatchesEpisode("", 1, 2));
        Assert.False(TitleMatchGate.MatchesEpisode("   ", 1, 2));
    }

    [Fact]
    public void MovieGate_StillRejectsEpisodeMarkedCandidates()
    {
        Assert.False(TitleMatchGate.MatchesYear("Breaking Bad S01E02 720p", 2008));
        Assert.Equal(int.MinValue, TitleMatchGate.Score("Breaking Bad", "Breaking Bad S01E02 720p", 2008));
    }

    [Fact]
    public void ScoreEpisode_RejectsReorderedTitleAndImpostorShow()
    {
        var exact = TitleMatchGate.ScoreEpisode(
            "Breaking Bad S01E02", "Breaking.Bad.S01E02.720p.BluRay", 1, 2);
        var reordered = TitleMatchGate.ScoreEpisode(
            "Breaking Bad S01E02", "Bad Breaking S01E02 720p", 1, 2);

        Assert.Equal(2, exact); // strict title gate (1) + normalized title substring (1)
        Assert.Equal(int.MinValue, reordered); // reordered title is not the same show

        Assert.Equal(int.MinValue, TitleMatchGate.ScoreEpisode(
            "Breaking Bad S01E02", "Breaking Bad S01E03 720p", 1, 2));
        Assert.Equal(int.MinValue, TitleMatchGate.ScoreEpisode(
            "Breaking Bad S01E02", "Fight Club S01E02 720p", 1, 2));
        Assert.Equal(int.MinValue, TitleMatchGate.ScoreEpisode(
            "Breaking Bad S01E02", "Breaking Bad 1999", 1, 2));

        // Live fixture 2026-12-19: a different series whose E01 is literally
        // titled "The Bear" — its name contains the request title as a suffix
        // but is not the requested show.
        const string impostor = "I Kill the Bear S01E01 The Bear 1080p AMZN WEB-DL DDP5 1 H 264-RAWR";
        Assert.False(TitleMatchGate.Matches("The Bear S01E01", impostor));
        Assert.Equal(int.MinValue, TitleMatchGate.ScoreEpisode("The Bear S01E01", impostor, 1, 1));
        Assert.Equal(2, TitleMatchGate.ScoreEpisode(
            "The Bear S01E01", "The.Bear.S01E01.WEBRip.x264-ION10", 1, 1));
    }
}
