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
    /// External-inference consent disclosure acknowledgement (spec §6.4/§7).
    /// Sending subtitles/frames to a user-configured external LLM endpoint is
    /// external inference; generation cannot be enabled until this is true.
    /// </summary>
    [JsonPropertyName("externalInferenceConsent")]
    public bool ExternalInferenceConsent { get; set; }

    /// <summary>
    /// Master generation toggle. Clamped to false unless
    /// <see cref="ExternalInferenceConsent"/> is true (consent gates the
    /// toggle — spec acceptance criteria).
    /// </summary>
    [JsonPropertyName("generationEnabled")]
    public bool GenerationEnabled { get; set; }

    /// <summary>True when an LLM endpoint URL is configured (wordlist-only path needs none).</summary>
    [JsonIgnore]
    public bool HasLlmEndpoint => !string.IsNullOrWhiteSpace(LlmEndpointUrl);

    /// <summary>
    /// True when the pipeline can run LLM-assisted generation: enabled,
    /// consented and an endpoint configured. The wordlist-only analysis path
    /// requires none of these (PLG-109 gate matrix).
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
        LlmModelAutoDetect = LlmModelAutoDetect,
        VisionConfirmEnabled = VisionConfirmEnabled,
        VisionSweepEnabled = VisionSweepEnabled,
        CategoryScope = new Dictionary<string, bool>(CategoryScope),
        SubtitleFallbackEnabled = SubtitleFallbackEnabled,
        ExternalInferenceConsent = ExternalInferenceConsent,
        GenerationEnabled = GenerationEnabled
    };

    /// <summary>
    /// Applies the invariants: consent gates the generation toggle and the
    /// concurrency setting is fixed at 1 in v1 (display-only). Called on load
    /// and before save.
    /// </summary>
    public void Clamp()
    {
        if (!ExternalInferenceConsent)
        {
            GenerationEnabled = false;
        }

        if (CategoryScope.Count == 0)
        {
            CategoryScope = DefaultCategoryScope();
        }
    }
}
