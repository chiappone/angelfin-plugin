using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>Process-wide handle for the generation config store (PLG-108). Populated by
/// the plugin entry point; when unset the controllers degrade gracefully
/// (GET returns defaults, POST reports "not available") the same way the other
/// AngelFin controllers do before initialization.</summary>
public static class AngelFinGenerationConfigRuntime
{
    public static IGenerationConfigStore? ConfigStore { get; set; }

    /// <summary>Probe factory seam for unit tests (defaults to the live HTTP probe).</summary>
    public static Func<ILlmModelProbe> ProbeFactory { get; set; } =
        () => new LlmModelProbe(new HttpClient());
}

/// <summary>
/// Generation configuration API (PLG-108, spec §6.4): read/write the server
/// generation settings and run the LLM model auto-detect probe. Bodies are
/// accepted as either form fields (settings page) or JSON. The LLM API key is
/// persisted only in the generation-config document, is never echoed back in
/// any response, and nothing from this configuration is copied into filter
/// documents (spec §7).
/// </summary>
[ApiController]
[Route("AngelFin")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinGenerationConfigController : ControllerBase
{
    [HttpGet("generation-config")]
    public IActionResult GetConfig()
    {
        var store = AngelFinGenerationConfigRuntime.ConfigStore;
        var config = store?.Get() ?? new GenerationConfig();
        return Ok(ToClientShape(config, persisted: store?.IsCustomized() ?? false));
    }

    /// <summary>Saves generation settings; accepts form or JSON bodies.</summary>
    [HttpPost("generation-config")]
    public async Task<IActionResult> SaveConfig()
    {
        var store = AngelFinGenerationConfigRuntime.ConfigStore;
        if (store is null)
        {
            return StatusCode(503, new { error = "Generation configuration store not initialized." });
        }

        var (fields, error) = await ReadRequestFields().ConfigureAwait(false);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var config = store.Get();
        if (!ApplyFields(config, fields, out var validationError))
        {
            return BadRequest(new { error = validationError });
        }

        store.Save(config);
        return Ok(ToClientShape(store.Get(), persisted: true));
    }

    /// <summary>
    /// Model auto-detect probe: tests the endpoint from the CURRENT form
    /// values (may be unsaved). Only absolute http(s) URLs are accepted. An
    /// explicit apiKey is used for this request only and never persisted or
    /// echoed; when omitted, the SAVED key is used ONLY when the requested
    /// baseUrl has the same origin (scheme + host + port) as the saved
    /// endpoint — a caller-supplied different baseUrl never receives the saved
    /// key.
    /// </summary>
    [HttpPost("generation-config/models")]
    public async Task<IActionResult> ProbeModels()
    {
        var (fields, error) = await ReadRequestFields().ConfigureAwait(false);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        fields.TryGetValue("baseUrl", out var baseUrl);
        fields.TryGetValue("apiKey", out var apiKey);
        fields.TryGetValue("provider", out var provider);
        var requestedBaseUrl = baseUrl?.Trim() ?? string.Empty;
        if (!TryParseHttpEndpoint(requestedBaseUrl, out var requestedUri))
        {
            return Ok(new
            {
                ok = false,
                statusCode = (int?)null,
                models = Array.Empty<string>(),
                selectedModel = string.Empty,
                detail = "Endpoint URL is not a valid absolute http(s) URL."
            });
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            var saved = AngelFinGenerationConfigRuntime.ConfigStore?.Get();
            if (!string.IsNullOrWhiteSpace(saved?.LlmApiKey) &&
                TryParseHttpEndpoint(saved.LlmEndpointUrl, out var savedUri) &&
                SameOrigin(requestedUri!, savedUri!))
            {
                apiKey = saved.LlmApiKey;
            }
        }

        var probe = AngelFinGenerationConfigRuntime.ProbeFactory();
        var result = await probe.ProbeAsync(requestedBaseUrl, apiKey, provider: provider).ConfigureAwait(false);

        // camelCase for the settings-page JS; the API key is never included.
        return Ok(new
        {
            ok = result.Ok,
            statusCode = result.StatusCode,
            models = result.Models,
            selectedModel = result.SelectedModel,
            detail = result.Detail
        });
    }

    private static bool TryParseHttpEndpoint(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw) ||
            !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool SameOrigin(Uri first, Uri second) =>
        string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.IdnHost, second.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        first.Port == second.Port;

    /// <summary>
    /// Core save logic shared by the action and tests. Returns false with a
    /// message when the request violates validation.
    /// </summary>
    [NonAction]
    public bool TryApply(GenerationConfig config, IReadOnlyDictionary<string, string> fields, out string? error)
    {
        return ApplyFields(config, fields, out error);
    }

    private static bool ApplyFields(GenerationConfig config, IReadOnlyDictionary<string, string> fields, out string? error)
    {
        error = null;
        if (fields.TryGetValue("llmEndpointUrl", out var endpoint))
        {
            endpoint = endpoint.Trim();
            if (endpoint.Length > 0
                && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                error = "LLM endpoint URL must be an absolute http(s) URL (or empty for the wordlist-only path).";
                return false;
            }

            config.LlmEndpointUrl = endpoint;
        }

        if (fields.TryGetValue("llmModel", out var model))
        {
            config.LlmModel = model.Trim();
        }

        if (fields.TryGetValue("llmProvider", out var provider) && !string.IsNullOrWhiteSpace(provider))
        {
            config.LlmProvider = provider.Trim();
        }

        // The API key is only overwritten when a non-empty value is supplied —
        // a blank field keeps the saved key (the UI never echoes it back).
        if (fields.TryGetValue("llmApiKey", out var apiKey))
        {
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                config.LlmApiKey = apiKey.Trim();
            }
            else if (fields.ContainsKey("llmApiKeyClear"))
            {
                config.LlmApiKey = string.Empty;
            }
        }

        if (fields.TryGetValue("llmModelAutoDetect", out var auto))
        {
            config.LlmModelAutoDetect = ParseBool(auto, config.LlmModelAutoDetect);
        }

        if (fields.TryGetValue("visionConfirmEnabled", out var confirm))
        {
            config.VisionConfirmEnabled = ParseBool(confirm, config.VisionConfirmEnabled);
        }

        if (fields.TryGetValue("visionSweepEnabled", out var sweep))
        {
            config.VisionSweepEnabled = ParseBool(sweep, config.VisionSweepEnabled);
        }

        if (fields.TryGetValue("visionSubgridSize", out var subgridRaw) &&
            int.TryParse(subgridRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var subgridVal))
        {
            config.VisionSubgridSize = Math.Clamp(subgridVal, 0, 10);
        }

        if (fields.TryGetValue("visionEnhanceTiles", out var enhanceTiles))
        {
            config.VisionEnhanceTiles = ParseBool(enhanceTiles, config.VisionEnhanceTiles);
        }

        if (fields.TryGetValue("visionTileConfirmEnabled", out var tileConfirm))
        {
            config.VisionTileConfirmEnabled = ParseBool(tileConfirm, config.VisionTileConfirmEnabled);
        }

        if (fields.TryGetValue("visionAutoSkipConfirmed", out var autoSkip))
        {
            config.VisionAutoSkipConfirmed = ParseBool(autoSkip, config.VisionAutoSkipConfirmed);
        }

        if (fields.TryGetValue("imdbParentsGuideEnabled", out var imdbGuide))
        {
            config.ImdbParentsGuideEnabled = ParseBool(imdbGuide, config.ImdbParentsGuideEnabled);
        }

        if (fields.TryGetValue("subtitleFallbackEnabled", out var fallback))
        {
            config.SubtitleFallbackEnabled = ParseBool(fallback, config.SubtitleFallbackEnabled);
        }

        if (fields.TryGetValue("categoryScope", out var scopeJson) && !string.IsNullOrWhiteSpace(scopeJson))
        {
            try
            {
                var scope = JsonSerializer.Deserialize<Dictionary<string, bool>>(scopeJson);
                if (scope is not null)
                {
                    config.CategoryScope = scope;
                }
            }
            catch (JsonException)
            {
                error = "categoryScope must be a JSON object of category → boolean.";
                return false;
            }
        }

        if (fields.TryGetValue("generationEnabled", out var enabled))
        {
            config.GenerationEnabled = ParseBool(enabled, config.GenerationEnabled);
        }

        // "generationConcurrency" is display-only and fixed at 1 in v1 —
        // deliberately ignored on input.
        config.Clamp();
        return true;
    }

    private static bool ParseBool(string value, bool fallback) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "on" => true,
        "false" or "0" or "off" => false,
        _ => fallback
    };

    /// <summary>
    /// Reads the request body as form fields or JSON, uniformly into a
    /// string→string map. Deliberately no [FromBody] parameter: [ApiController]
    /// with two body-bound parameters throws at startup.
    /// </summary>
    [NonAction]
    private async Task<(Dictionary<string, string> Fields, string? Error)> ReadRequestFields()
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync().ConfigureAwait(false);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in form.Keys)
            {
                fields[key] = form[key].ToString();
            }

            return (fields, null);
        }

        string body;
        try
        {
            using var reader = new StreamReader(Request.Body);
            body = await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return (new Dictionary<string, string>(), "Unable to read request body.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return (new Dictionary<string, string>(), null);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    fields[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                }
            }

            return (fields, null);
        }
        catch (JsonException)
        {
            return (new Dictionary<string, string>(), "Request body is not valid JSON.");
        }
    }

    private static object ToClientShape(GenerationConfig config, bool persisted) => new
    {
        llmEndpointUrl = config.LlmEndpointUrl,
        llmModel = config.LlmModel,
        llmProvider = config.LlmProvider,
        llmApiKeySet = !string.IsNullOrWhiteSpace(config.LlmApiKey),
        llmModelAutoDetect = config.LlmModelAutoDetect,
        visionConfirmEnabled = config.VisionConfirmEnabled,
        visionSweepEnabled = config.VisionSweepEnabled,
        visionSubgridSize = config.VisionSubgridSize,
        visionEnhanceTiles = config.VisionEnhanceTiles,
        visionTileConfirmEnabled = config.VisionTileConfirmEnabled,
        visionAutoSkipConfirmed = config.VisionAutoSkipConfirmed,
        imdbParentsGuideEnabled = config.ImdbParentsGuideEnabled,
        categoryScope = config.CategoryScope,
        subtitleFallbackEnabled = config.SubtitleFallbackEnabled,
        generationEnabled = config.GenerationEnabled,
        generationConcurrency = GenerationConfig.FixedConcurrency,
        llmGenerationReady = config.LlmGenerationReady,
        persisted = persisted
    };
}
