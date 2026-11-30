using System;
using System.Collections.Generic;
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

    /// <summary>Cumulative skip cap hard limit as fraction of runtime (spec §7). Default 0.30.</summary>
    public double SkipCapHard { get; set; } = 0.30;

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
    private static readonly string[] KnownActions = { "mute", "skip" };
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

        if (doc.SchemaVersion != 1)
        {
            errors.Add($"Unsupported schemaVersion {doc.SchemaVersion} (only major version 1 is supported)");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(doc.FilterId))
        {
            errors.Add("filterId is required");
        }

        if (doc.Edition is null || doc.Edition.RuntimeMs <= 0)
        {
            errors.Add("edition.runtimeMs must be > 0");
            return errors;
        }

        var runtime = doc.Edition.RuntimeMs;
        if (options.RuntimeClampMs is long clamp && clamp > 0)
        {
            runtime = Math.Min(runtime, clamp);
        }

        for (var i = 0; i < doc.Entries.Count; i++)
        {
            var e = doc.Entries[i];
            var idx = $"entries[{i}]";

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
            if (i > 0 && e.StartMs < doc.Entries[i - 1].StartMs)
            {
                errors.Add($"{idx}: entries not sorted by startMs ({e.StartMs} < {doc.Entries[i - 1].StartMs})");
            }
        }

        // §7 sanity caps on cumulative coverage.
        var skipMs = SumDuration(doc, "skip");
        var muteMs = SumDuration(doc, "mute");
        var skipFraction = (double)skipMs / runtime;
        var muteFraction = (double)muteMs / runtime;

        if (skipFraction > options.SkipCapHard)
        {
            errors.Add($"cumulative skip coverage {skipFraction:P1} exceeds hard cap {options.SkipCapHard:P0} of runtime");
        }
        else if (skipFraction > options.SkipCapWarning)
        {
            _logger.LogWarning(
                "Filter {FilterId}: cumulative skip coverage {Skip:P1} exceeds warning threshold {Warn:P0} of runtime",
                doc.FilterId, skipFraction, options.SkipCapWarning);
        }

        if (muteFraction > options.MuteCapHard)
        {
            errors.Add($"cumulative mute coverage {muteFraction:P1} exceeds hard cap {options.MuteCapHard:P0} of runtime");
        }

        return errors;
    }

    private static long SumDuration(FilterDocument doc, string action) =>
        doc.Entries
            .Where(e => e.RecommendedAction.Equals(action, StringComparison.OrdinalIgnoreCase))
            .Sum(e => Math.Max(0, e.EndMs - e.StartMs));

    private void Quarantine(FilterLoadResult? collector, string path, string reason)
    {
        _logger.LogWarning("Quarantined filter document {File}: {Reason}", path, reason);
        collector?.Quarantined.Add(new QuarantinedFilter { SourcePath = path, Reason = reason });
    }
}
