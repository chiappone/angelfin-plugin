using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Registry;

/// <summary>Result of POST <c>api/registry/v1/ingest</c> (PLG-105, spec §6.1 step 5).</summary>
public sealed record CommunityIngestResult(
    string? DraftId,
    string? FilterId,
    string? Status,
    string? ETag);

/// <summary>
/// Result of GET <c>api/registry/v1/filters/{id}/latest</c>. When
/// <see cref="NotModified"/> is true the server answered 304 for
/// <see cref="ETag"/> and no document was re-downloaded.
/// </summary>
public sealed record CommunityFetchLatestResult(
    string? FilterId,
    string? RevisionId,
    int? Revision,
    string? Status,
    string? ETag,
    string? DocumentJson,
    bool NotModified);

/// <summary>Result of POST <c>api/registry/v1/filters</c> or <c>.../revisions</c>.</summary>
public sealed record CommunityPublishResult(
    string? FilterId,
    string? RevisionId,
    int? Revision,
    string? Status,
    string? ETag);

/// <summary>
/// One reviewer-evidence frame upload: a cropped trickplay thumbnail (JPEG,
/// base64) tied to the vision hit timestamp inside a PENDING_REVIEW revision.
/// The registry shows these to reviewers/moderators only and deletes them the
/// moment the revision is approved, corrected or rejected.
/// </summary>
public sealed record CommunityEvidenceUploadItem(
    long HitStartMs,
    string? Type,
    double? Confidence,
    string ImageBase64,
    int? SeasonNumber = null,
    int? EpisodeNumber = null);

/// <summary>Result of POST <c>.../revisions/{revisionId}/evidence</c> (registry answers <c>{ revisionId, saved }</c>).</summary>
public sealed record CommunityEvidenceUploadResult(int Saved);

/// <summary>
/// One row of the public filter listing (GET <c>api/registry/v1/filters</c>):
/// work/edition identity, recomputed coverage and counts of the latest public
/// revision, and the chain's revision summary. Every field is nullable — the
/// registry tolerates partially-known chains.
/// </summary>
public sealed record CommunitySearchItem(
    string? FilterId,
    string? Title,
    int? Year,
    string? EditionName,
    int? RuntimeMs,
    int? MuteCount,
    int? SkipCount,
    int? RevisionCount,
    string? LatestRevisionId,
    string? CreatedAt,
    IReadOnlyList<string?> Coverage);

/// <summary>
/// Paginated result of GET <c>api/registry/v1/filters</c> — the registry's
/// <c>paginated()</c> envelope <c>{ items, total, page, pageSize, hasMore }</c>.
/// </summary>
public sealed record CommunitySearchResult(
    IReadOnlyList<CommunitySearchItem> Items,
    int? Total,
    int? Page,
    int? PageSize);

/// <summary>
/// Community draft/revision transport for the full plugin → Community → plugin
/// loop (PLG-105, CONTRACT-wave2 "Plugin side" deliverable 1): ingest a
/// finished generation draft, fetch the approved latest revision of a filter,
/// and publish a document as a new chain or a new revision of an existing one.
/// Interface-first so services, controllers and tests never depend on HttpClient.
/// </summary>
public interface ICommunityDraftClient
{
    /// <summary>POST <c>api/registry/v1/ingest</c> with <c>{ document }</c> (publish scope).</summary>
    Task<CommunityIngestResult> IngestDraftAsync(string jsonDocument, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET <c>api/registry/v1/filters/{id}/latest</c>. ETag-aware: pass
    /// <paramref name="cachedEtag"/> to send <c>If-None-Match</c>; a 304 comes
    /// back as <see cref="CommunityFetchLatestResult.NotModified"/>. When the
    /// latest envelope carries no document, the revision document is fetched
    /// from <c>GET .../revisions/{revisionId}</c>.
    /// </summary>
    Task<CommunityFetchLatestResult> FetchLatestAsync(
        string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default);

    /// <summary>POST <c>api/registry/v1/filters</c> with <c>{ document, via: "plugin" }</c> (new chain).</summary>
    Task<CommunityPublishResult> PublishFilterAsync(string jsonDocument, CancellationToken cancellationToken = default);

    /// <summary>POST <c>api/registry/v1/filters/{id}/revisions</c> with <c>{ document }</c>.</summary>
    Task<CommunityPublishResult> PublishRevisionAsync(
        string filterId, string jsonDocument, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST <c>api/registry/v1/filters/{filterId}/revisions/{revisionId}/evidence</c>
    /// with <c>{ items: [{ hitStartMs, type?, confidence?, imageBase64 }] }</c>
    /// (publish scope; the registry caps 64 items per request so larger lists
    /// are chunked). Reviewer-only, ephemeral frames for a PENDING_REVIEW
    /// revision — rejected with 400 once the revision is decided.
    /// </summary>
    Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
        string filterId, string revisionId, IReadOnlyList<CommunityEvidenceUploadItem> items,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// GET <c>api/registry/v1/filters</c> — the PUBLIC anonymous filter search
    /// (rate-limited server-side). No credential header is ever sent: the
    /// registry credential must not be broadcast to the unauthenticated
    /// endpoint. Empty/whitespace <paramref name="query"/> omits the <c>q</c>
    /// parameter; <paramref name="page"/> is clamped to ≥ 1.
    /// </summary>
    Task<CommunitySearchResult> SearchAsync(string? query, int page, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin HttpClient-based <see cref="ICommunityDraftClient"/> for the Community
/// registry draft endpoints. Contains no business logic beyond serialization —
/// the same posture as <see cref="JellyfinCommunityRegistryClient"/>; the token
/// is attached by the caller via <see cref="JellyfinCommunityRegistryClient.ApplyTokenHeader"/>
/// and its value is never logged.
/// </summary>
public sealed class JellyfinCommunityDraftClient : ICommunityDraftClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;

    public JellyfinCommunityDraftClient(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<CommunityIngestResult> IngestDraftAsync(
        string jsonDocument, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(BuildEnvelope(jsonDocument), System.Text.Encoding.UTF8, "application/json");
        var response = await _http.PostAsync("api/registry/v1/ingest", content, cancellationToken)
            .ConfigureAwait(false);
        using var payload = await ParseSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return new CommunityIngestResult(
            DraftId: StringOr(payload, "draftId"),
            FilterId: StringOr(payload, "filterId"),
            Status: StringOr(payload, "status"),
            ETag: StringOr(payload, "etag"));
    }

    public async Task<CommunityFetchLatestResult> FetchLatestAsync(
        string filterId, string? cachedEtag = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/latest");
        AddIfNoneMatch(request, cachedEtag);

        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
        {
            var etag = response.Headers.ETag?.Tag ?? cachedEtag;
            response.Dispose();
            return new CommunityFetchLatestResult(filterId, null, null, null, etag, null, NotModified: true);
        }

        using (response)
        {
            using var payload = await ParseSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            var result = new CommunityFetchLatestResult(
                FilterId: StringOr(payload, "filterId") ?? filterId,
                RevisionId: StringOr(payload, "revisionId"),
                Revision: IntOr(payload, "revision"),
                Status: StringOr(payload, "status"),
                ETag: StringOr(payload, "etag") ?? response.Headers.ETag?.Tag,
                DocumentJson: RawOr(payload, "document"),
                NotModified: false);

            if (result.DocumentJson is null && !string.IsNullOrWhiteSpace(result.RevisionId))
            {
                // The latest envelope may be a pointer only — resolve the document
                // from the immutable revision endpoint (spec §8 shape).
                // The pointer's etag is NOT a cached precondition: the plugin has
                // never seen this revision document, so this GET must be
                // UNCONDITIONAL. Sending If-None-Match with the freshly learned
                // etag makes the registry answer 304 (match on the same revision)
                // and the document can never be downloaded (live-verified bug).
                var revision = await FetchRevisionAsync(filterId, result.RevisionId, null, cancellationToken)
                    .ConfigureAwait(false);
                return result with { DocumentJson = revision, NotModified = false };
            }

            return result;
        }
    }

    public async Task<CommunityPublishResult> PublishFilterAsync(
        string jsonDocument, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(BuildEnvelope(jsonDocument, viaPlugin: true), System.Text.Encoding.UTF8, "application/json");
        var response = await _http.PostAsync("api/registry/v1/filters", content, cancellationToken)
            .ConfigureAwait(false);
        return await ParsePublishAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CommunityPublishResult> PublishRevisionAsync(
        string filterId, string jsonDocument, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        // §8.1: plugin (machine-generated) submissions land PENDING_REVIEW — always
        // mark the provenance so the registry queues it for review.
        using var content = new StringContent(BuildEnvelope(jsonDocument, viaPlugin: true), System.Text.Encoding.UTF8, "application/json");
        var response = await _http
            .PostAsync($"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/revisions", content, cancellationToken)
            .ConfigureAwait(false);
        return await ParsePublishAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CommunityEvidenceUploadResult> UploadEvidenceAsync(
        string filterId, string revisionId, IReadOnlyList<CommunityEvidenceUploadItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
        ArgumentNullException.ThrowIfNull(items);

        const int maxPerRequest = 64; // registry MAX_EVIDENCE_PER_REQUEST
        var url = $"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/revisions/{Uri.EscapeDataString(revisionId)}/evidence";
        var saved = 0;
        for (var offset = 0; offset < items.Count; offset += maxPerRequest)
        {
            var chunk = new List<CommunityEvidenceUploadItem>();
            for (var i = offset; i < items.Count && i < offset + maxPerRequest; i++)
            {
                chunk.Add(items[i]);
            }

            using var content = new StringContent(BuildEvidenceEnvelope(chunk), System.Text.Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            using var payload = await ParseSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            saved += IntOr(payload, "saved") ?? chunk.Count;
        }

        return new CommunityEvidenceUploadResult(saved);
    }

    /// <summary>
    /// Builds the evidence upload body <c>{ items: [{ hitStartMs, type?, confidence?, seasonNumber?, episodeNumber?, imageBase64 }] }</c>.
    /// Null type/confidence/seasonNumber/episodeNumber are omitted so the
    /// registry stores nulls/defaults (the UI simply shows nothing for them)
    /// and movie envelopes stay byte-identical to the pre-series contract.
    /// </summary>
    internal static string BuildEvidenceEnvelope(IReadOnlyList<CommunityEvidenceUploadItem> items)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var item in items)
            {
                writer.WriteStartObject();
                writer.WriteNumber("hitStartMs", item.HitStartMs);
                if (item.Type is not null)
                {
                    writer.WriteString("type", item.Type);
                }

                if (item.Confidence is not null)
                {
                    writer.WriteNumber("confidence", item.Confidence.Value);
                }

                if (item.SeasonNumber is int seasonNumber)
                {
                    writer.WriteNumber("seasonNumber", seasonNumber);
                }

                if (item.EpisodeNumber is int episodeNumber)
                {
                    writer.WriteNumber("episodeNumber", episodeNumber);
                }

                writer.WriteString("imageBase64", item.ImageBase64);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public async Task<CommunitySearchResult> SearchAsync(
        string? query, int page, CancellationToken cancellationToken = default)
    {
        if (page < 1)
        {
            page = 1;
        }

        var url = $"api/registry/v1/filters?page={page.ToString(System.Globalization.CultureInfo.InvariantCulture)}&pageSize=20";
        var q = query?.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            url += "&q=" + Uri.EscapeDataString(q);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // The filters listing is PUBLIC (anonymous, server-side rate limited):
        // suppress the client's default credential header for this request so
        // the registry credential is never broadcast to the unauthenticated
        // endpoint. Per-request headers cannot remove a default header, so the
        // default is cleared around the send only and restored afterwards.
        var savedAuthorization = _http.DefaultRequestHeaders.Authorization;
        HttpResponseMessage response;
        try
        {
            _http.DefaultRequestHeaders.Authorization = null;
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _http.DefaultRequestHeaders.Authorization = savedAuthorization;
        }

        using (response)
        {
            using var payload = await ParseSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            return ParseSearchEnvelope(payload.RootElement);
        }
    }

    /// <summary>Parses the <c>paginated()</c> envelope: <c>{ items, total, page, pageSize }</c>.</summary>
    internal static CommunitySearchResult ParseSearchEnvelope(JsonElement root)
    {
        var items = new List<CommunitySearchItem>();
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("items", out var list) &&
            list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                items.Add(ParseSearchItem(item));
            }
        }

        return new CommunitySearchResult(
            Items: items,
            Total: IntAt(root, "total"),
            Page: IntAt(root, "page"),
            PageSize: IntAt(root, "pageSize"));
    }

    private static CommunitySearchItem ParseSearchItem(JsonElement item)
    {
        string? title = null;
        int? year = null;
        if (item.TryGetProperty("work", out var work) && work.ValueKind == JsonValueKind.Object)
        {
            title = StringAt(work, "title");
            year = IntAt(work, "year");
        }

        string? editionName = null;
        int? runtimeMs = null;
        if (item.TryGetProperty("edition", out var edition) && edition.ValueKind == JsonValueKind.Object)
        {
            editionName = StringAt(edition, "name");
            runtimeMs = IntAt(edition, "runtimeMs");
        }

        int? muteCount = null;
        int? skipCount = null;
        if (item.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
        {
            muteCount = IntAt(counts, "mute");
            skipCount = IntAt(counts, "skip");
        }

        // Coverage is reported per fixed schema-v1 category, in canonical
        // order; absent or null entries stay null rather than being invented.
        var coverage = new string?[CoverageCategories.Length];
        if (item.TryGetProperty("coverage", out var cov) && cov.ValueKind == JsonValueKind.Object)
        {
            for (var i = 0; i < CoverageCategories.Length; i++)
            {
                coverage[i] = StringAt(cov, CoverageCategories[i]);
            }
        }

        return new CommunitySearchItem(
            FilterId: StringAt(item, "filterId"),
            Title: title,
            Year: year,
            EditionName: editionName,
            RuntimeMs: runtimeMs,
            MuteCount: muteCount,
            SkipCount: skipCount,
            RevisionCount: IntAt(item, "revisionCount"),
            LatestRevisionId: StringAt(item, "latestRevisionId"),
            CreatedAt: StringAt(item, "createdAt"),
            Coverage: coverage);
    }

    private static readonly string[] CoverageCategories =
    {
        "language", "sexNudity", "violence", "substances", "misc"
    };

    private async Task<CommunityPublishResult> ParsePublishAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var payload = await ParseSuccessAsync(response, ct).ConfigureAwait(false);
        return new CommunityPublishResult(
            FilterId: StringOr(payload, "filterId"),
            RevisionId: StringOr(payload, "revisionId"),
            Revision: IntOr(payload, "revision"),
            Status: StringOr(payload, "status"),
            ETag: StringOr(payload, "etag") ?? response.Headers.ETag?.Tag);
    }

    /// <summary>Fetches the raw document JSON of a revision (helper for FetchLatestAsync).</summary>
    private async Task<string> FetchRevisionAsync(string filterId, string revisionId, string? cachedEtag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/revisions/{Uri.EscapeDataString(revisionId)}");
        AddIfNoneMatch(request, cachedEtag);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        using var payload = await ParseSuccessAsync(response, ct).ConfigureAwait(false);
        return RawOr(payload, "document") ?? throw new RegistryClientException(
            $"registry revision {revisionId} response contained no document");
    }

    /// <summary>
    /// Wraps a raw filter document JSON into the registry envelope
    /// <c>{ document: &lt;document&gt; [, via: "plugin"] }</c> — the document is
    /// embedded verbatim (never re-serialized through a DTO) so schema-v1 fields
    /// survive round-tripping exactly as generated.
    /// </summary>
    internal static string BuildEnvelope(string jsonDocument, bool viaPlugin = false)
    {
        using var document = JsonDocument.Parse(jsonDocument); // throws JsonException for invalid JSON
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("document");
            document.RootElement.WriteTo(writer);
            if (viaPlugin)
            {
                writer.WriteString("via", "plugin");
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<JsonDocument> ParseSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            var reason = response.ReasonPhrase;
            string detail = string.Empty;
            string? errorCode = null;
            try
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                // Errors are { error: { code, message } } — surface the message and keep the code.
                using var error = JsonDocument.Parse(body);
                if (error.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                    {
                        errorCode = code.GetString();
                    }

                    if (err.TryGetProperty("message", out var message))
                    {
                        detail = ": " + message.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body: the status code alone is enough.
            }

            response.Dispose();
            throw new RegistryClientException(
                $"registry returned {statusCode} {reason}{detail}".TrimEnd(), statusCode, errorCode);
        }

        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, default, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds If-None-Match for ETag-aware conditional GETs. Weak tags arrive as
    /// W/"tag" strings — parsed, never hand-built; a non-parseable value drops
    /// the conditional header instead of failing the request.
    /// </summary>
    private static void AddIfNoneMatch(HttpRequestMessage request, string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
        {
            return;
        }

        try
        {
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        }
        catch (FormatException)
        {
            // Non-standard etag — skip the conditional header.
        }
    }

    private static string? StringOr(JsonDocument payload, string property)
    {
        var element = Element(payload);
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? IntOr(JsonDocument payload, string property)
    {
        var element = Element(payload);
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var number)
            ? number
            : null;
    }

    private static string? RawOr(JsonDocument payload, string property)
    {
        var element = Element(payload);
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
    }

    private static string? StringAt(JsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? IntAt(JsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var number)
            ? number
            : null;
    }

    private static JsonElement Element(JsonDocument payload) => payload.RootElement;
}
