namespace AngelFin.Plugin.Discovery;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// A Jellyfin library item as seen by the discovery scanner (PLG-043). This is the
/// plugin-side projection only — it deliberately carries no media paths, subtitles,
/// audio or images. Per spec §7 NOTHING in the inventory is ever uploaded anywhere.
/// </summary>
public sealed record LibraryItemInfo
{
    /// <summary>Stable Jellyfin item guid (correlation key for the inventory).</summary>
    public required string ItemGuid { get; init; }

    /// <summary>External provider ids (e.g. <c>Tmdb</c>, <c>Imdb</c>) as reported by Jellyfin.</summary>
    public IReadOnlyDictionary<string, string> ProviderIds { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Item runtime in milliseconds, when known.</summary>
    public long? RuntimeMs { get; init; }

    /// <summary>Item display title (fallback identity only, spec §3.3).</summary>
    public string? Title { get; init; }

    /// <summary>Release year, when known.</summary>
    public int? Year { get; init; }

    /// <summary>Jellyfin media type ("Movie", "Episode", …).</summary>
    public string? MediaType { get; init; }

    /// <summary>Convenience accessor for the TMDB provider id, when present.</summary>
    public string? TmdbId =>
        ProviderIds.TryGetValue("tmdb", out var tmdb) ? tmdb
        : ProviderIds.TryGetValue("Tmdb", out var tmdb2) ? tmdb2
        : null;

    /// <summary>Convenience accessor for the IMDb provider id, when present.</summary>
    public string? ImdbId =>
        ProviderIds.TryGetValue("imdb", out var imdb) ? imdb
        : ProviderIds.TryGetValue("Imdb", out var imdb2) ? imdb2
        : null;

    /// <summary>Series TMDB id for episode items (null for movies and legacy snapshots).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesTmdbId { get; init; }

    /// <summary>Season number for episode items (Jellyfin ParentIndexNumber).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SeasonNumber { get; init; }

    /// <summary>Episode number for episode items (Jellyfin IndexNumber).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EpisodeNumber { get; init; }
}

/// <summary>
/// Abstraction over Jellyfin's library manager so discovery logic is testable without
/// a running server. A production implementation wraps
/// <c>ILibraryManager.GetItemList</c> and maps BaseItems onto <see cref="LibraryItemInfo"/>.
/// </summary>
public interface IJellyfinLibrarySource
{
    /// <summary>
    /// Enumerates items from the selected libraries. When <paramref name="libraryIds"/> is
    /// null or empty, all libraries are scanned. Ordering is unspecified.
    /// </summary>
    IReadOnlyList<LibraryItemInfo> GetLibraryItems(IReadOnlyCollection<string>? libraryIds = null);
}

/// <summary>Immutable in-memory snapshot of the discovered library inventory.</summary>
public sealed record LibraryInventorySnapshot
{
    /// <summary>Items keyed by <see cref="LibraryItemInfo.ItemGuid"/>.</summary>
    public IReadOnlyDictionary<string, LibraryItemInfo> Items { get; init; } =
        new Dictionary<string, LibraryItemInfo>(StringComparer.OrdinalIgnoreCase);

    /// <summary>UTC timestamp of when the snapshot was last written.</summary>
    public DateTimeOffset GeneratedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public static LibraryInventorySnapshot Empty { get; } =
        new() { Items = new Dictionary<string, LibraryItemInfo>(StringComparer.OrdinalIgnoreCase) };
}

/// <summary>Counts returned by an incremental refresh.</summary>
public sealed record LibraryRefreshResult(int Added, int Updated, int Removed, int Total)
{
    public static LibraryRefreshResult None(int total) => new(0, 0, 0, total);
}

/// <summary>
/// Library discovery service (PLG-043, spec §5.2). Consumes <see cref="IJellyfinLibrarySource"/>,
/// maintains an in-memory inventory snapshot and persists it as JSON in the plugin data
/// directory. Supports a full scan (replace snapshot) and an incremental refresh
/// (new/changed items update, removed items are pruned).
///
/// <para>
/// HOOK POINT (scheduled task): <see cref="FullScanAsync"/> is the entry point intended to be
/// invoked from a Jellyfin <c>IScheduledTask</c> registered in the plugin's service collection
/// (see Jellyfin <c>IScheduledTaskWorker</c> / plugin registration in <c>Plugin.cs</c> service
/// registration). The scheduled-task registration itself is deliberately NOT implemented here —
/// it belongs to the plugin host wiring and is tracked as future plugin-host work.
/// </para>
///
/// <para>
/// PRIVACY (spec §5.2, §7): the inventory stays local. There is no upload path in this class
/// and none may be added; registry queries (PLG-050) send only requested work identifiers,
/// never the inventory.
/// </para>
/// </summary>
public sealed class LibraryInventoryService
{
    private const string SnapshotFileName = "library-inventory.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly IJellyfinLibrarySource _source;
    private readonly string _dataDirectory;
    private readonly Action<string>? _log;
    private readonly object _sync = new();
    private LibraryInventorySnapshot _snapshot = LibraryInventorySnapshot.Empty;

    public LibraryInventoryService(
        IJellyfinLibrarySource source,
        string dataDirectory,
        Action<string>? log = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        _log = log;

        // Load the persisted snapshot (if present) at construction so a plugin
        // restart does not lose the inventory until the next scheduled scan.
        // Corrupt/unreadable files are tolerated (warning logged, empty snapshot).
        var persisted = ReadSnapshotFromDisk();
        if (persisted is not null)
        {
            _snapshot = persisted;
        }
    }

    /// <summary>Path of the persisted snapshot file (exposed for diagnostics/tests).</summary>
    public string SnapshotFilePath => Path.Combine(_dataDirectory, SnapshotFileName);

    /// <summary>Current in-memory snapshot (loaded from disk at construction if present).</summary>
    public LibraryInventorySnapshot Current
    {
        get
        {
            lock (_sync)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Full-scan entry point (see the scheduled-task hook point note on this class):
    /// replaces the snapshot with exactly what the library source reports right now.
    /// </summary>
    public LibraryInventorySnapshot FullScan(IReadOnlyCollection<string>? libraryIds = null)
    {
        var items = _source.GetLibraryItems(libraryIds);
        var map = new Dictionary<string, LibraryItemInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            map[item.ItemGuid] = item;
        }

        var snapshot = new LibraryInventorySnapshot { Items = map, GeneratedAtUtc = DateTimeOffset.UtcNow };
        lock (_sync)
        {
            _snapshot = snapshot;
            PersistLocked(snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// Incremental refresh: adds new items, updates changed ones (same guid, different
    /// content) and prunes items the source no longer reports. Persists the result.
    /// </summary>
    public LibraryRefreshResult RefreshIncremental(IReadOnlyCollection<string>? libraryIds = null)
    {
        var items = _source.GetLibraryItems(libraryIds);
        lock (_sync)
        {
            var map = new Dictionary<string, LibraryItemInfo>(_snapshot.Items, StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var updated = 0;
            foreach (var item in items)
            {
                if (map.TryGetValue(item.ItemGuid, out var existing))
                {
                    if (!LibraryItemEquals(existing, item))
                    {
                        map[item.ItemGuid] = item;
                        updated++;
                    }
                }
                else
                {
                    map[item.ItemGuid] = item;
                    added++;
                }
            }

            var seen = new HashSet<string>(items.Select(i => i.ItemGuid), StringComparer.OrdinalIgnoreCase);
            var removed = map.Keys.Where(guid => !seen.Contains(guid)).ToList();
            foreach (var guid in removed)
            {
                map.Remove(guid);
            }

            _snapshot = new LibraryInventorySnapshot
            {
                Items = map,
                GeneratedAtUtc = DateTimeOffset.UtcNow
            };
            PersistLocked(_snapshot);
            return new LibraryRefreshResult(added, updated, removed.Count, map.Count);
        }
    }

    /// <summary>
    /// Replaces the in-memory snapshot with the persisted one from disk. Corrupt or
    /// unreadable files are tolerated: a warning is logged and the snapshot stays empty.
    /// </summary>
    public LibraryInventorySnapshot LoadFromDisk()
    {
        var snapshot = ReadSnapshotFromDisk();
        lock (_sync)
        {
            if (snapshot is not null)
            {
                _snapshot = snapshot;
            }
        }

        return Current;
    }

    private LibraryInventorySnapshot? ReadSnapshotFromDisk()
    {
        try
        {
            if (!File.Exists(SnapshotFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(SnapshotFilePath);
            return JsonSerializer.Deserialize<LibraryInventorySnapshot>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException)
        {
            _log?.Invoke($"library-inventory: unreadable/corrupt snapshot ignored ({ex.GetType().Name})");
            return null;
        }
    }

    private void PersistLocked(LibraryInventorySnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            var tempPath = SnapshotFilePath + ".tmp";
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, snapshot, SerializerOptions);
            }

            File.Move(tempPath, SnapshotFilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In-memory snapshot is still authoritative for the session; surface the failure.
            _log?.Invoke($"library-inventory: persist failed ({ex.GetType().Name})");
        }
    }

    private static bool LibraryItemEquals(LibraryItemInfo a, LibraryItemInfo b)
    {
        return string.Equals(a.ItemGuid, b.ItemGuid, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.TmdbId, b.TmdbId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ImdbId, b.ImdbId, StringComparison.OrdinalIgnoreCase)
            && a.RuntimeMs == b.RuntimeMs
            && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
            && a.Year == b.Year
            && string.Equals(a.MediaType, b.MediaType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.SeriesTmdbId, b.SeriesTmdbId, StringComparison.OrdinalIgnoreCase)
            && a.SeasonNumber == b.SeasonNumber
            && a.EpisodeNumber == b.EpisodeNumber;
    }
}
