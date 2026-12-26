using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Taglines;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// <see cref="TaglineIndicatorService"/>: reconcile skip guard, directory-load
/// reconcile, restore on filter removal, and the metadata-refresh hook
/// (apply / idempotent / restore / error swallowing).
/// </summary>
public sealed class TaglineIndicatorServiceTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly string _filtersDir;
    private readonly string _stateDir;
    private readonly FakeTaglineLibrary _library = new();
    private readonly TaglineStateStore _stateStore;
    private readonly FilterLoader _loader;
    private readonly TaglineIndicatorService _service;

    public TaglineIndicatorServiceTests()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "angelfin-tagline-service-tests", Guid.NewGuid().ToString("N"));
        _filtersDir = Path.Combine(root, "filters");
        _stateDir = Path.Combine(root, "state");
        Directory.CreateDirectory(_filtersDir);
        _loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions
        {
            FilterDataDirectory = _filtersDir
        });
        _stateStore = new TaglineStateStore(_stateDir);
        _service = new TaglineIndicatorService(
            _library,
            _loader,
            _filtersDir,
            _stateStore,
            NullLogger<TaglineIndicatorService>.Instance,
            () => FixedNow);
    }

    public void Dispose()
    {
        try
        {
            var root = Path.GetDirectoryName(_filtersDir);
            if (root is not null && Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private int _writeSeq;

    private string WriteFilter(string fileName, FilterDocument document)
    {
        var path = Path.Combine(_filtersDir, fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(document));
        // Move the mtime strictly forward so a fast rewrite is always seen by
        // the FilterLoader's (count, max LastWriteTimeUtc) directory fingerprint.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(1).AddSeconds(++_writeSeq));
        return path;
    }

    private static Movie NewMovieItem(string? tagline = "Come undone.")
    {
        return new Movie
        {
            Id = Guid.Parse("290fed73cf9bb53cb387da3ed40523a2"),
            Name = "Wuthering Heights",
            Tagline = tagline,
            ProductionYear = 2026,
            RunTimeTicks = TaglineTestData.MovieRuntime * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = "1316092"
            }
        };
    }

    // ---- reconcile ----

    [Fact]
    public void Reconcile_WhenFilterDirectoryUnset_SkipsRun()
    {
        var service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions()),
            filterDataDirectory: null,
            _stateStore,
            NullLogger<TaglineIndicatorService>.Instance);
        _library.AddMovie(TaglineTestData.Movie());

        var summary = service.Reconcile();

        Assert.True(summary.SkippedRun);
        Assert.Empty(_library.Updates);
    }

    [Fact]
    public void Reconcile_WhenFilterDirectoryMissing_SkipsRun()
    {
        var missing = Path.Combine(_filtersDir, "does-not-exist");
        var service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = missing }),
            missing,
            _stateStore,
            NullLogger<TaglineIndicatorService>.Instance);
        _library.AddMovie(TaglineTestData.Movie());

        var summary = service.Reconcile();

        Assert.True(summary.SkippedRun);
        Assert.Empty(_library.Updates);
    }

    [Fact]
    public void Reconcile_AppliesIndicatorToFilteredMovie()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());

        var summary = _service.Reconcile();

        Assert.False(summary.SkippedRun);
        Assert.Equal(1, summary.Applied);
        Assert.Equal(1, summary.Documents);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Equal("Come undone.", _stateStore.Load().Records[movie.ItemGuid].OriginalTagline);
    }

    [Fact]
    public void Reconcile_RestoresWhenFilterFileRemoved()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        var path = WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _service.Reconcile();
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);

        File.Delete(path);
        var summary = _service.Reconcile();

        Assert.Equal(1, summary.Restored);
        Assert.Equal("Come undone.", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void Reconcile_RestoresWhenFilterRuntimeNoLongerMatches()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _service.Reconcile();

        WriteFilter(
            "wuthering-heights.json",
            TaglineTestData.MovieDocument(runtimeMs: TaglineTestData.MovieRuntime + 500_000));
        var summary = _service.Reconcile();

        Assert.Equal(1, summary.Restored);
        Assert.Equal("Come undone.", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void Reconcile_QuarantinedDocumentDoesNotApply()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        File.WriteAllText(Path.Combine(_filtersDir, "broken.json"), "{ not a filter document");

        var summary = _service.Reconcile();

        Assert.Equal(0, summary.Documents);
        Assert.Equal(0, summary.Applied);
        Assert.Equal("Come undone.", _library.Current(movie.ItemGuid)!.Tagline);
    }

    [Fact]
    public void Reconcile_ReportsLoadedDocumentCount()
    {
        _library.AddMovie(TaglineTestData.Movie());
        WriteFilter("a.json", TaglineTestData.MovieDocument(filterId: "flt_a"));
        WriteFilter("b.json", TaglineTestData.MovieDocument(filterId: "flt_b"));

        var summary = _service.Reconcile();

        Assert.Equal(2, summary.Documents);
        Assert.Equal(1, summary.Applied);
    }

    [Fact]
    public void Reconcile_SeriesFilter_TagsEpisodeAndSeries()
    {
        var series = TaglineTestData.SeriesItem(tagline: "Series original");
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        _library.AddSeries(series, ep1);
        WriteFilter("the-bear.json", TaglineTestData.SeriesDocument());

        var summary = _service.Reconcile();

        Assert.Equal(2, summary.Applied);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(ep1.ItemGuid)!.Tagline);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(series.ItemGuid)!.Tagline);
    }

    // ---- metadata-refresh hook ----

    [Fact]
    public async Task Refresh_ReadyMovie_AppliesIndicator_AndRecordsOriginal()
    {
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        var item = NewMovieItem("Come undone.");

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
        var record = _stateStore.Load().Records[item.Id.ToString("N")];
        Assert.Equal("Come undone.", record.OriginalTagline);
    }

    [Fact]
    public async Task Refresh_AlreadyIndicator_IsIdempotent_ReturnsNone()
    {
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.AddMovie(TaglineTestData.Movie(tagline: TaglineIndicator.AppliedText));
        var item = NewMovieItem(TaglineIndicator.AppliedText);

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public async Task Refresh_NotReadyWithRecord_RestoresOriginal_AndDropsRecord()
    {
        var path = WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        var item = NewMovieItem("Come undone.");
        await _service.ApplyOnRefreshAsync(item, CancellationToken.None);
        File.Delete(path);

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal("Come undone.", item.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public async Task Refresh_NotReadyWithoutRecord_LeavesIndicatorAlone()
    {
        _library.AddMovie(TaglineTestData.Movie(tagline: TaglineIndicator.AppliedText));
        var item = NewMovieItem(TaglineIndicator.AppliedText);

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
    }

    [Fact]
    public async Task Refresh_NotReadyUserEditedTagline_LeavesItemAlone_DropsRecord()
    {
        var path = WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        var item = NewMovieItem("Come undone.");
        await _service.ApplyOnRefreshAsync(item, CancellationToken.None);
        File.Delete(path);
        item.Tagline = "User edited";

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("User edited", item.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public async Task Refresh_SeriesWithReadyEpisode_AppliesIndicator()
    {
        WriteFilter("the-bear.json", TaglineTestData.SeriesDocument());
        var series = TaglineTestData.SeriesItem(tagline: "Series original");
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        var ep2 = TaglineTestData.Episode(
            TaglineTestData.Episode2Guid, season: 1, episode: 2, runtimeMs: 1_879_807, tagline: "Ep2 original");
        _library.AddSeries(series, ep1, ep2);
        var item = new Series
        {
            Id = Guid.Parse(TaglineTestData.SeriesGuid),
            Name = "The Bear",
            Tagline = "Series original",
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = "136315"
            }
        };

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
        Assert.Equal("Series original", _stateStore.Load().Records[item.Id.ToString("N")].OriginalTagline);
    }

    [Fact]
    public async Task Refresh_EpisodeReady_AppliesIndicator()
    {
        WriteFilter("the-bear.json", TaglineTestData.SeriesDocument());
        var series = TaglineTestData.SeriesItem();
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        _library.AddSeries(series, ep1);
        var item = new Episode
        {
            Id = Guid.Parse(TaglineTestData.Episode1Guid),
            Name = "System",
            Tagline = "Ep1 original",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            RunTimeTicks = TaglineTestData.EpisodeRuntime * TimeSpan.TicksPerMillisecond
        };

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
        Assert.Equal("Ep1 original", _stateStore.Load().Records[item.Id.ToString("N")].OriginalTagline);
    }

    [Fact]
    public async Task Refresh_UnmatchedItem_ReturnsNone()
    {
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.AddMovie(TaglineTestData.Movie(
            guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", tmdbId: 999999, tagline: "Other original"));
        var item = new Movie
        {
            Id = Guid.Parse("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            Name = "Unfiltered",
            Tagline = "Other original",
            RunTimeTicks = TaglineTestData.MovieRuntime * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = "999999"
            }
        };

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("Other original", item.Tagline);
    }

    [Fact]
    public async Task Refresh_WhenFilterDirectoryUnset_ReturnsNone()
    {
        var service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions()),
            filterDataDirectory: null,
            _stateStore,
            NullLogger<TaglineIndicatorService>.Instance);
        var item = NewMovieItem("Come undone.");

        var update = await service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("Come undone.", item.Tagline);
    }

    [Fact]
    public async Task Refresh_SwallowsDescribeFailure_ReturnsNone()
    {
        WriteFilter("wuthering-heights.json", TaglineTestData.MovieDocument());
        _library.ThrowOnDescribe = true;
        var item = NewMovieItem("Come undone.");

        var update = await _service.ApplyOnRefreshAsync(item, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("Come undone.", item.Tagline);
    }

    [Fact]
    public async Task Refresh_NullItem_ReturnsNone()
    {
        var update = await _service.ApplyOnRefreshAsync(null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
    }
}
