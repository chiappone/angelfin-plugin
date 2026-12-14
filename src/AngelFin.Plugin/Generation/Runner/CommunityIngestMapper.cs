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

        ingestJson = root.ToJsonString();
        return true;
    }

    private static string? LookupProvider(GenerationItemInfo item, string key) =>
        item.ProviderIds is null
            ? null
            : item.ProviderIds.FirstOrDefault(kv =>
                    string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, key + "Id", StringComparison.OrdinalIgnoreCase))
                .Value;
}
