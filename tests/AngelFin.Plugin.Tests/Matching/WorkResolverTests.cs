using AngelFin.Plugin.Matching;

namespace AngelFin.Plugin.Tests.Matching;

public class WorkResolverTests
{
    [Fact]
    public void ProviderIds_Win_And_Set_Confidence()
    {
        var resolution = WorkResolver.Resolve(
            new Dictionary<string, string> { ["Tmdb"] = "1234", ["Imdb"] = "tt0005678" },
            "Some Title", 1939);

        Assert.Equal(WorkResolutionConfidence.ProviderIds, resolution.Confidence);
        Assert.Equal("1234", resolution.TmdbId);
        Assert.Equal("tt0005678", resolution.ImdbId);
        Assert.True(resolution.IsConfirmed);
    }

    [Fact]
    public void ProviderIds_Lookup_Is_Case_Insensitive()
    {
        var resolution = WorkResolver.Resolve(
            new Dictionary<string, string> { ["tmdb"] = " 42 " }, null, null);

        Assert.Equal("42", resolution.TmdbId);
        Assert.Equal(WorkResolutionConfidence.ProviderIds, resolution.Confidence);
    }

    [Fact]
    public void Title_Year_Used_Only_As_Fallback_And_Logs_Low_Confidence()
    {
        string? logged = null;
        var resolution = WorkResolver.Resolve(
            new Dictionary<string, string>(), "Wuthering Heights", 1939, m => logged = m);

        Assert.Equal(WorkResolutionConfidence.TitleYearFallback, resolution.Confidence);
        Assert.False(resolution.IsConfirmed);
        Assert.Null(resolution.TmdbId);
        Assert.Equal("Wuthering Heights", resolution.Title);
        Assert.Equal(1939, resolution.Year);
        Assert.NotNull(logged);
        Assert.Contains("resolution=low-confidence", logged);
    }

    [Fact]
    public void Title_Without_Year_Does_Not_Fallback()
    {
        var resolution = WorkResolver.Resolve(new Dictionary<string, string>(), "Some Movie", null);
        Assert.Equal(WorkResolutionConfidence.None, resolution.Confidence);
    }

    [Fact]
    public void Nothing_At_All_Returns_None()
    {
        var resolution = WorkResolver.Resolve(null, null, null);
        Assert.Equal(WorkResolutionConfidence.None, resolution.Confidence);
    }

    [Fact]
    public void Blank_Provider_Ids_Are_Ignored()
    {
        var resolution = WorkResolver.Resolve(
            new Dictionary<string, string> { ["Tmdb"] = "  ", ["Imdb"] = "" }, "T", 2000);
        Assert.Equal(WorkResolutionConfidence.TitleYearFallback, resolution.Confidence);
    }
}
