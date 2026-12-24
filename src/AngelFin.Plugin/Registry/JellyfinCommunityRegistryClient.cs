using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AngelFin.Plugin.Security;

namespace AngelFin.Plugin.Registry;

/// <summary>Work ids + optional edition hints for a bounded batch match lookup (spec §8).</summary>
public sealed record RegistryMatchRequest(IReadOnlyList<RegistryMatchQueryWork> Works);

/// <summary>One work entry in a <see cref="RegistryMatchRequest"/> body.</summary>
public sealed record RegistryMatchQueryWork(string? TmdbId, string? ImdbId);

/// <summary>Search query for registry metadata search (spec §8 GET /filters).</summary>
public sealed record RegistrySearchQuery(string? TmdbId = null, string? ImdbId = null, string? Query = null);

/// <summary>Raw search hit from GET /filters.</summary>
public sealed record RegistrySearchHit(string? FilterId, string? RevisionId, string? Title);

/// <summary>
/// Raw revision pointer/document fetch result (spec §8 GET /filters/{id}/revisions/{rev}).
/// <see cref="NotModified"/> is true when the server answered 304 for the caller-supplied
/// conditional request — <see cref="DocumentJson"/> is then null (no body was downloaded)
/// and <see cref="ETag"/> carries the etag the conditional request was validated against.
/// <see cref="Status"/> is the revision status from the response envelope, when present
/// (e.g. <c>REVOKED</c> — see <see cref="RegistryRevisionStatus"/>).
/// </summary>
public sealed record RegistryFetchResult(
    string? FilterId,
    string? RevisionId,
    string? DocumentJson,
    string? ETag = null,
    string? Status = null,
    bool NotModified = false);

/// <summary>
/// Revision status constants (PLG-054). A <c>REVOKED</c> revision is never selected for
/// playback — callers must deselect it and fall back per the PLG-040 behavior.
/// </summary>
public static class RegistryRevisionStatus
{
    /// <summary>The revision was withdrawn by the registry — never bind it for playback.</summary>
    public const string Revoked = "REVOKED";

    /// <summary>True when <paramref name="status"/> identifies a revoked revision (case-insensitive).</summary>
    public static bool IsRevoked(string? status) =>
        string.Equals(status, Revoked, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Transport abstraction for the community registry (PLG-050, spec §8). Interface-first so
/// services and tests never depend on HttpClient.
/// </summary>
public interface IRegistryClient
{
    /// <summary>Bounded batch lookup of works and optional edition hints (POST /matches).</summary>
    Task<RegistryMatchesResponse> MatchesAsync(RegistryMatchRequest request, CancellationToken cancellationToken = default);

    /// <summary>Search filter metadata (GET /filters).</summary>
    Task<IReadOnlyList<RegistrySearchHit>> SearchAsync(RegistrySearchQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetch an immutable revision document (GET /filters/{id}/revisions/{rev}).
    /// ETag-aware (PLG-054): pass <paramref name="cachedEtag"/> (e.g. the etag stored by
    /// <see cref="FilterCache"/>) to send <c>If-None-Match</c>; a 304 maps to a
    /// <see cref="RegistryFetchResult.NotModified"/> result with no body download.
    /// </summary>
    Task<RegistryFetchResult> FetchRevisionAsync(
        string filterId, string revisionId, string? cachedEtag = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin HttpClient-based <see cref="IRegistryClient"/> for the spec §8 registry API.
/// URL-configurable, optional bearer token (via <see cref="TokenRedactor"/>-safe logging).
/// Contains no business logic beyond serialization.
/// </summary>
public sealed class JellyfinCommunityRegistryClient : IRegistryClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly Action<string>? _log;

    public JellyfinCommunityRegistryClient(HttpClient http, Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _log = log;
    }

    /// <summary>Attaches the Authorization header. The token value is never logged.</summary>
    public static void ApplyTokenHeader(HttpClient http, DeviceToken? token)
    {
        if (token is null || string.IsNullOrWhiteSpace(token.Token))
        {
            return;
        }

        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token.Token);
    }

    public async Task<RegistryMatchesResponse> MatchesAsync(
        RegistryMatchRequest request, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsJsonAsync("api/registry/v1/matches", request, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content
            .ReadFromJsonAsync<RegistryMatchesResponse>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        return payload ?? new RegistryMatchesResponse();
    }

    public async Task<IReadOnlyList<RegistrySearchHit>> SearchAsync(
        RegistrySearchQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new List<string>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                parameters.Add($"{name}={WebUtility.UrlEncode(value)}");
            }
        }

        Add("tmdbId", query.TmdbId);
        Add("imdbId", query.ImdbId);
        Add("q", query.Query);
        var suffix = parameters.Count > 0 ? "?" + string.Join("&", parameters) : string.Empty;
        var response = await _http.GetAsync($"api/registry/v1/filters{suffix}", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content
            .ReadFromJsonAsync<List<RegistrySearchHit>>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        return payload ?? new List<RegistrySearchHit>();
    }

    public async Task<RegistryFetchResult> FetchRevisionAsync(
        string filterId, string revisionId, string? cachedEtag = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/revisions/{Uri.EscapeDataString(revisionId)}");
        AddIfNoneMatch(request, cachedEtag);

        // ResponseHeadersRead: a 304 response is returned as soon as the headers arrive —
        // the (empty) body is never buffered or downloaded.
        var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            // 304: unchanged since the cached etag — do not touch the body.
            var etag = response.Headers.ETag?.Tag ?? cachedEtag;
            response.Dispose();
            return new RegistryFetchResult(filterId, revisionId, DocumentJson: null, ETag: etag, NotModified: true);
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var (status, envelopeEtag) = ParseEnvelopeMetadata(json);
        return new RegistryFetchResult(
            filterId,
            revisionId,
            json,
            ETag: response.Headers.ETag?.Tag ?? envelopeEtag,
            Status: status);
    }

    /// <summary>
    /// Adds If-None-Match for ETag-aware conditional GETs (PLG-054). Weak tags arrive as
    /// W/"tag" strings — parsed, never hand-built; a non-parseable value drops the
    /// conditional header instead of failing the request (same posture as
    /// <see cref="JellyfinCommunityDraftClient"/>).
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

    /// <summary>
    /// Leniently reads <c>status</c> and <c>etag</c> off the revision envelope
    /// <c>{ status, revisionId, revision, etag, document }</c> — a bare document
    /// body simply yields nulls.
    /// </summary>
    private static (string? Status, string? ETag) ParseEnvelopeMetadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? status = root.TryGetProperty("status", out var statusElement) &&
                             statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString()
                : null;
            string? etag = root.TryGetProperty("etag", out var etagElement) &&
                           etagElement.ValueKind == JsonValueKind.String
                ? etagElement.GetString()
                : null;
            return (status, etag);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var statusCode = (int)response.StatusCode;
        var reason = response.ReasonPhrase;
        response.Dispose();
        throw new RegistryClientException($"registry returned {statusCode} {reason}".Trim(), statusCode);
    }
}

/// <summary>Non-success registry response surfaced as a typed exception.</summary>
public sealed class RegistryClientException : Exception
{
    /// <summary>Actual HTTP status code from the registry, when the exception came from an HTTP response.</summary>
    public int? StatusCode { get; }

    /// <summary>Registry error code (e.g. edition-identity-violation) when the error body carried one.</summary>
    public string? ErrorCode { get; }

    public RegistryClientException(string message, int? statusCode = null, string? errorCode = null) : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? null : errorCode.Trim();
    }
}
