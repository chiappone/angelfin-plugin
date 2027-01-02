using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Filters;

/// <summary>
/// Sanity limits from spec §7 (proposed defaults) + validation rules from §3.2.
/// </summary>
public sealed class FilterLoadOptions
{
    /// <summary>Directory scanned for *.json filter documents. Required for directory loading.</summary>
    public string? FilterDataDirectory { get; set; }

    /// <summary>How long a cached directory scan stays valid (default 5s). Files added or changed are picked up within this window.</summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Maximum single interval length in ms (spec §3.2 / §7). Default 600,000 (10 min).</summary>
    public long MaxSingleIntervalMs { get; set; } = 600_000;

    /// <summary>Cumulative skip cap hard limit as fraction of runtime (spec §7). Default 0.50.</summary>
    public double SkipCapHard { get; set; } = 0.50;

    /// <summary>Cumulative skip cap warning threshold as fraction of runtime. Default 0.15.</summary>
    public double SkipCapWarning { get; set; } = 0.15;

    /// <summary>Cumulative mute cap hard limit as fraction of runtime (§7, configurable). Default 0.30.</summary>
    public double MuteCapHard { get; set; } = 0.30;

    /// <summary>
    /// Optional local runtime clamp (ms): entries are validated against
    /// min(edition.runtimeMs, RuntimeOverrideMs). Used when local media runtime is known.
    /// </summary>
    public long? RuntimeClampMs { get; set; }
}

/// <summary>Result of a load attempt: valid documents plus quarantined failures.</summary>
public sealed class FilterLoadResult
{
    public List<LoadedFilter> Loaded { get; } = new();
    public List<QuarantinedFilter> Quarantined { get; } = new();
}

public sealed class LoadedFilter
{
    public required string SourcePath { get; init; }
    public required FilterDocument Document { get; init; }
}

public sealed class QuarantinedFilter
{
    public required string SourcePath { get; init; }
    public required string Reason { get; init; }
}

/// <summary>
/// Loads and validates schema-v1 filter documents (PLG-002).
/// Invalid documents are logged and quarantined — never executed (spec §3.2).
/// </summary>
public sealed class FilterLoader
{
    private static readonly string[] KnownActions = { "mute", "skip", "warn" };
    private static readonly string[] KnownCategories =
        { "language", "sexNudity", "violence", "substances", "misc" };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    };

    private readonly ILogger _logger;
    private readonly FilterLoadOptions _options;

    // Directory-scan cache: avoids re-reading/re-parsing every *.json on each
    // LoadFromDirectory call (FindFilter runs ~1/sec during playback). The cache
    // is keyed by directory + file fingerprint (count, max LastWriteTimeUtc), so
    // new/changed/deleted files bypass the TTL and reload immediately.
    private FilterLoadResult? _cache;
    private string? _cacheDir;
    private (int Count, DateTime MaxWriteUtc) _cacheFingerprint;
    private DateTime _cacheTimeUtc;

    public FilterLoader(ILogger logger, FilterLoadOptions options)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Loads all *.json files from the configured data directory. Results are cached
    /// per directory for <see cref="FilterLoadOptions.CacheTtl"/>; any file added,
    /// changed, or removed invalidates the cache immediately via the fingerprint check.
    /// </summary>
    public FilterLoadResult LoadFromDirectory()
    {
        var result = new FilterLoadResult();
        var dir = _options.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _logger.LogInformation("AngelFin filter data directory missing or unset: {Dir}", dir);
            return result;
        }

        var fingerprint = FingerprintDirectory(dir);
        if (_cache is not null
            && _cacheDir == dir
            && _cacheFingerprint == fingerprint
            && DateTime.UtcNow - _cacheTimeUtc < _options.CacheTtl)
        {
            return _cache;
        }

        result = LoadFromDirectoryUncached(dir);
        _cache = result;
        _cacheDir = dir;
        _cacheFingerprint = fingerprint;
        _cacheTimeUtc = DateTime.UtcNow;
        return result;
    }

    /// <summary>(file count, max LastWriteTimeUtc) over top-level *.json files. Stat-only — cheap per call.</summary>
    private static (int Count, DateTime MaxWriteUtc) FingerprintDirectory(string dir)
    {
        var count = 0;
        var maxWrite = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            count++;
            try
            {
                var write = File.GetLastWriteTimeUtc(file);
                if (write > maxWrite) maxWrite = write;
            }
            catch
            {
                // Unreadable metadata: treat as unchanged; the read itself will quarantine.
            }
        }

        return (count, maxWrite);
    }

    private FilterLoadResult LoadFromDirectoryUncached(string dir)
    {
        var result = new FilterLoadResult();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            string json;
            try
            {
                json = File.ReadAllText(file);
            }
            catch (Exception ex)
            {
                Quarantine(result, file, $"Unreadable file: {ex.Message}");
                continue;
            }

            var doc = TryParseJson(json, file, result);
            if (doc is null)
            {
                continue;
            }

            var errors = Validate(doc, _options);
            if (errors.Count > 0)
            {
                Quarantine(result, file, string.Join("; ", errors));
                continue;
            }

            _logger.LogInformation(
                "Loaded filter document {FilterId} (revision {RevisionId}, {EntryCount} entries) from {File}",
                doc.FilterId, doc.RevisionId, doc.Entries.Count, file);
            result.Loaded.Add(new LoadedFilter { SourcePath = file, Document = doc });
        }

        return result;
    }

    /// <summary>
    /// Parses a document from JSON. On structural failure, quarantines into
    /// <paramref name="collector"/> (when provided) and returns null.
    /// Unknown optional fields are ignored, not errors (spec §3.2).
    /// </summary>
    public FilterDocument? TryParseJson(string json, string sourcePath, FilterLoadResult? collector = null)
    {
        FilterDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<FilterDocument>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            Quarantine(collector, sourcePath, $"JSON parse error: {ex.Message}");
            return null;
        }

        if (doc is null)
        {
            Quarantine(collector, sourcePath, "Document deserialized to null");
            return null;
        }

        return doc;
    }

    /// <summary>
    /// Validates a document per spec §3.2 and §7. Returns rejection reasons (empty = valid).
    /// </summary>
    public IReadOnlyList<string> Validate(FilterDocument doc, FilterLoadOptions? options = null)
    {
        options ??= _options;
        var errors = new List<string>();

        if (doc.SchemaVersion is not (1 or 2 or 3))
        {
            errors.Add($"Unsupported schemaVersion {doc.SchemaVersion} (supported: 1, 2, 3)");
            return errors;
        }

        if (doc.SchemaVersion == 3)
        {
            ValidateSeries(doc, options, errors);
            return errors;
        }

        // v1/v2 keep the legacy validation byte-for-byte.
        if (string.IsNullOrWhiteSpace(doc.FilterId))
        {
            errors.Add("filterId is required");
        }

        if (doc.Episodes is { Count: > 0 })
        {
            errors.Add("episodes[] is only valid on schemaVersion 3 series documents");
        }

        if (doc.Edition is null || doc.Edition.RuntimeMs <= 0)
        {
            errors.Add("edition.runtimeMs must be > 0");
            return errors;
        }

        var runtime = ClampRuntime(doc.Edition.RuntimeMs, options);
        ValidateEntries(doc.Entries, runtime, prefix: null, options, errors);

        // §7 sanity caps on cumulative coverage.
        ValidateCumulativeCaps(doc.Entries, runtime, prefix: null, options, doc.FilterId, errors);

        return errors;
    }

    private static long ClampRuntime(long runtimeMs, FilterLoadOptions options)
    {
        if (options.RuntimeClampMs is long clamp && clamp > 0)
        {
            return Math.Min(runtimeMs, clamp);
        }

        return runtimeMs;
    }

    /// <summary>
    /// Schema-v3 series document validation (series filters contract §1.3).
    /// Entry + cumulative-cap rules are shared with the v1 path so the two
    /// validators cannot drift.
    /// </summary>
    private void ValidateSeries(FilterDocument doc, FilterLoadOptions options, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(doc.FilterId))
        {
            errors.Add("filterId is required");
        }

        var work = doc.Work ?? new WorkInfo();
        if (!string.Equals(work.MediaType, "series", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("schemaVersion 3 requires work.mediaType \"series\"");
        }

        if (string.IsNullOrWhiteSpace(work.Title))
        {
            errors.Add("schemaVersion 3 requires work.title");
        }

        if (work.TmdbId is not long tmdbId || tmdbId <= 0)
        {
            errors.Add("schemaVersion 3 requires work.tmdbId (the TMDB series id)");
        }

        if (doc.Episodes is not { Count: > 0 })
        {
            errors.Add("schemaVersion 3 requires a non-empty episodes[] array");
            return;
        }

        if (doc.Entries is { Count: > 0 })
        {
            errors.Add("schemaVersion 3 entries must live in episodes[] (top-level entries must be empty)");
        }

        // Top-level edition/coverage are ignored for v3 (episodes own their editions).
        var seen = new HashSet<(int Season, int Episode)>();
        (int Season, int Episode)? previous = null;
        for (var i = 0; i < doc.Episodes.Count; i++)
        {
            var ep = doc.Episodes[i];
            var prefix = $"episodes[{i}]";
            if (ep is null)
            {
                errors.Add($"{prefix}: episode block is required");
                continue;
            }

            var season = ep.SeasonNumber;
            var episodeNumber = ep.EpisodeNumber;
            if (season is null)
            {
                errors.Add($"{prefix}: seasonNumber is required");
            }
            else if (season < 0)
            {
                errors.Add($"{prefix}: seasonNumber must be >= 0");
            }

            if (episodeNumber is null)
            {
                errors.Add($"{prefix}: episodeNumber is required");
            }
            else if (episodeNumber < 0)
            {
                errors.Add($"{prefix}: episodeNumber must be >= 0");
            }

            if (ep.Edition is null || ep.Edition.RuntimeMs <= 0)
            {
                errors.Add($"{prefix}: edition.runtimeMs must be > 0");
                continue;
            }

            if (season is int s && episodeNumber is int e && s >= 0 && e >= 0)
            {
                if (!seen.Add((s, e)))
                {
                    errors.Add($"{prefix}: duplicate episode S{s:00}E{e:00}");
                }

                if (previous is (int prevSeason, int prevEpisode)
                    && (s < prevSeason || (s == prevSeason && e < prevEpisode)))
                {
                    errors.Add($"{prefix}: episodes not sorted by (seasonNumber, episodeNumber)");
                }

                previous = (s, e);
            }

            var runtime = ClampRuntime(ep.Edition.RuntimeMs, options);
            var entries = ep.Entries ?? new List<FilterEntry>();
            ValidateEntries(entries, runtime, prefix, options, errors);
            ValidateCumulativeCaps(entries, runtime, prefix, options, doc.FilterId, errors);
        }
    }

    /// <summary>
    /// Shared per-entry validation used by the v1/v2 path (prefix null ->
    /// <c>entries[i]</c>) and the v3 series path (prefix <c>episodes[k]</c> ->
    /// <c>episodes[k].entries[i]</c>).
    /// </summary>
    private void ValidateEntries(
        IReadOnlyList<FilterEntry>? entries,
        long runtime,
        string? prefix,
        FilterLoadOptions options,
        List<string> errors)
    {
        if (entries is null)
        {
            return;
        }

        FilterEntry? previous = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var idx = prefix is null ? $"entries[{i}]" : $"{prefix}.entries[{i}]";
            if (e is null)
            {
                errors.Add($"{idx}: entry must not be null");
                continue;
            }

            // Forward-only timeline: reject negative offsets outright (spec §7).
            if (e.StartMs < 0)
            {
                errors.Add($"{idx}: startMs {e.StartMs} < 0 (forward-only timeline)");
            }

            if (e.EndMs <= e.StartMs)
            {
                errors.Add($"{idx}: endMs {e.EndMs} must be > startMs {e.StartMs}");
            }

            // 0 <= startMs < endMs <= runtimeMs (spec §3.2).
            if (e.EndMs > runtime)
            {
                errors.Add($"{idx}: endMs {e.EndMs} exceeds edition runtimeMs {runtime}");
            }

            var duration = e.EndMs - e.StartMs;
            if (duration > options.MaxSingleIntervalMs)
            {
                errors.Add($"{idx}: single interval {duration}ms exceeds cap {options.MaxSingleIntervalMs}ms");
            }

            if (!KnownActions.Contains(e.RecommendedAction, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{idx}: unknown recommendedAction '{e.RecommendedAction}'");
            }

            if (!KnownCategories.Contains(e.Category, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{idx}: unknown category '{e.Category}'");
            }

            // Severity 1-5; machine confidence 0-1 (spec §3.2).
            if (e.Severity is < 1 or > 5)
            {
                errors.Add($"{idx}: severity {e.Severity} outside 1-5");
            }

            if (e.Provenance?.Confidence is < 0 or > 1)
            {
                errors.Add($"{idx}: provenance.confidence outside 0-1");
            }

            // Entries must be sorted by start time (spec §3.2). Overlapping raw
            // annotations are allowed; normalization happens in the compile engine (PLG-015).
            if (previous is not null && e.StartMs < previous.StartMs)
            {
                errors.Add($"{idx}: entries not sorted by startMs ({e.StartMs} < {previous.StartMs})");
            }

            previous = e;
        }
    }

    /// <summary>Shared cumulative coverage caps (skip/mute) for v1/v2 and per-episode v3.</summary>
    private void ValidateCumulativeCaps(
        IReadOnlyList<FilterEntry>? entries,
        long runtime,
        string? prefix,
        FilterLoadOptions options,
        string filterId,
        List<string> errors)
    {
        var label = prefix is null ? string.Empty : $"{prefix}: ";
        var skipMs = SumDuration(entries, "skip");
        var muteMs = SumDuration(entries, "mute");
        var skipFraction = (double)skipMs / runtime;
        var muteFraction = (double)muteMs / runtime;

        if (skipFraction > options.SkipCapHard)
        {
            errors.Add($"{label}cumulative skip coverage {Pct(skipFraction, "0.0")} exceeds hard cap {Pct(options.SkipCapHard, "0")} of runtime");
        }
        else if (skipFraction > options.SkipCapWarning)
        {
            _logger.LogWarning(
                "Filter {FilterId}: cumulative skip coverage {Skip:P1} exceeds warning threshold {Warn:P0} of runtime",
                filterId, skipFraction, options.SkipCapWarning);
        }

        if (muteFraction > options.MuteCapHard)
        {
            errors.Add($"{label}cumulative mute coverage {Pct(muteFraction, "0.0")} exceeds hard cap {Pct(options.MuteCapHard, "0")} of runtime");
        }
    }

    private static string Pct(double value, string format) =>
        (value * 100d).ToString(format, CultureInfo.InvariantCulture) + "%";

    private static long SumDuration(IReadOnlyList<FilterEntry>? entries, string action) =>
        entries is null
            ? 0
            : entries
                .Where(e => e is not null && string.Equals(e.RecommendedAction, action, StringComparison.OrdinalIgnoreCase))
                .Sum(e => Math.Max(0, e.EndMs - e.StartMs));

    private void Quarantine(FilterLoadResult? collector, string path, string reason)
    {
        _logger.LogWarning("Quarantined filter document {File}: {Reason}", path, reason);
        collector?.Quarantined.Add(new QuarantinedFilter { SourcePath = path, Reason = reason });
    }
}
