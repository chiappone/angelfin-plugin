using AngelFin.Plugin.Matching;

namespace AngelFin.Plugin.Tests.Matching;

public class EditionMatchPredicateTests
{
    private const string Tmdb = "1234";
    private const long Runtime = 6_000_000; // 100 minutes

    [Fact]
    public void Exact_Id_And_Runtime_Match_Is_Confirmed()
    {
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, Tmdb, Runtime, null));
    }

    [Fact]
    public void Runtime_Diff_Exactly_At_60s_Is_Confirmed()
    {
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, Tmdb, Runtime + 60_000, null));
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime - 60_000, null, Tmdb, Runtime, null));
    }

    [Fact]
    public void Runtime_Diff_Of_61s_Is_Unconfirmed()
    {
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, Tmdb, Runtime + 60_001, null));
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime - 60_001, null, Tmdb, Runtime, null));
    }

    [Fact]
    public void Matching_Label_When_Both_Declared_Is_Confirmed()
    {
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, "Theatrical", Tmdb, Runtime, "Theatrical"));
    }

    [Fact]
    public void Mismatched_Label_When_Both_Declared_Is_Unconfirmed()
    {
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, "Theatrical", Tmdb, Runtime, "Extended"));
    }

    [Fact]
    public void Label_On_Only_One_Side_Is_Ignored()
    {
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, "Theatrical", Tmdb, Runtime, null));
        Assert.Equal(MatchOutcome.Confirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, Tmdb, Runtime, "Theatrical"));
    }

    [Fact]
    public void Missing_Local_Runtime_Is_Unconfirmed_Not_Confirmed()
    {
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, null, null, Tmdb, Runtime, null));
    }

    [Fact]
    public void Missing_Edition_Runtime_Is_Unconfirmed_Not_Confirmed()
    {
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, Tmdb, null, null));
    }

    [Fact]
    public void Missing_Runtime_And_Label_Mismatch_Still_Unconfirmed()
    {
        Assert.Equal(MatchOutcome.Unconfirmed,
            EditionMatchPredicate.Match(Tmdb, null, "A", Tmdb, null, "B"));
    }

    [Fact]
    public void Different_Tmdb_Ids_Are_Incompatible()
    {
        Assert.Equal(MatchOutcome.Incompatible,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, "9999", Runtime, null));
    }

    [Fact]
    public void Missing_Tmdb_Id_On_Either_Side_Is_Incompatible()
    {
        Assert.Equal(MatchOutcome.Incompatible,
            EditionMatchPredicate.Match(null, Runtime, null, Tmdb, Runtime, null));
        Assert.Equal(MatchOutcome.Incompatible,
            EditionMatchPredicate.Match(Tmdb, Runtime, null, null, Runtime, null));
    }

    [Fact]
    public void Title_Year_Fallback_Resolution_Never_Confirms()
    {
        // A low-confidence title+year resolution has no TMDB id, so it can never
        // drive enforcement — the predicate returns Incompatible.
        var resolution = WorkResolver.Resolve(new Dictionary<string, string>(), "T", 2000);
        Assert.False(resolution.IsConfirmed);
        Assert.Equal(MatchOutcome.Incompatible,
            EditionMatchPredicate.Match(resolution.TmdbId, Runtime, null, Tmdb, Runtime, null));
    }
}
