using AngelFin.Plugin.Discovery;

namespace AngelFin.Plugin.Tests.Discovery;

/// <summary>Fake Jellyfin library source for tests.</summary>
internal sealed class FakeLibrarySource : IJellyfinLibrarySource
{
    private IReadOnlyList<LibraryItemInfo> _items;

    public int CallCount { get; private set; }

    public FakeLibrarySource(params LibraryItemInfo[] items)
    {
        _items = items;
    }

    public void SetItems(params LibraryItemInfo[] items) => _items = items;

    public IReadOnlyList<LibraryItemInfo> GetLibraryItems(IReadOnlyCollection<string>? libraryIds = null)
    {
        CallCount++;
        return _items;
    }
}

internal static class LibraryItemFactory
{
    public static LibraryItemInfo Movie(
        string guid, string? tmdb = null, long? runtimeMs = null, string? title = null, int? year = null)
    {
        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tmdb is not null)
        {
            providerIds["tmdb"] = tmdb;
        }

        return new LibraryItemInfo
        {
            ItemGuid = guid,
            ProviderIds = providerIds,
            RuntimeMs = runtimeMs,
            Title = title,
            Year = year,
            MediaType = "Movie"
        };
    }
}

public sealed class LibraryInventoryTests : IDisposable
{
    private readonly string _dataDir;

    public LibraryInventoryTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "angelfin-inventory-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private static List<LibraryItemInfo> Movies(int count)
    {
        var items = new List<LibraryItemInfo>();
        for (var i = 0; i < count; i++)
        {
            items.Add(LibraryItemFactory.Movie($"guid-{i}", tmdb: $"tmdb-{i}", runtimeMs: 7_000_000 + i));
        }

        return items;
    }

    [Fact]
    public void FullScan_PopulatesSnapshot_AndPersists()
    {
        var source = new FakeLibrarySource(Movies(120).ToArray());
        var service = new LibraryInventoryService(source, _dataDir);

        var snapshot = service.FullScan();

        Assert.Equal(120, snapshot.Items.Count);
        Assert.True(File.Exists(service.SnapshotFilePath));
        Assert.Equal("tmdb-7", snapshot.Items["guid-7"].TmdbId);
    }

    [Fact]
    public void FullScan_ReplacesPreviousSnapshot_Entirely()
    {
        var source = new FakeLibrarySource(LibraryItemFactory.Movie("a", tmdb: "t-a"));
        var service = new LibraryInventoryService(source, _dataDir);
        service.FullScan();

        source.SetItems(LibraryItemFactory.Movie("b", tmdb: "t-b"));
        var snapshot = service.FullScan();

        Assert.Single(snapshot.Items);
        Assert.True(snapshot.Items.ContainsKey("b"));
        Assert.False(snapshot.Items.ContainsKey("a"));
    }

    [Fact]
    public void IncrementalRefresh_AddsUpdatesAndPrunes()
    {
        var source = new FakeLibrarySource(
            LibraryItemFactory.Movie("keep", tmdb: "t-keep", runtimeMs: 1),
            LibraryItemFactory.Movie("change", tmdb: "t-old", runtimeMs: 2));
        var service = new LibraryInventoryService(source, _dataDir);
        service.FullScan();

        source.SetItems(
            LibraryItemFactory.Movie("keep", tmdb: "t-keep", runtimeMs: 1),
            LibraryItemFactory.Movie("change", tmdb: "t-new", runtimeMs: 2),   // changed
            LibraryItemFactory.Movie("added", tmdb: "t-added", runtimeMs: 3)); // new
        var result = service.RefreshIncremental();

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Removed);
        Assert.Equal(3, result.Total);
        Assert.Equal("t-new", service.Current.Items["change"].TmdbId);
        Assert.True(service.Current.Items.ContainsKey("added"));

        // Removal
        source.SetItems(LibraryItemFactory.Movie("keep", tmdb: "t-keep", runtimeMs: 1));
        result = service.RefreshIncremental();

        Assert.Equal(2, result.Removed);
        Assert.Single(service.Current.Items);
        Assert.True(service.Current.Items.ContainsKey("keep"));
    }

    [Fact]
    public void IncrementalRefresh_UnchangedItemsAreNotCountedAsUpdated()
    {
        var items = Movies(5).ToArray();
        var source = new FakeLibrarySource(items);
        var service = new LibraryInventoryService(source, _dataDir);
        service.FullScan();

        var result = service.RefreshIncremental();

        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Updated);
        Assert.Equal(0, result.Removed);
        Assert.Equal(5, result.Total);
    }

    [Fact]
    public void Constructor_LoadsPersistedSnapshotFromDisk()
    {
        var source = new FakeLibrarySource(
            LibraryItemFactory.Movie("m1", tmdb: "tmdb-1", runtimeMs: 7_200_000, title: "Test Movie", year: 2026));
        var first = new LibraryInventoryService(source, _dataDir);
        first.FullScan();

        // A fresh service instance (plugin restart) must expose the persisted
        // snapshot immediately — no explicit LoadFromDisk call.
        var second = new LibraryInventoryService(new FakeLibrarySource(), _dataDir);

        Assert.Single(second.Current.Items);
        Assert.Equal("tmdb-1", second.Current.Items["m1"].TmdbId);
    }

    [Fact]
    public void PersistenceRoundtrip_SnapshotSurvivesNewServiceInstance()
    {
        var source = new FakeLibrarySource(
            LibraryItemFactory.Movie("m1", tmdb: "tmdb-1", runtimeMs: 7_200_000, title: "Test Movie", year: 2026));
        var first = new LibraryInventoryService(source, _dataDir);
        first.FullScan();

        var second = new LibraryInventoryService(new FakeLibrarySource(), _dataDir);
        var loaded = second.LoadFromDisk();

        Assert.Single(loaded.Items);
        var item = loaded.Items["m1"];
        Assert.Equal("tmdb-1", item.TmdbId);
        Assert.Equal(7_200_000, item.RuntimeMs);
        Assert.Equal("Test Movie", item.Title);
        Assert.Equal(2026, item.Year);
        Assert.Equal("Movie", item.MediaType);
    }

    [Fact]
    public void CorruptSnapshotFile_IsTolerated_SnapshotStartsEmpty()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "library-inventory.json"), "{ this is not json !!!");

        var service = new LibraryInventoryService(new FakeLibrarySource(), _dataDir,
            log: message => { });

        var loaded = service.LoadFromDisk();

        Assert.Empty(loaded.Items);
    }

    [Fact]
    public void CorruptSnapshotFile_DoesNotPreventSubsequentScan()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "library-inventory.json"), "not json at all");

        var service = new LibraryInventoryService(new FakeLibrarySource(Movies(3).ToArray()), _dataDir);
        service.LoadFromDisk();
        var snapshot = service.FullScan();

        Assert.Equal(3, snapshot.Items.Count);
        Assert.Equal(3, service.LoadFromDisk().Items.Count);
    }

    [Fact]
    public void MissingSnapshotFile_LoadsEmptyWithoutError()
    {
        var service = new LibraryInventoryService(new FakeLibrarySource(), _dataDir);
        var loaded = service.LoadFromDisk();
        Assert.Empty(loaded.Items);
    }

    [Fact]
    public void PersistenceRoundtrip_PreservesEpisodeCoordinates()
    {
        var episode = new LibraryItemInfo
        {
            ItemGuid = "ep1",
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "999" },
            RuntimeMs = 3_480_000,
            Title = "Pilot",
            Year = 2008,
            MediaType = "Episode",
            SeriesTmdbId = "1396",
            SeasonNumber = 1,
            EpisodeNumber = 2
        };
        var first = new LibraryInventoryService(new FakeLibrarySource(episode), _dataDir);
        first.FullScan();

        var second = new LibraryInventoryService(new FakeLibrarySource(), _dataDir);
        var loaded = second.LoadFromDisk();

        var item = loaded.Items["ep1"];
        Assert.Equal("1396", item.SeriesTmdbId);
        Assert.Equal(1, item.SeasonNumber);
        Assert.Equal(2, item.EpisodeNumber);
        Assert.Equal("Episode", item.MediaType);
    }

    [Fact]
    public void LegacySnapshot_WithoutEpisodeCoordinates_DeserializesWithNulls()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "library-inventory.json"),
            """
            {
              "Items": {
                "legacy-1": {
                  "ItemGuid": "legacy-1",
                  "ProviderIds": { "tmdb": "98" },
                  "RuntimeMs": 10258912,
                  "Title": "Gladiator",
                  "Year": 2000,
                  "MediaType": "Movie"
                }
              },
              "GeneratedAtUtc": "2026-12-01T03:30:00+00:00"
            }
            """);

        var service = new LibraryInventoryService(new FakeLibrarySource(), _dataDir);
        var loaded = service.LoadFromDisk();

        var item = Assert.Single(loaded.Items).Value;
        Assert.Equal("98", item.TmdbId);
        Assert.Null(item.SeriesTmdbId);
        Assert.Null(item.SeasonNumber);
        Assert.Null(item.EpisodeNumber);
    }

    [Fact]
    public void IncrementalRefresh_DetectsEpisodeCoordinatesAddedToExistingItem()
    {
        var source = new FakeLibrarySource(new LibraryItemInfo
        {
            ItemGuid = "ep1",
            MediaType = "Episode",
            RuntimeMs = 3_480_000
        });
        var service = new LibraryInventoryService(source, _dataDir);
        service.FullScan();

        source.SetItems(new LibraryItemInfo
        {
            ItemGuid = "ep1",
            MediaType = "Episode",
            RuntimeMs = 3_480_000,
            SeriesTmdbId = "1396",
            SeasonNumber = 1,
            EpisodeNumber = 1
        });
        var result = service.RefreshIncremental();

        Assert.Equal(1, result.Updated);
        Assert.Equal("1396", service.Current.Items["ep1"].SeriesTmdbId);
        Assert.Equal(1, service.Current.Items["ep1"].SeasonNumber);
        Assert.Equal(1, service.Current.Items["ep1"].EpisodeNumber);
    }
}
