using AngelFin.Plugin.Generation.Subtitles;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

public sealed class SubtitleOnlyPathCoverageTests
{
    [Fact]
    public void SubtitleOnlyPath_LanguageComplete_VisualCategoriesNotAnalyzed()
    {
        var coverage = SubtitleOnlyPathCoverage.Build();

        Assert.Equal(DraftCoverage.Complete, coverage.Language);
        Assert.Equal(DraftCoverage.NotAnalyzed, coverage.SexNudity);
        Assert.Equal(DraftCoverage.NotAnalyzed, coverage.Violence);
        Assert.Equal(DraftCoverage.NotAnalyzed, coverage.Substances);
        Assert.Equal(DraftCoverage.NotAnalyzed, coverage.Misc);
    }

    [Fact]
    public void SubtitleOnlyPath_NeverClaimsVisualCoverage()
    {
        Assert.False(SubtitleOnlyPathCoverage.EstablishesVisualCoverage);
        Assert.All(SubtitleOnlyPathCoverage.Build().ToDictionary().Values, v =>
            Assert.NotEqual(DraftCoverage.Partial, v));
        // Visual categories must be notAnalyzed, never "complete": zero detections do not
        // establish that a movie is safe (spec §3.4).
        var dict = SubtitleOnlyPathCoverage.Build().ToDictionary();
        Assert.Equal(DraftCoverage.NotAnalyzed, dict["sexNudity"]);
        Assert.Equal(DraftCoverage.NotAnalyzed, dict["violence"]);
    }
}
