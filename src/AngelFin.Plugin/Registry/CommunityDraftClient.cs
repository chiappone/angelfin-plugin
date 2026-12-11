using System;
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
                var revision = await FetchRevisionAsync(filterId, result.RevisionId, result.ETag, cancellationToken)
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
            try
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                // Errors are { error: { code, message } } — surface the message.
                using var error = JsonDocument.Parse(body);
                if (error.RootElement.TryGetProperty("error", out var err) &&
                    err.TryGetProperty("message", out var message))
                {
                    detail = ": " + message.GetString();
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body: the status code alone is enough.
            }

            response.Dispose();
            throw new RegistryClientException($"registry returned {statusCode} {reason}{detail}".TrimEnd());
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

    private static JsonElement Element(JsonDocument payload) => payload.RootElement;
}
