using AngelFin.Plugin.Api;
using Jellyfin.Data.Enums;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Regression for the generation picker search: Jellyfin Series items are
/// folders (IsFolder == true), so the library query must NOT filter on
/// IsFolder = false — that silently excluded every series from
/// <c>GET /AngelFin/generation-search</c>.
/// </summary>
public sealed class AngelFinGenerationSearchQueryTests
{
    [Fact]
    public void BuildGenerationSearchQuery_DoesNotFilterOutFolders_SoSeriesAreIncluded()
    {
        var query = AngelFinGenerationJobsController.BuildGenerationSearchQuery();

        Assert.Null(query.IsFolder);
        Assert.True(query.Recursive);
        Assert.False(query.IsVirtualItem);
        Assert.Contains(BaseItemKind.Movie, query.IncludeItemTypes);
        Assert.Contains(BaseItemKind.Series, query.IncludeItemTypes);
    }

    [Fact]
    public void BuildGenerationSearchQuery_IncludesExactlyMoviesAndSeries()
    {
        var query = AngelFinGenerationJobsController.BuildGenerationSearchQuery();

        Assert.Equal(
            new[] { BaseItemKind.Movie, BaseItemKind.Series },
            query.IncludeItemTypes.OrderBy(k => k.ToString(), System.StringComparer.Ordinal).ToArray());
    }
}
