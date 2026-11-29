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

/// <summary>Raw revision pointer/document fetch result (spec §8 GET /filters/{id}/revisions/{rev}).</summary>
public sealed record RegistryFetchResult(string? FilterId, string? RevisionId, string? DocumentJson);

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

    /// <summary>Fetch an immutable revision document (GET /filters/{id}/revisions/{rev}, ETag-aware caller-side).</summary>
    Task<RegistryFetchResult> FetchRevisionAsync(string filterId, string revisionId, CancellationToken cancellationToken = default);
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
        string filterId, string revisionId, CancellationToken cancellationToken = default)
    {
        var response = await _http
            .GetAsync($"api/registry/v1/filters/{Uri.EscapeDataString(filterId)}/revisions/{Uri.EscapeDataString(revisionId)}", cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return new RegistryFetchResult(filterId, revisionId, json);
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
        throw new RegistryClientException($"registry returned {statusCode} {reason}".Trim());
    }
}

/// <summary>Non-success registry response surfaced as a typed exception.</summary>
public sealed class RegistryClientException : Exception
{
    public RegistryClientException(string message) : base(message)
    {
    }
}
