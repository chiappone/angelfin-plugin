using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Generation.Config;

/// <summary>
/// Server-wide generation configuration (PLG-108, spec §6.4). Persisted as a
/// single JSON document under <c>data/angelfin/generation-config.json</c>.
/// The pipeline reads a snapshot of this document when a generation job
/// starts (spec: changing the config affects the <em>next</em> job, never a
/// running one) — see <see cref="GenerationConfigStore.Get"/> returning an
/// immutable clone. No tokens are ever persisted here and none of these
/// values are ever copied into filter documents (spec §7).
/// </summary>
public sealed class GenerationConfig
{
    /// <summary>v1 runs generation strictly serialized (display-only setting).</summary>
    public const int FixedConcurrency = 1;

    [JsonPropertyName("llmEndpointUrl")]
    public string LlmEndpointUrl { get; set; } = string.Empty;

    [JsonPropertyName("llmModel")]
    public string LlmModel { get; set; } = string.Empty;

    /// <summary>
    /// When true the pipeline re-runs the model auto-detect probe at job start
    /// (legacy behavior: pick the first text-capable model from /models).
    /// </summary>
    [JsonPropertyName("llmModelAutoDetect")]
    public bool LlmModelAutoDetect { get; set; } = true;

    [JsonPropertyName("visionConfirmEnabled")]
    public bool VisionConfirmEnabled { get; set; } = true;

    [JsonPropertyName("visionSweepEnabled")]
    public bool VisionSweepEnabled { get; set; } = true;

    /// <summary>Category scope for generation: which categories the pipeline generates entries for.</summary>
    [JsonPropertyName("categoryScope")]
    public Dictionary<string, bool> CategoryScope { get; set; } = DefaultCategoryScope();

    /// <summary>
    /// Subtitle fallback (subtitlecat) toggle (§6.3). When off, generation
    /// relies on embedded/local subtitles only.
    /// </summary>
    [JsonPropertyName("subtitleFallbackEnabled")]
    public bool SubtitleFallbackEnabled { get; set; } = true;

    /// <summary>
    /// API provider the endpoint speaks: "openai" (OpenAI-compatible
    /// /chat/completions) or "anthropic" (Anthropic /v1/messages with
    /// x-api-key auth). Anything but "anthropic" (case-insensitive) is
    /// treated as "openai" — see <see cref="IsAnthropic"/>.
    /// </summary>
    [JsonPropertyName("llmProvider")]
    public string LlmProvider { get; set; } = "openai";

    /// <summary>
    /// Optional API key sent with every LLM request (Bearer for
    /// OpenAI-compatible endpoints, x-api-key for Anthropic). Persisted
    /// server-side in this configuration document only — never copied into
    /// filter documents, job records or API responses (spec §7).
    /// </summary>
    [JsonPropertyName("llmApiKey")]
    public string LlmApiKey { get; set; } = string.Empty;

    /// <summary>True when the configured provider is Anthropic.</summary>
    [JsonIgnore]
    public bool IsAnthropic =>
        string.Equals(LlmProvider?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Master generation toggle.
    /// </summary>
    [JsonPropertyName("generationEnabled")]
    public bool GenerationEnabled { get; set; }

    /// <summary>True when an LLM endpoint URL is configured (wordlist-only path needs none).</summary>
    [JsonIgnore]
    public bool HasLlmEndpoint => !string.IsNullOrWhiteSpace(LlmEndpointUrl);

    /// <summary>
    /// True when the pipeline can run LLM-assisted generation: enabled and an
    /// endpoint configured. The wordlist-only analysis path requires neither
    /// (PLG-109 gate matrix).
    /// </summary>
    [JsonIgnore]
    public bool LlmGenerationReady => GenerationEnabled && HasLlmEndpoint;

    public static Dictionary<string, bool> DefaultCategoryScope() => new()
    {
        ["language"] = true,
        ["sexNudity"] = true,
        ["violence"] = true,
        ["substances"] = true,
        ["misc"] = true
    };

    /// <summary>Returns a deep copy — the snapshot handed to a job at start.</summary>
    public GenerationConfig Clone() => new()
    {
        LlmEndpointUrl = LlmEndpointUrl,
        LlmModel = LlmModel,
        LlmProvider = LlmProvider,
        LlmApiKey = LlmApiKey,
        LlmModelAutoDetect = LlmModelAutoDetect,
        VisionConfirmEnabled = VisionConfirmEnabled,
        VisionSweepEnabled = VisionSweepEnabled,
        CategoryScope = new Dictionary<string, bool>(CategoryScope),
        SubtitleFallbackEnabled = SubtitleFallbackEnabled,
        GenerationEnabled = GenerationEnabled
    };

    /// <summary>
    /// Applies the invariants: the provider is normalized to
    /// "openai"/"anthropic" and the concurrency setting is fixed at 1 in v1
    /// (display-only). Called on load and before save.
    /// </summary>
    public void Clamp()
    {
        LlmProvider = IsAnthropic ? "anthropic" : "openai";

        if (CategoryScope.Count == 0)
        {
            CategoryScope = DefaultCategoryScope();
        }
    }
}
