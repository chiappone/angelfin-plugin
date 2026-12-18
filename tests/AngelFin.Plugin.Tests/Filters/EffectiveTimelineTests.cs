using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using Xunit;

namespace AngelFin.Plugin.Tests.Filters;

/// <summary>EffectiveTimeline projection helper (series filters contract §1.2).</summary>
public class EffectiveTimelineTests
{
    private static FilterDocument SeriesDoc() => new()
    {
        SchemaVersion = 3,
        FilterId = "flt_breaking-bad_2008",
        RevisionId = "rev-9",
        Revision = 4,
        Work = new WorkInfo { TmdbId = 1396, Title = "Breaking Bad", Year = 2008, MediaType = "series" },
        Meta = new FilterMeta { Label = "Series" },
        Episodes = new List<FilterEpisode>
        {
            new()
            {
                SeasonNumber = 1,
                EpisodeNumber = 1,
                EpisodeTitle = "Pilot",
                Edition = new EditionInfo { Name = "theatrical", RuntimeMs = 3_480_000, AudioLanguage = "eng" },
                Coverage = new CoverageInfo { Language = "complete" },
                Entries = new List<FilterEntry>
                {
                    new() { StartMs = 1000, EndMs = 2000, RecommendedAction = "skip", Category = "violence", Severity = 2 }
                }
            }
        }
    };

    [Fact]
    public void ForEpisode_ProjectsEpisodeTimeline_AndKeepsSeriesIdentity()
    {
        var document = SeriesDoc();
        var episode = document.Episodes![0];

        var timeline = EffectiveTimeline.ForEpisode(document, episode);

        Assert.Equal(3, timeline.SchemaVersion);
        Assert.Equal("flt_breaking-bad_2008", timeline.FilterId);
        Assert.Equal("rev-9", timeline.RevisionId);
        Assert.Equal(4, timeline.Revision);
        Assert.Same(document.Work, timeline.Work);
        Assert.Same(document.Meta, timeline.Meta);
        Assert.Equal(3_480_000, timeline.Edition.RuntimeMs);
        Assert.Equal("theatrical", timeline.Edition.Name);
        Assert.Equal("eng", timeline.Edition.AudioLanguage);
        Assert.Equal("complete", timeline.Coverage?.Language);
        Assert.Single(timeline.Entries);
        Assert.Null(timeline.Episodes);
    }

    [Fact]
    public void IsSeriesDocument_TrueOnlyWithEpisodeBlocks()
    {
        Assert.True(EffectiveTimeline.IsSeriesDocument(SeriesDoc()));
        Assert.False(EffectiveTimeline.IsSeriesDocument(new FilterDocument { Episodes = null }));
        Assert.False(EffectiveTimeline.IsSeriesDocument(new FilterDocument { Episodes = new List<FilterEpisode>() }));
        Assert.False(EffectiveTimeline.IsSeriesDocument(new FilterDocument()));
    }
}
