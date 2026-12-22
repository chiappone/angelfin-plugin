using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AngelFin.Plugin.Session;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Filters.Jcf;

/// <summary>A resolved JCF sidecar filter document plus the sidecar file path it came from.</summary>
public sealed record JcfSidecarMatch(FilterDocument Document, string SidecarPath);

/// <summary>
/// Resolves a per-item JCF sidecar filter for a playback session. Implementations
/// must never throw: any error returns null and playback continues unchanged.
/// </summary>
public interface IJcfSidecarProvider
{
    JcfSidecarMatch? Resolve(SessionSnapshot snapshot);
}

/// <summary>
/// Finds and converts the sibling JCF sidecar for a media item:
/// <c>&lt;dir&gt;/&lt;stem&gt;.jcf</c> first, then the uppercase <c>.JCF</c> variant.
/// Converts the parsed sidecar into an AngelFin <see cref="FilterDocument"/>
/// using the snapshot identity/runtime, validates it through
/// <see cref="FilterLoader"/>, and caches per sidecar path + LastWriteTimeUtc +
/// length. IO/parse/validation errors log one warning per file fingerprint and
/// return null (never break playback).
/// </summary>
public sealed class JcfSidecarResolver : IJcfSidecarProvider
{
    private readonly Func<Guid, string?> _itemPathProvider;
    private readonly FilterLoader _validator;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    private sealed record CacheEntry(DateTime LastWriteTimeUtc, long Length, FilterDocument? Document);

    public JcfSidecarResolver(
        Func<Guid, string?> itemPathProvider,
        FilterLoader validator,
        ILogger logger)
    {
        _itemPathProvider = itemPathProvider ?? throw new ArgumentNullException(nameof(itemPathProvider));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JcfSidecarMatch? Resolve(SessionSnapshot snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        try
        {
            var mediaPath = _itemPathProvider(snapshot.ItemId);
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return null;
            }

            var sidecarPath = FindSidecar(mediaPath);
            if (sidecarPath is null)
            {
                return null;
            }

            var info = new FileInfo(sidecarPath);
            if (!info.Exists)
            {
                return null;
            }

            var lastWriteUtc = info.LastWriteTimeUtc;
            var length = info.Length;

            lock (_lock)
            {
                if (_cache.TryGetValue(sidecarPath, out var cached)
                    && cached.LastWriteTimeUtc == lastWriteUtc
                    && cached.Length == length)
                {
                    return cached.Document is null ? null : new JcfSidecarMatch(cached.Document, sidecarPath);
                }
            }

            FilterDocument? document = null;
            string? failure = null;
            try
            {
                var text = File.ReadAllText(sidecarPath, Encoding.UTF8);
                var parsed = JcfParser.Parse(text);
                var target = BuildTarget(snapshot, parsed, sidecarPath);
                var conversion = JcfToFilterDocumentConverter.Convert(parsed, target);
                var errors = _validator.Validate(conversion.Document);
                if (errors.Count > 0)
                {
                    failure = "validation failed: " + string.Join("; ", errors);
                }
                else
                {
                    document = conversion.Document;
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                document = null;
            }

            lock (_lock)
            {
                _cache[sidecarPath] = new CacheEntry(lastWriteUtc, length, document);
            }

            if (document is null)
            {
                _logger.LogWarning(
                    "AngelFin JCF sidecar {Path} ignored: {Reason}",
                    sidecarPath,
                    failure ?? "unknown error");
                return null;
            }

            return new JcfSidecarMatch(document, sidecarPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin JCF sidecar resolution failed for item {ItemId}", snapshot.ItemId);
            return null;
        }
    }

    private static string? FindSidecar(string mediaPath)
    {
        var directory = Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        if (string.IsNullOrEmpty(stem))
        {
            return null;
        }

        var lower = Path.Combine(directory, stem + ".jcf");
        if (File.Exists(lower))
        {
            return lower;
        }

        var upper = Path.Combine(directory, stem + ".JCF");
        return File.Exists(upper) ? upper : null;
    }

    private static JcfTargetContext BuildTarget(SessionSnapshot snapshot, JcfDocument parsed, string sidecarPath)
    {
        var isEpisode = !string.IsNullOrWhiteSpace(snapshot.SeriesTmdbId)
            || (snapshot.SeasonNumber.HasValue && snapshot.EpisodeNumber.HasValue);

        long tmdbId;
        if (isEpisode)
        {
            if (!TryParseId(snapshot.SeriesTmdbId, out tmdbId))
            {
                throw new InvalidOperationException(
                    "snapshot has no series TMDB id (SeriesTmdbId) — JCF sidecar cannot be matched");
            }

            if (snapshot.SeasonNumber is null || snapshot.EpisodeNumber is null)
            {
                throw new InvalidOperationException(
                    "episode snapshot lacks seasonNumber/episodeNumber — JCF sidecar cannot be matched");
            }
        }
        else if (!TryParseId(snapshot.TmdbId, out tmdbId))
        {
            throw new InvalidOperationException(
                "snapshot has no TMDB id (TmdbId) — JCF sidecar cannot be matched");
        }

        if (snapshot.RuntimeMs is not long runtimeMs || runtimeMs <= 0)
        {
            throw new InvalidOperationException(
                "snapshot runtimeMs is missing or <= 0 — JCF sidecar cannot be matched");
        }

        return new JcfTargetContext
        {
            TmdbId = tmdbId,
            ImdbId = snapshot.ImdbId,
            Title = snapshot.Title,
            Year = snapshot.ProductionYear,
            RuntimeMs = runtimeMs,
            FilterId = "jcf_" + snapshot.ItemId.ToString("N"),
            SeasonNumber = isEpisode ? snapshot.SeasonNumber : null,
            EpisodeNumber = isEpisode ? snapshot.EpisodeNumber : null,
            EpisodeTitle = isEpisode ? snapshot.Title : null,
            SourceFileName = Path.GetFileName(sidecarPath)
        };
    }

    private static bool TryParseId(string? value, out long id)
    {
        id = 0;
        return !string.IsNullOrWhiteSpace(value)
            && long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id)
            && id > 0;
    }
}
