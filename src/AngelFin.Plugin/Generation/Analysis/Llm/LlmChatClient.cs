using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Generation.Analysis.Llm;

/// <summary>
/// Minimal OpenAI-compatible chat-completions client (spec §6.3, port of the
/// legacy TS <c>llmCall</c> in <c>AngelFinApp/src/lib/classifiers/llm.ts</c>
/// and the vision call in <c>vision-classifier.ts</c>). No NuGet dependencies
/// — plain <see cref="HttpClient"/>. Model auto-detect lives in
/// <c>Generation/Config/LlmModelProbe</c> and is out of scope here.
/// </summary>
public sealed class LlmChatClient : IDisposable
{
    /// <summary>
    /// Legacy TS used <c>AbortSignal.timeout(120_000)</c>; preserved as the
    /// default, configurable via the constructor for faster-failing tests
    /// and tighter deployments.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private const int TextMaxTokens = 4096;
    private const int VisionMaxTokens = 2000;
    private const int MaxErrorBodyChars = 500;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;

    /// <param name="httpClient">
    /// Optional externally-owned client (e.g. with a proxy or base address).
    /// When omitted the client creates and owns its own.
    /// </param>
    /// <param name="timeout">Per-request timeout; defaults to <see cref="DefaultTimeout"/>.</param>
    public LlmChatClient(HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        _ownsClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient();
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>
    /// POSTs a text chat-completions request and returns
    /// <c>choices[0].message.content</c> (leniently — content only; a reply
    /// without a usable content string yields the empty string, matching the
    /// legacy TS <c>?? ''</c>). Throws a clear exception on non-success.
    /// </summary>
    public Task<string> CompleteAsync(
        string endpointUrl,
        string model,
        string apiKey,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_tokens = TextMaxTokens,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt },
            },
        });

        return SendAsync(endpointUrl, apiKey, payload, ct);
    }

    /// <summary>
    /// POSTs a vision chat-completions request whose user message content is
    /// one <c>{type:"image_url",image_url:{url:...}}</c> part per data URL
    /// followed by the text prompt (legacy TS vision-classifier shape),
    /// <c>max_tokens</c> 2000. Returns <c>choices[0].message.content</c>
    /// leniently; throws a clear exception on non-success.
    /// </summary>
    public Task<string> CompleteVisionAsync(
        string endpointUrl,
        string model,
        string apiKey,
        IReadOnlyList<string> imageDataUrls,
        string prompt,
        CancellationToken ct)
    {
        var content = new List<object>(imageDataUrls.Count + 1);
        foreach (var dataUrl in imageDataUrls)
        {
            content.Add(new { type = "image_url", image_url = new { url = dataUrl } });
        }

        content.Add(new { type = "text", text = prompt });

        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_tokens = VisionMaxTokens,
            messages = new object[]
            {
                new { role = "user", content },
            },
        });

        return SendAsync(endpointUrl, apiKey, payload, ct);
    }

    /// <summary>Shared POST core: trailing-slash trim + /chat/completions, Bearer auth, error mapping.</summary>
    private async Task<string> SendAsync(string endpointUrl, string apiKey, string payload, CancellationToken ct)
    {
        // Legacy TS: baseUrl.replace(/\/+$/, '') + '/chat/completions'.
        var url = endpointUrl.TrimEnd('/') + "/chat/completions";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);

        using var response = await _httpClient
            .SendAsync(request, cts.Token)
            .ConfigureAwait(false);
        var body = await response.Content
            .ReadAsStringAsync(cts.Token)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"LLM API error {(int)response.StatusCode}: {Truncate(body)}");
        }

        return ExtractContent(body);
    }

    /// <summary>Extracts choices[0].message.content; anything else → empty string.</summary>
    private static string ExtractContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object &&
                choices[0].TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Lenient: an unparseable envelope yields '' (legacy `?? ''`).
        }

        return string.Empty;
    }

    private static string Truncate(string value) =>
        value.Length <= MaxErrorBodyChars ? value : value[..MaxErrorBodyChars];

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
