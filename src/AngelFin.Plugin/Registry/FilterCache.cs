using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Registry;

/// <summary>
/// PLG-040: on-disk filter cache (spec §5.2). When the registry is unreachable,
/// playback proceeds with the last-known cached filters and the surfaced status
/// is flagged stale. Cache files are JSON documents in a "cache" subdirectory
/// of the plugin data dir, keyed by filterId+revisionId.
///
/// Guarantees:
/// - atomic writes (temp file + atomic move);
/// - corrupt cache files are tolerated (treated as a miss, never crash);
/// - stale entries are NEVER auto-deleted — <see cref="FilterCacheEntry.IsStale"/>
///   is surfaced and the caller decides (§5.2 fail-open to cached filters).
/// </summary>
public sealed class FilterCache
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _cacheDirectory;
    private readonly TimeSpan _ttl;
    private readonly ILogger? _logger;

    public FilterCache(string cacheDirectory, TimeSpan? ttl = null, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("Cache directory is required.", nameof(cacheDirectory));
        }

        _cacheDirectory = cacheDirectory;
        _ttl = ttl ?? TimeSpan.FromHours(24);
        _logger = logger;
    }

    /// <summary>Configurable freshness window; older hits report IsStale=true.</summary>
    public TimeSpan Ttl => _ttl;

    public string CacheDirectory => _cacheDirectory;

    public sealed record CacheEntry
    {
        [JsonPropertyName("filterId")]
        public string FilterId { get; init; } = string.Empty;

        [JsonPropertyName("revisionId")]
        public string RevisionId { get; init; } = string.Empty;

        [JsonPropertyName("cachedAtUtc")]
        public DateTimeOffset CachedAtUtc { get; init; }

        /// <summary>ETag served with the revision when it was cached (PLG-054). Used for If-None-Match conditional re-fetches.</summary>
        [JsonPropertyName("etag")]
        public string? ETag { get; init; }

        [JsonPropertyName("document")]
        public FilterDocument? Document { get; init; }

        /// <summary>Populated by Get: true when CachedAtUtc is older than the TTL.</summary>
        [JsonIgnore]
        public bool IsStale { get; init; }
    }

    /// <summary>
    /// Read a cached filter document. Returns null on miss or corrupt file.
    /// Staleness is computed against <paramref name="asOfUtc"/> (default now).
    /// </summary>
    public CacheEntry? Get(string filterId, string revisionId, DateTimeOffset? asOfUtc = null)
    {
        if (string.IsNullOrWhiteSpace(filterId) || string.IsNullOrWhiteSpace(revisionId))
        {
            return null;
        }

        var path = PathFor(filterId, revisionId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var entry = JsonSerializer.Deserialize<CacheEntry>(stream, SerializerOptions);
            if (entry?.Document is null)
            {
                _logger?.LogWarning("AngelFin cache entry {Path} has no document — treated as a miss", path);
                return null;
            }

            var now = asOfUtc ?? DateTimeOffset.UtcNow;
            return entry with { IsStale = now - entry.CachedAtUtc > _ttl };
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            // Corrupt/unreadable cache file: tolerate, treat as a miss, and
            // leave the file in place (no auto-delete; the next Put overwrites).
            _logger?.LogWarning(ex, "AngelFin cache entry {Path} is corrupt — treated as a miss", path);
            return null;
        }
    }

    /// <summary>Store a document. Atomic: write to a temp file, then move. The etag, when known, enables conditional re-fetch (PLG-054).</summary>
    public void Put(
        FilterDocument document, string filterId, string revisionId,
        string? etag = null, DateTimeOffset? cachedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(filterId) || string.IsNullOrWhiteSpace(revisionId))
        {
            throw new ArgumentException("filterId and revisionId are required.");
        }

        Directory.CreateDirectory(_cacheDirectory);
        var path = PathFor(filterId, revisionId);
        var tempPath = path + ".tmp";

        var entry = new CacheEntry
        {
            FilterId = filterId,
            RevisionId = revisionId,
            CachedAtUtc = cachedAtUtc ?? DateTimeOffset.UtcNow,
            ETag = string.IsNullOrWhiteSpace(etag) ? null : etag,
            Document = document
        };

        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, entry, SerializerOptions);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Remove a single entry. Returns true when a file was deleted.</summary>
    public bool Evict(string filterId, string revisionId)
    {
        var path = PathFor(filterId, revisionId);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <summary>
    /// List every cached entry (documents included). Corrupt files are skipped
    /// and reported in <see cref="CacheListing.CorruptCount"/> — never deleted.
    /// </summary>
    public CacheListing All(DateTimeOffset? asOfUtc = null)
    {
        var entries = new List<CacheEntry>();
        var corrupt = 0;

        if (!Directory.Exists(_cacheDirectory))
        {
            return new CacheListing(entries, corrupt);
        }

        foreach (var path in Directory.EnumerateFiles(_cacheDirectory, "*.json"))
        {
            try
            {
                using var stream = File.OpenRead(path);
                var entry = JsonSerializer.Deserialize<CacheEntry>(stream, SerializerOptions);
                if (entry?.Document is null)
                {
                    corrupt++;
                    continue;
                }

                var now = asOfUtc ?? DateTimeOffset.UtcNow;
                entries.Add(entry with { IsStale = now - entry.CachedAtUtc > _ttl });
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
            {
                corrupt++;
                _logger?.LogWarning(ex, "AngelFin cache entry {Path} is corrupt — skipped", path);
            }
        }

        return new CacheListing(entries.OrderBy(e => e.FilterId, StringComparer.Ordinal)
            .ThenBy(e => e.RevisionId, StringComparer.Ordinal).ToList(), corrupt);
    }

    public sealed record CacheListing(IReadOnlyList<CacheEntry> Entries, int CorruptCount);

    private string PathFor(string filterId, string revisionId)
    {
        return Path.Combine(_cacheDirectory, $"{Sanitize(filterId)}__{Sanitize(revisionId)}.json");
    }

    /// <summary>Keep cache file names filesystem-safe regardless of id content.</summary>
    private static string Sanitize(string key)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var c in key)
        {
            builder.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_'
                ? c
                : ((int)c).ToString("X4", CultureInfo.InvariantCulture));
        }

        return builder.Length == 0 ? "_empty" : builder.ToString();
    }
}
