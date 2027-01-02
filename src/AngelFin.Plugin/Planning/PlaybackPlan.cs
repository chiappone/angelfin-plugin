using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Planning;

/// <summary>
/// Filter preferences document (spec §4). Per Jellyfin user, with server defaults.
/// </summary>
public sealed record FilterPreferences
{
    [JsonPropertyName("muteLeadMs")]
    public long MuteLeadMs { get; init; } = 1500;

    [JsonPropertyName("muteTailMs")]
    public long MuteTailMs { get; init; } = 200;

    [JsonPropertyName("skipLeadMs")]
    public long SkipLeadMs { get; init; } = 800;

    [JsonPropertyName("skipLandingMs")]
    public long SkipLandingMs { get; init; } = 500;

    /// <summary>Grace period (ms) after a user seek during which skips do not fire (BUG 1 fix).</summary>
    [JsonPropertyName("userSeekGraceMs")]
    public long UserSeekGraceMs { get; init; } = 10_000;

    [JsonPropertyName("clusterSkipGapMs")]
    public long ClusterSkipGapMs { get; init; } = 60000;

    [JsonPropertyName("categories")]
    public CategoryToggles Categories { get; init; } = new();

    /// <summary>
    /// Category or "category/subcategory" → replacement action
    /// ("mute", "skip" or "none"). Empty map means no overrides.
    /// </summary>
    [JsonPropertyName("actionOverrides")]
    public IReadOnlyDictionary<string, string> ActionOverrides { get; init; }
        = new Dictionary<string, string>();

    [JsonPropertyName("minSeverity")]
    public int MinSeverity { get; init; } = 1;

    [JsonPropertyName("onlyReviewed")]
    public bool OnlyReviewed { get; init; }

    /// <summary>
    /// When true, enforce language-category mutes even if the active audio
    /// track language is missing, <c>und</c>, or <c>unknown</c>.
    /// </summary>
    [JsonPropertyName("enforceLanguageMutesOnUnknownAudioTrack")]
    public bool EnforceLanguageMutesOnUnknownAudioTrack { get; init; }

    [JsonPropertyName("mode")]
    public string Mode { get; init; } = "enforce";
}

/// <summary>Per-category enable toggles (spec §4 defaults; substances off).</summary>
public sealed record CategoryToggles
{
    [JsonPropertyName("language")]
    public bool Language { get; init; } = true;

    [JsonPropertyName("sexNudity")]
    public bool SexNudity { get; init; } = true;

    [JsonPropertyName("violence")]
    public bool Violence { get; init; } = true;

    [JsonPropertyName("substances")]
    public bool Substances { get; init; } = false;

    [JsonPropertyName("misc")]
    public bool Misc { get; init; } = true;

    public bool IsEnabled(string category) => category switch
    {
        "language" => Language,
        "sexNudity" => SexNudity,
        "violence" => Violence,
        "substances" => Substances,
        "misc" => Misc,
        _ => true // unknown categories are not disabled by toggles
    };
}

/// <summary>A normalized, half-open [StartMs, EndMs) execution interval.</summary>
public sealed record PlanInterval
{
    public required long StartMs { get; init; }
    public required long EndMs { get; init; }

    /// <summary>Padded start (start − lead), clamped to ≥ 0. Populated by the compiler.</summary>
    public long PaddedStartMs { get; init; }

    /// <summary>Padded end (end + tail), clamped to the edition runtime. Populated by the compiler.</summary>
    public long PaddedEndMs { get; init; }
}

/// <summary>
/// A compiled playback plan (PLG-015): normalized mute/skip intervals plus
/// warnings. Padding is metadata here; the executor applies it (already
/// pre-computed and runtime-clamped into PaddedStartMs/PaddedEndMs).
/// </summary>
public sealed record PlaybackPlan
{
    public IReadOnlyList<PlanInterval> MuteIntervals { get; init; } = Array.Empty<PlanInterval>();
    public IReadOnlyList<PlanInterval> SkipIntervals { get; init; } = Array.Empty<PlanInterval>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
