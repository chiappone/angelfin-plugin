using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Maps an assembled schema-v1 draft into the Community ingest document
/// (§6.1 step 5 / PLG-105). The pipeline's draft deliberately carries no
/// identity (filterId is assigned at promotion, gate-review finding 2) and
/// speaks Jellyfin shapes ("Video", no tmdb), while the registry's schema-v1
/// validator requires <c>filterId</c>, <c>work.tmdbId</c> (positive int) and
/// <c>edition.name</c>. Found live 2026-12-11: the first real ingest was
/// rejected 400 on exactly those fields. The registry assigns its own
/// filterId on ingest, so we stamp a placeholder.
/// </summary>
public static class CommunityIngestMapper
{
    /// <summary>
    /// Builds the ingest document from the draft on disk plus the resolved
    /// item facts. Returns false with an error message when the mapping is
    /// impossible (item unresolvable or no TMDB provider id) — the caller
    /// records it on the job and skips ingest; the draft stays on disk.
    /// </summary>
    public static bool TryBuildIngestDocument(
        string draftJson, GenerationItemInfo? item, out string ingestJson, out string? error,
        string? filterIdOverride = null)
    {
        ingestJson = string.Empty;
        error = null;

        var tmdb = item is null ? null : LookupProvider(item, "tmdb");
        if (string.IsNullOrWhiteSpace(tmdb) || !int.TryParse(tmdb, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdbId) || tmdbId <= 0)
        {
            error = "ingest requires the item's TMDB provider id (registry schema-v1 work.tmdbId); item has none";
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(draftJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            error = $"draft is not valid JSON: {ex.Message}";
            return false;
        }

        if (root is not JsonObject doc || doc["work"] is not JsonObject work)
        {
            error = "draft JSON is missing the work object";
            return false;
        }

        // Real drafts always carry edition (runtimeMs); tolerate its absence
        // by creating it (tests, minimal drafts).
        if (doc["edition"] is not JsonObject edition)
        {
            edition = new JsonObject();
            doc["edition"] = edition;
        }

        // Identity is assigned by the registry at ingest; the validator only
        // requires the field to be present and non-empty. A revision publish
        // targets an existing chain and overrides the placeholder.
        doc["filterId"] = string.IsNullOrWhiteSpace(filterIdOverride) ? "pending-ingest" : filterIdOverride!;

        work["mediaType"] = "movie";
        work["tmdbId"] = tmdbId;
        var imdb = LookupProvider(item!, "imdb");
        if (!string.IsNullOrWhiteSpace(imdb))
        {
            work["imdbId"] = imdb;
        }

        if (string.IsNullOrWhiteSpace(edition["name"]?.ToString()))
        {
            edition["name"] = "theatrical";
        }

        NormalizeWarnEntriesForCommunity(doc);
        ingestJson = root.ToJsonString();
        return true;
    }

    /// <summary>
    /// Builds the Community ingest document for an assembled schema-v3 series
    /// draft (series filters wave 2). Stamps <c>work.mediaType = "series"</c>
    /// always, requires a positive <c>work.tmdbId</c> (stamping from the SERIES
    /// item's provider ids when absent), stamps <c>work.imdbId</c> when
    /// resolvable, and sets the placeholder/override <c>filterId</c>. Leaves
    /// schemaVersion, episodes and meta untouched and NEVER adds top-level
    /// edition/entries/coverage (the v3 schema forbids them).
    /// </summary>
    public static bool TryBuildSeriesIngestDocument(
        string draftJson, GenerationItemInfo? seriesItem, out string ingestJson, out string? error,
        string? filterIdOverride = null)
    {
        ingestJson = string.Empty;
        error = null;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(draftJson ?? string.Empty);
        }
        catch (System.Text.Json.JsonException ex)
        {
            error = $"series draft is not valid JSON: {ex.Message}";
            return false;
        }

        if (root is not JsonObject doc || doc["work"] is not JsonObject work)
        {
            error = "series draft JSON is missing the work object";
            return false;
        }

        var draftTmdb = TryReadPositiveInteger(work["tmdbId"]);
        if (draftTmdb is long tmdbValue)
        {
            work["tmdbId"] = tmdbValue;
        }
        else
        {
            var stamped = seriesItem is null ? null : TryParsePositiveInteger(LookupProvider(seriesItem, "tmdb"));
            if (stamped is long stampedTmdb)
            {
                work["tmdbId"] = stampedTmdb;
            }
            else
            {
                error = "series ingest requires work.tmdbId (the TMDB series id)";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(work["imdbId"]?.ToString()) && seriesItem is not null)
        {
            var imdb = LookupProvider(seriesItem, "imdb");
            if (!string.IsNullOrWhiteSpace(imdb))
            {
                work["imdbId"] = imdb.Trim();
            }
        }

        work["mediaType"] = "series";
        doc["filterId"] = string.IsNullOrWhiteSpace(filterIdOverride) ? "pending-ingest" : filterIdOverride;

        NormalizeWarnEntriesForCommunity(doc);
        ingestJson = root.ToJsonString();
        return true;
    }

    /// <summary>
    /// Keeps Community registry payloads backward-compatible with schema v1/v3
    /// (which only accept <c>mute</c>/<c>skip</c>): converts local-only
    /// <c>warn</c> entries to pending-review <c>skip</c> entries and drops
    /// <c>meta.counts.warn</c> while recomputing <c>mute</c>/<c>skip</c>.
    /// </summary>
    internal static void NormalizeWarnEntriesForCommunity(JsonObject doc)
    {
        var changed = false;
        if (doc["entries"] is JsonArray movieEntries)
        {
            changed |= NormalizeEntryArray(movieEntries);
        }

        if (doc["episodes"] is JsonArray episodes)
        {
            foreach (var epNode in episodes)
            {
                if (epNode is JsonObject epObj && epObj["entries"] is JsonArray epEntries)
                {
                    changed |= NormalizeEntryArray(epEntries);
                }
            }
        }

        if (doc["meta"] is JsonObject meta && meta["counts"] is JsonObject counts)
        {
            var hadWarn = counts.Remove("warn");
            if ((changed || hadWarn) && doc["entries"] is JsonArray entries)
            {
                var muteCount = 0;
                var skipCount = 0;
                foreach (var node in entries)
                {
                    var act = (node as JsonObject)?["recommendedAction"]?.ToString();
                    if (string.Equals(act, "mute", StringComparison.OrdinalIgnoreCase))
                    {
                        muteCount++;
                    }
                    else if (string.Equals(act, "skip", StringComparison.OrdinalIgnoreCase))
                    {
                        skipCount++;
                    }
                }

                counts["mute"] = muteCount;
                counts["skip"] = skipCount;
            }
        }
    }

    private static bool NormalizeEntryArray(JsonArray entries)
    {
        var changed = false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry)
            {
                continue;
            }

            var action = entry["recommendedAction"]?.ToString();
            if (string.Equals(action, "warn", StringComparison.OrdinalIgnoreCase))
            {
                entry["recommendedAction"] = "skip";
                changed = true;
            }
        }

        return changed;
    }

    private static long? TryReadPositiveInteger(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        try
        {
            if (value.TryGetValue<long>(out var asLong))
            {
                return asLong > 0 ? asLong : null;
            }

            if (value.TryGetValue<int>(out var asInt))
            {
                return asInt > 0 ? asInt : null;
            }

            if (value.TryGetValue<double>(out var asDouble))
            {
                return asDouble > 0 && Math.Floor(asDouble) == asDouble && asDouble <= long.MaxValue
                    ? (long)asDouble
                    : null;
            }

            if (value.TryGetValue<string>(out var asString))
            {
                return TryParsePositiveInteger(asString);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            // Non-numeric node shape: treated as absent.
        }

        return null;
    }

    private static long? TryParsePositiveInteger(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private static string? LookupProvider(GenerationItemInfo item, string key) =>
        item.ProviderIds is null
            ? null
            : item.ProviderIds.FirstOrDefault(kv =>
                    string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, key + "Id", StringComparison.OrdinalIgnoreCase))
                .Value;
}
