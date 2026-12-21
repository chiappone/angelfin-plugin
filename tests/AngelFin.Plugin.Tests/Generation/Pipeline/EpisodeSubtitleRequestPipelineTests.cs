using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Pipeline;

/// <summary>
/// Series filters wave 2a: GenerationPipeline.ExecuteAcquireSubtitlesAsync
/// sends "Series SxxEyy" as the subtitle request title for episode items,
/// passes ItemId/SeasonNumber/EpisodeNumber, and movie requests keep the
/// item's own title; an episode still writes a schemaVersion 1 intermediate
/// draft with work.mediaType "Episode".
/// </summary>
public sealed class EpisodeSubtitleRequestPipelineTests : GateMatrixHarness
{
    private static readonly string TestSrt = Srt(
        (1_000, 2_000, "What the hell"),
        (5_000, 6_500, "Get out of my way, damn it"));

    private sealed class CapturingSubtitleAcquisition : ISubtitleAcquisitionService
    {
        public List<SubtitleAcquisitionRequest> Requests { get; } = [];

        public Task<SubtitleAcquisitionResult> AcquireAsync(
            SubtitleAcquisitionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new SubtitleAcquisitionResult(
                TestSrt, SubtitleAcquisitionSource.Embedded, 0));
        }
    }

    private static GenerationItemInfo EpisodeItem(string itemId = "ep-item-1") =>
        new(
            itemId,
            "Pilot",
            2008,
            "Episode",
            2_900_000,
            null,
            SeriesTitle: "Breaking Bad",
            SeriesTmdbId: 1396,
            SeriesYear: 2008,
            SeasonNumber: 1,
            EpisodeNumber: 1,
            SeriesImdbId: "tt0903747");

    private async Task<(FilterDocument Document, string DraftJson, List<SubtitleAcquisitionRequest> Requests)>
        RunPipelineAsync(GenerationItemInfo item)
    {
        var subtitles = new CapturingSubtitleAcquisition();
        var store = NewConfigStore();
        var pipeline = NewRealPipeline(subtitles, new FakeItemProvisioner(item), store, Dir);

        var job = new GenerationJob(
            "job-under-test", item.ItemId, null, ["language", "violence"], "dedupe",
            GenerationJobStatus.Running, DateTimeOffset.UnixEpoch, null, [], null);
        var workDir = Path.Combine(Dir, "job-under-test");
        Directory.CreateDirectory(workDir);
        var completed = new Dictionary<string, GenerationStageState>(StringComparer.Ordinal);
        string? draftPath = null;

        foreach (var stage in pipeline.Stages)
        {
            var outcome = await pipeline.ExecuteStageAsync(
                new GenerationStageContext(job, store.Get(), stage, completed, workDir),
                CancellationToken.None);
            Assert.True(outcome.Succeeded, $"{stage.StageId}: {outcome.Detail}");
            completed[stage.StageId] = new GenerationStageState(
                stage.StageId, GenerationStageStatus.Completed, outcome.Detail, DateTimeOffset.UnixEpoch);
            if (outcome.DraftPath is not null)
            {
                draftPath = outcome.DraftPath;
            }
        }

        Assert.NotNull(draftPath);
        var draftJson = File.ReadAllText(draftPath!);
        return (JsonSerializer.Deserialize<FilterDocument>(draftJson)!, draftJson, subtitles.Requests);
    }

    [Fact]
    public async Task EpisodeItem_RequestsSeriesSxxEyy_WithItemIdAndCoordinates()
    {
        var item = EpisodeItem();

        var (document, _, requests) = await RunPipelineAsync(item);

        var request = Assert.Single(requests);
        Assert.Equal("Breaking Bad S01E01", request.Title);
        Assert.Equal("ep-item-1", request.ItemId);
        Assert.Equal(2008, request.Year);
        Assert.Equal(1, request.SeasonNumber);
        Assert.Equal(1, request.EpisodeNumber);
        Assert.Equal(2_900_000, request.RuntimeMs);
        Assert.Equal("english", request.PreferredLanguage);

        // Intermediate per-episode draft stays schemaVersion 1 with the
        // episode's own metadata; series assembly is a later (runner) concern.
        Assert.Equal(1, document.SchemaVersion);
        Assert.Equal("Episode", document.Work.MediaType);
        Assert.Equal("Pilot", document.Work.Title);
        Assert.Equal(2008, document.Work.Year);
        Assert.Equal(2_900_000, document.Edition.RuntimeMs);
    }

    [Fact]
    public async Task EpisodeItem_ZeroPadsSeasonAndEpisode()
    {
        var item = EpisodeItem() with { SeasonNumber = 2, EpisodeNumber = 10 };

        var (_, _, requests) = await RunPipelineAsync(item);

        var request = Assert.Single(requests);
        Assert.Equal("Breaking Bad S02E10", request.Title);
        Assert.Equal(2, request.SeasonNumber);
        Assert.Equal(10, request.EpisodeNumber);
    }

    [Fact]
    public async Task EpisodeItem_WithoutSeriesTitle_FallsBackToEpisodeTitle()
    {
        var item = EpisodeItem() with { SeriesTitle = null };

        var (_, _, requests) = await RunPipelineAsync(item);

        var request = Assert.Single(requests);
        Assert.Equal("Pilot", request.Title);
        Assert.Equal("ep-item-1", request.ItemId);
        Assert.Equal(1, request.SeasonNumber);
        Assert.Equal(1, request.EpisodeNumber);
    }

    [Fact]
    public async Task MovieItem_RequestTitleUnchanged_AndItemIdPassed()
    {
        var item = MovieItem();

        var (document, _, requests) = await RunPipelineAsync(item);

        var request = Assert.Single(requests);
        Assert.Equal("Test Movie", request.Title);
        Assert.Equal("item1", request.ItemId);
        Assert.Equal(2026, request.Year);
        Assert.Null(request.SeasonNumber);
        Assert.Null(request.EpisodeNumber);
        Assert.Equal(MovieItem().RuntimeMs, request.RuntimeMs);

        Assert.Equal(1, document.SchemaVersion);
        Assert.Equal("movie", document.Work.MediaType);
        Assert.Equal("Test Movie", document.Work.Title);
    }
}
