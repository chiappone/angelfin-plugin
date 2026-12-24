using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>Remote endpoints the settings page can test.</summary>
public enum ConnectionTarget
{
    /// <summary>AngelFin Community registry (hardcoded production URL) + optional device token.</summary>
    Registry = 0,

    /// <summary>Jellyfin API base URL + API key (query-param seek transport).</summary>
    JellyfinApi = 1
}

public sealed class ConnectionTestRequest
{
    /// <summary>Which endpoint family to probe.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Base URL for the target. Ignored for <see cref="ConnectionTarget.Registry"/>:
    /// the production Community registry URL is hardcoded in the plugin.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Credential for the target (device token / Jellyfin API key). Never echoed back.</summary>
    public string Credential { get; set; } = string.Empty;
}

public sealed class ConnectionTestResult
{
    public string Target { get; init; } = string.Empty;
    public bool Ok { get; init; }
    /// <summary>HTTP status of the probe response, when one was received.</summary>
    public int? StatusCode { get; init; }
    public long LatencyMs { get; init; }
    /// <summary>Human-readable outcome. Contains NO credential material.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Abstraction so unit tests can fake remote responses.</summary>
public interface IConnectionProbe
{
    Task<ConnectionTestResult> ProbeAsync(ConnectionTarget target, string baseUrl, string credential, CancellationToken ct = default);
}

/// <summary>
/// Live probe backing POST /AngelFin/test-connection (settings-page
/// "Test connection" buttons). Each probe is a single cheap GET with a short
/// timeout; a 2xx means the endpoint AND its credential work, any other HTTP
/// response is reported with its status so the admin can distinguish
/// "unreachable" from "reachable but auth rejected".
/// </summary>
public sealed class HttpConnectionProbe : IConnectionProbe
{
    /// <summary>Per-request timeout — the settings UI should not hang on a dead host.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;

    public HttpConnectionProbe(HttpClient http) => _http = http;

    public async Task<ConnectionTestResult> ProbeAsync(ConnectionTarget target, string baseUrl, string credential, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Registry probes validate the TOKEN itself when one is supplied:
        // the public filters GET answers 200 to any caller, so a bogus token
        // would look "working". /api/auth/tokens requires a valid bearer
        // token — 401 there means the credential is not registered.
        var validatingToken = target == ConnectionTarget.Registry && !string.IsNullOrWhiteSpace(credential);
        string path = (target, validatingToken) switch
        {
            (ConnectionTarget.Registry, true) => "api/auth/tokens",
            (ConnectionTarget.Registry, false) => "api/registry/v1/filters",
            _ => "System/Info" // JellyfinApi (and the unreachable exhaustive arm)
        };

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new ConnectionTestResult
            {
                Target = target.ToString(),
                Ok = false,
                Detail = "Base URL is not a valid absolute http(s) URL."
            };
        }

        var full = new Uri(uri, path);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, full);
            if (target == ConnectionTarget.Registry && !string.IsNullOrWhiteSpace(credential))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            }
            if (target == ConnectionTarget.JellyfinApi && !string.IsNullOrWhiteSpace(credential))
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{credential}\"");
            }

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            sw.Stop();
            var ok = (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            var detail = ok && validatingToken
                ? "Device token validated by the registry."
                : DetailFor(target, response.StatusCode);
            return new ConnectionTestResult
            {
                Target = target.ToString(),
                Ok = ok,
                StatusCode = (int)response.StatusCode,
                LatencyMs = sw.ElapsedMilliseconds,
                Detail = detail
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new ConnectionTestResult
            {
                Target = target.ToString(),
                Ok = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Detail = $"Timed out after {DefaultTimeout.TotalSeconds:0}s — host unreachable or not responding."
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or PlatformNotSupportedException)
        {
            sw.Stop();
            return new ConnectionTestResult
            {
                Target = target.ToString(),
                Ok = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Detail = "Connection failed: " + ex.Message
            };
        }
    }

    private static string DetailFor(ConnectionTarget target, HttpStatusCode status) => target switch
    {
        ConnectionTarget.Registry when status == HttpStatusCode.Unauthorized
            => "Registry reachable, but the device token was rejected (401).",
        ConnectionTarget.Registry when status == HttpStatusCode.Forbidden
            => "Registry reachable, but the device token lacks permission (403).",
        ConnectionTarget.JellyfinApi when status == HttpStatusCode.Unauthorized
            => "Jellyfin reachable, but the API key was rejected (401).",
        _ => $"HTTP {(int)status} {status}."
    };
}

/// <summary>
/// Settings-page diagnostics endpoint (PLG-001 config surface): tests one of
/// the configured remote connections with the CURRENT form values so an admin
/// can verify URLs/tokens before saving. Credentials are accepted in the
/// request but never echoed in the response.
/// </summary>
[ApiController]
[Route("AngelFin")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinConnectionTestController : ControllerBase
{
    [HttpPost("test-connection")]
    public async Task<IActionResult> TestConnection([FromBody] ConnectionTestRequest request)
    {
        var result = await TestCore(request).ConfigureAwait(false);
        // camelCase to match the settings-page JS and the other AngelFin controllers.
        return Ok(new
        {
            target = result.Target,
            ok = result.Ok,
            statusCode = result.StatusCode,
            latencyMs = result.LatencyMs,
            detail = result.Detail
        });
    }

    /// <summary>Core handler; shared by the action and tests. [NonAction] keeps
    /// the optional probe parameter out of ASP.NET's body-binding inference.</summary>
    [NonAction]
    public Task<ConnectionTestResult> TestCore(ConnectionTestRequest request, IConnectionProbe? probe = null)
    {
        var target = ParseTarget(request?.Target);
        if (target is null)
        {
            return Task.FromResult(new ConnectionTestResult
            {
                Target = request?.Target ?? string.Empty,
                Ok = false,
                Detail = "Unknown target — expected \"registry\" or \"jellyfinApi\"."
            });
        }

        // The registry target always probes the production Community app —
        // the URL is not configurable, only the device token is user-supplied.
        var baseUrl = target.Value == ConnectionTarget.Registry
            ? AngelFinPlugin.CommunityRegistryBaseUrl
            : request!.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return Task.FromResult(new ConnectionTestResult
            {
                Target = target.Value.ToString(),
                Ok = false,
                Detail = "Base URL is empty — fill it in before testing."
            });
        }

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.FromResult(new ConnectionTestResult
            {
                Target = target.Value.ToString(),
                Ok = false,
                Detail = "Base URL is not a valid absolute http(s) URL."
            });
        }

        probe ??= new HttpConnectionProbe(new HttpClient());
        return probe.ProbeAsync(target.Value, baseUrl, request!.Credential ?? string.Empty);
    }

    private static ConnectionTarget? ParseTarget(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "registry" => ConnectionTarget.Registry,
        "jellyfinapi" or "jellyfin" => ConnectionTarget.JellyfinApi,
        _ => null
    };
}
