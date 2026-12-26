using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Taglines;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// Custom metadata provider: implements the Movie/Series/Episode provider
/// interfaces, has a trivial constructor, applies/restores via the service,
/// and swallows every error (returns ItemUpdateType.None).
/// </summary>
public sealed class AngelFinTaglineMetadataProviderTests : IDisposable
{
    private readonly string _root;
    private readonly string _filtersDir;
    private readonly string _stateDir;
    private readonly FakeTaglineLibrary _library = new();
    private readonly TaglineStateStore _stateStore;
    private readonly TaglineIndicatorService _service;
    private readonly TaglineIndicatorService? _priorStatic;

    public AngelFinTaglineMetadataProviderTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(), "angelfin-tagline-provider-tests", Guid.NewGuid().ToString("N"));
        _filtersDir = Path.Combine(_root, "filters");
        _stateDir = Path.Combine(_root, "state");
        Directory.CreateDirectory(_filtersDir);
        _stateStore = new TaglineStateStore(_stateDir);
        _service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filtersDir }),
            _filtersDir,
            _stateStore,
            NullLogger<TaglineIndicatorService>.Instance,
            () => new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        _priorStatic = AngelFinRuntime.TaglineIndicator;
    }

    public void Dispose()
    {
        AngelFinRuntime.TaglineIndicator = _priorStatic;
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private void WriteMovieFilter()
    {
        File.WriteAllText(
            Path.Combine(_filtersDir, "wuthering-heights.json"),
            JsonSerializer.Serialize(TaglineTestData.MovieDocument()));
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

    [Fact]
    public void Provider_ImplementsAllThreeCustomProviderInterfaces()
    {
        var provider = new AngelFinTaglineMetadataProvider();

        Assert.IsAssignableFrom<ICustomMetadataProvider<Movie>>(provider);
        Assert.IsAssignableFrom<ICustomMetadataProvider<MediaBrowser.Controller.Entities.TV.Series>>(provider);
        Assert.IsAssignableFrom<ICustomMetadataProvider<MediaBrowser.Controller.Entities.TV.Episode>>(provider);
        Assert.False(string.IsNullOrWhiteSpace(((IMetadataProvider)provider).Name));
        Assert.NotNull(typeof(AngelFinTaglineMetadataProvider).GetConstructor(Type.EmptyTypes));
    }

    [Fact]
    public async Task FetchAsync_MovieReady_AppliesIndicator_ReturnsMetadataEdit()
    {
        WriteMovieFilter();
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = NewMovieItem("Come undone.");

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
        Assert.Equal("Come undone.", _stateStore.Load().Records[item.Id.ToString("N")].OriginalTagline);
    }

    [Fact]
    public async Task FetchAsync_MovieAlreadyIndicator_IsIdempotent_ReturnsNone()
    {
        WriteMovieFilter();
        _library.AddMovie(TaglineTestData.Movie(tagline: TaglineIndicator.AppliedText));
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = NewMovieItem(TaglineIndicator.AppliedText);

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
    }

    [Fact]
    public async Task FetchAsync_NotReadyWithRecord_RestoresOriginal()
    {
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = NewMovieItem(TaglineIndicator.AppliedText);
        var seeded = new TaglineIndicatorState();
        seeded.Records[item.Id.ToString("N")] = new TaglineRecord
        {
            OriginalTagline = "Come undone.",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = DateTimeOffset.UtcNow
        };
        _stateStore.Save(seeded);

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal("Come undone.", item.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public async Task FetchAsync_ServiceNotInjected_FallsBackToRuntimeStatic()
    {
        WriteMovieFilter();
        _library.AddMovie(TaglineTestData.Movie(tagline: "Come undone."));
        AngelFinRuntime.TaglineIndicator = _service;
        var provider = new AngelFinTaglineMetadataProvider();
        var item = NewMovieItem();

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
    }

    [Fact]
    public async Task FetchAsync_NoServiceAtAll_ReturnsNone()
    {
        AngelFinRuntime.TaglineIndicator = null;
        var provider = new AngelFinTaglineMetadataProvider();
        var item = NewMovieItem();

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("Come undone.", item.Tagline);
    }

    [Fact]
    public async Task FetchAsync_SwallowsServiceFailure_ReturnsNone()
    {
        WriteMovieFilter();
        _library.ThrowOnDescribe = true;
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = NewMovieItem();

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
        Assert.Equal("Come undone.", item.Tagline);
    }

    [Fact]
    public async Task FetchAsync_NullItem_ReturnsNone()
    {
        var provider = new AngelFinTaglineMetadataProvider(_service);

        var update = await provider.FetchAsync((Movie)null!, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.None, update);
    }

    [Fact]
    public async Task FetchAsync_SeriesReady_AppliesIndicator()
    {
        File.WriteAllText(
            Path.Combine(_filtersDir, "the-bear.json"),
            JsonSerializer.Serialize(TaglineTestData.SeriesDocument()));
        var series = TaglineTestData.SeriesItem(tagline: "Series original");
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        _library.AddSeries(series, ep1);
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = new MediaBrowser.Controller.Entities.TV.Series
        {
            Id = Guid.Parse(TaglineTestData.SeriesGuid),
            Name = "The Bear",
            Tagline = "Series original",
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = "136315"
            }
        };

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
    }

    [Fact]
    public async Task FetchAsync_EpisodeReady_AppliesIndicator()
    {
        File.WriteAllText(
            Path.Combine(_filtersDir, "the-bear.json"),
            JsonSerializer.Serialize(TaglineTestData.SeriesDocument()));
        var series = TaglineTestData.SeriesItem();
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        _library.AddSeries(series, ep1);
        var provider = new AngelFinTaglineMetadataProvider(_service);
        var item = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.Parse(TaglineTestData.Episode1Guid),
            Name = "System",
            Tagline = "Ep1 original",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            RunTimeTicks = TaglineTestData.EpisodeRuntime * TimeSpan.TicksPerMillisecond
        };

        var update = await provider.FetchAsync(item, null!, CancellationToken.None);

        Assert.Equal(ItemUpdateType.MetadataEdit, update);
        Assert.Equal(TaglineIndicator.AppliedText, item.Tagline);
    }
}
