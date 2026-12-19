using System;
using System.Collections.Concurrent;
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

    /// <summary>Anthropic API version header value (x-api-key auth).</summary>
    public const string AnthropicVersion = "2023-06-01";

    /// <summary>
    /// Value sent as <c>reasoning_effort</c> on OpenAI-compatible requests.
    /// Classification and vision prompts want a direct answer, not hidden
    /// chain-of-thought: a reasoning model that spends its whole
    /// <c>max_tokens</c> budget on reasoning returns EMPTY
    /// <c>message.content</c> with <c>finish_reason: "length"</c>. Every
    /// sweep sheet then parses as "no hits", every text call as zero
    /// entries, and the job still reports the vision stages Completed — the
    /// draft silently ships with 0 skips.
    /// </summary>
    public const string ReasoningEffortNone = "none";

    private const int TextMaxTokens = 4096;
    private const int VisionMaxTokens = 2000;
    private const int MaxErrorBodyChars = 500;

    /// <summary>True when <paramref name="provider"/> selects the Anthropic API.</summary>
    public static bool IsAnthropic(string? provider) =>
        string.Equals(provider?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;

    /// <summary>
    /// Endpoint|model keys known to reject <c>reasoning_effort</c> (strict
    /// OpenAI-compatible servers answer 400/422 for unknown request fields).
    /// Once probed, later calls skip the field rather than pay a failed
    /// round-trip each time.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _reasoningEffortUnsupported =
        new(StringComparer.OrdinalIgnoreCase);

    /// <param name="httpClient">
    /// Optional externally-owned client (e.g. with a proxy or base address).
    /// When omitted the client creates and owns its own.
    /// </param>
    /// <param name="timeout">Per-request timeout; defaults to <see cref="DefaultTimeout"/>.</param>
    public LlmChatClient(HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        _ownsClient = httpClient is null;
        // HttpClient.Timeout defaults to 100 s and silently undercuts the
        // per-request CTS below (a 180 s classify timeout still aborted at
        // 100 s with TaskCanceledException). Disable it on our own client so
        // _timeout is the single governing timeout; externally supplied
        // clients keep their own Timeout (their owner decides).
        _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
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
        CancellationToken ct,
        string? provider = null)
    {
        var anthropic = IsAnthropic(provider);

        string BuildPayload(bool includeReasoningEffort)
        {
            if (anthropic)
            {
                // Anthropic /v1/messages: system is a top-level string, not a message.
                return JsonSerializer.Serialize(new
                {
                    model,
                    max_tokens = TextMaxTokens,
                    system = systemPrompt,
                    messages = new object[]
                    {
                        new { role = "user", content = userPrompt },
                    },
                });
            }

            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["max_tokens"] = TextMaxTokens,
                ["messages"] = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt },
                },
            };
            if (includeReasoningEffort)
            {
                payload["reasoning_effort"] = ReasoningEffortNone;
            }

            return JsonSerializer.Serialize(payload);
        }

        return SendAsync(endpointUrl, model, apiKey, provider, BuildPayload, ct);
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
        CancellationToken ct,
        string? provider = null)
    {
        var anthropic = IsAnthropic(provider);

        string BuildPayload(bool includeReasoningEffort)
        {
            var content = new List<object>(imageDataUrls.Count + 1);
            if (anthropic)
            {
                // Anthropic image blocks: {type:"image",source:{type:"base64",media_type,data}}.
                foreach (var dataUrl in imageDataUrls)
                {
                    var (mediaType, data) = SplitDataUrl(dataUrl);
                    content.Add(new
                    {
                        type = "image",
                        source = new { type = "base64", media_type = mediaType, data }
                    });
                }

                content.Add(new { type = "text", text = prompt });

                return JsonSerializer.Serialize(new
                {
                    model,
                    max_tokens = VisionMaxTokens,
                    messages = new object[]
                    {
                        new { role = "user", content },
                    },
                });
            }

            foreach (var dataUrl in imageDataUrls)
            {
                content.Add(new { type = "image_url", image_url = new { url = dataUrl } });
            }

            content.Add(new { type = "text", text = prompt });

            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["max_tokens"] = VisionMaxTokens,
                ["messages"] = new object[]
                {
                    new { role = "user", content },
                },
            };
            if (includeReasoningEffort)
            {
                payload["reasoning_effort"] = ReasoningEffortNone;
            }

            return JsonSerializer.Serialize(payload);
        }

        return SendAsync(endpointUrl, model, apiKey, provider, BuildPayload, ct);
    }

    /// <summary>
    /// Provider-aware POST core: URL and auth headers differ per provider
    /// (OpenAI-compatible /chat/completions with Bearer auth; Anthropic
    /// /v1/messages with x-api-key + anthropic-version), then error mapping.
    /// For OpenAI-compatible endpoints the payload carries
    /// <c>reasoning_effort: "none"</c>; a strict server that rejects the
    /// field (400/422) gets ONE retry without it and the rejection is
    /// remembered per endpoint+model.
    /// </summary>
    private async Task<string> SendAsync(
        string endpointUrl,
        string model,
        string apiKey,
        string? provider,
        Func<bool, string> buildPayload,
        CancellationToken ct)
    {
        var anthropic = IsAnthropic(provider);
        // OpenAI-compatible: baseUrl.TrimEnd('/') + '/chat/completions' (legacy TS).
        // Anthropic: baseUrl + '/v1/messages' (a base already ending in /v1 is honored).
        var trimmed = endpointUrl.TrimEnd('/');
        var url = anthropic
            ? (trimmed.EndsWith("/v1", StringComparison.Ordinal)
                ? trimmed + "/messages"
                : trimmed + "/v1/messages")
            : trimmed + "/chat/completions";

        var cacheKey = trimmed + "|" + model;
        var includeReasoningEffort = !anthropic && !_reasoningEffortUnsupported.ContainsKey(cacheKey);
        var retriedWithoutReasoningEffort = false;

        while (true)
        {
            var payload = buildPayload(includeReasoningEffort);

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            ApplyAuth(request, anthropic, apiKey);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);

            HttpResponseMessage response;
            string body;
            try
            {
                response = await _httpClient
                    .SendAsync(request, cts.Token)
                    .ConfigureAwait(false);
                body = await response.Content
                    .ReadAsStringAsync(cts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Our own per-request timeout fired. Surface it as a
                // TimeoutException (NOT OperationCanceledException) so the
                // runner records a failed stage instead of mistaking it for a
                // caller cancellation and re-queueing the job forever.
                throw new TimeoutException(
                    $"LLM request timed out after {_timeout.TotalSeconds:0}s (endpoint {endpointUrl}, model {model}).");
            }

            using var responseScope = response;

            if (response.IsSuccessStatusCode)
            {
                if (retriedWithoutReasoningEffort)
                {
                    _reasoningEffortUnsupported.TryAdd(cacheKey, 0);
                }

                return anthropic ? ExtractAnthropicContent(body) : ExtractContent(body);
            }

            // Strict OpenAI-compatible server rejecting the unknown field —
            // retry once without reasoning_effort, then remember.
            if (includeReasoningEffort && (int)response.StatusCode is 400 or 422)
            {
                includeReasoningEffort = false;
                retriedWithoutReasoningEffort = true;
                continue;
            }

            throw new HttpRequestException(
                $"LLM API error {(int)response.StatusCode}: {Truncate(body)}");
        }
    }

    /// <summary>Auth headers per provider: Bearer (OpenAI-compatible) or x-api-key + version (Anthropic).</summary>
    private static void ApplyAuth(HttpRequestMessage request, bool anthropic, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        if (anthropic)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    /// <summary>Splits a data URL into (mediaType, base64Data); unknown shapes fall back to image/png.</summary>
    private static (string MediaType, string Data) SplitDataUrl(string dataUrl)
    {
        const string prefix = "data:";
        if (dataUrl.StartsWith(prefix, StringComparison.Ordinal))
        {
            var comma = dataUrl.IndexOf(',', prefix.Length);
            if (comma > prefix.Length)
            {
                var meta = dataUrl[prefix.Length..comma];
                var semi = meta.IndexOf(';');
                var mediaType = (semi < 0 ? meta : meta[..semi]).Trim();
                if (mediaType.Length > 0)
                {
                    return (mediaType, dataUrl[(comma + 1)..]);
                }
            }
        }

        return ("image/png", dataUrl);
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

    /// <summary>
    /// Anthropic reply: concatenates the text of every
    /// <c>content[].text</c> block; anything else → empty string.
    /// </summary>
    private static string ExtractAnthropicContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.Array)
            {
                var text = new StringBuilder();
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object &&
                        block.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String &&
                        string.Equals(type.GetString(), "text", StringComparison.Ordinal) &&
                        block.TryGetProperty("text", out var blockText) &&
                        blockText.ValueKind == JsonValueKind.String)
                    {
                        text.Append(blockText.GetString());
                    }
                }

                return text.ToString();
            }
        }
        catch (JsonException)
        {
            // Lenient: an unparseable envelope yields ''.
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
