using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis.Llm;

namespace AngelFin.Plugin.Generation.Config;

/// <summary>Outcome of a model auto-detect probe (PLG-108, legacy app parity).</summary>
public sealed class LlmModelProbeResult
{
    public bool Ok { get; init; }
    public int? StatusCode { get; init; }
    /// <summary>All model ids reported by the endpoint, sorted.</summary>
    public IReadOnlyList<string> Models { get; init; } = Array.Empty<string>();
    /// <summary>Auto-selected text model (heuristic skip of embed/audio/vision-only names).</summary>
    public string SelectedModel { get; init; } = string.Empty;
    /// <summary>Human-readable outcome. Contains NO credential material.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Abstraction so unit tests can fake the remote endpoint.</summary>
public interface ILlmModelProbe
{
    Task<LlmModelProbeResult> ProbeAsync(
        string baseUrl, string? apiKey = null, CancellationToken ct = default, string? provider = null);
}

/// <summary>
/// Auto-detect probe ported from the legacy AngelFinApp
/// <c>src/app/api/settings/models/route.ts</c>: GET <c>{baseUrl}/models</c> on
/// an OpenAI-compatible endpoint (or <c>{baseUrl}/v1/models</c> with
/// x-api-key auth for Anthropic), 10s timeout, read <c>data[].id</c> (or
/// <c>.name</c>), sort, and select the first model that doesn't look like an
/// embedding/audio/vision-classifier model. The credential is used for the
/// request only and is never echoed in the result.
/// </summary>
public sealed class LlmModelProbe : ILlmModelProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Legacy heuristic: skip non-text-generation model families.</summary>
    public static readonly System.Text.RegularExpressions.Regex SkipPattern =
        new("embed|whisper|tts|audio|dall-e|clip|moderation|rerank", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private readonly HttpClient _http;

    public LlmModelProbe(HttpClient http) => _http = http;

    public async Task<LlmModelProbeResult> ProbeAsync(
        string baseUrl, string? apiKey = null, CancellationToken ct = default, string? provider = null)
    {
        var anthropic = LlmChatClient.IsAnthropic(provider);
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new LlmModelProbeResult { Detail = "Endpoint URL is not a valid absolute http(s) URL." };
        }

        // Trim trailing slashes exactly like the legacy app before appending the models path.
        var trimmed = baseUrl.Trim().TrimEnd('/');
        var path = anthropic
            ? (trimmed.EndsWith("/v1", StringComparison.Ordinal) ? "/models" : "/v1/models")
            : "/models";
        Uri full;
        try
        {
            full = new Uri(trimmed + path);
        }
        catch (UriFormatException)
        {
            return new LlmModelProbeResult { Detail = "Endpoint URL is not a valid absolute http(s) URL." };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, full);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (anthropic)
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    request.Headers.TryAddWithoutValidation("anthropic-version", LlmChatClient.AnthropicVersion);
                }
                else
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
            }

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status < 200 || status >= 300)
            {
                return new LlmModelProbeResult
                {
                    StatusCode = status,
                    Detail = $"Endpoint returned {status}."
                };
            }

            var ids = ParseModelIds(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (ids.Count == 0)
            {
                return new LlmModelProbeResult
                {
                    Ok = true,
                    StatusCode = status,
                    Detail = "Endpoint reachable, but it reported no models."
                };
            }

            var selected = ids.FirstOrDefault(id => !SkipPattern.IsMatch(id)) ?? ids[0];
            return new LlmModelProbeResult
            {
                Ok = true,
                StatusCode = status,
                Models = ids,
                SelectedModel = selected,
                Detail = $"Found {ids.Count} model(s); selected {selected}."
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new LlmModelProbeResult
            {
                Detail = $"Timed out after {DefaultTimeout.TotalSeconds:0}s — endpoint unreachable or not responding."
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or PlatformNotSupportedException)
        {
            return new LlmModelProbeResult { Detail = "Connection failed: " + ex.Message };
        }
    }

    /// <summary>Extracts sorted model ids from an OpenAI-compatible /models payload.</summary>
    public static IReadOnlyList<string> ParseModelIds(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            return data.EnumerateArray()
                .Select(m =>
                {
                    if (m.ValueKind != JsonValueKind.Object)
                    {
                        return string.Empty;
                    }

                    if (m.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        return id.GetString() ?? string.Empty;
                    }

                    if (m.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    {
                        return name.GetString() ?? string.Empty;
                    }

                    return string.Empty;
                })
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
        }
    }
}
