using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Preferences;

/// <summary>Enforcement mode (spec §4).</summary>
public enum FilterMode
{
    Enforce,
    Notify,

    /// <summary>Never mute/seek; annotations are surfaced as a report only.</summary>
    ReportOnly
}

/// <summary>
/// Per-user filter preferences document (PLG-030, spec §4). Defaults follow the values
/// validated live on Wuthering Heights. Loading is forward-compatible: missing fields
/// keep their defaults, unknown fields are ignored.
/// </summary>
public sealed class FilterPreferences
{
    public const int MinLeadMs = 0;
    public const int MaxLeadMs = 5000;
    public const int MinClusterSkipGapMs = 0;
    public const int MaxClusterSkipGapMs = 300000;
    public const int MaxUserSeekGraceMs = 60000;

    [JsonPropertyName("muteLeadMs")]
    public int MuteLeadMs { get; set; } = 1500;

    [JsonPropertyName("muteTailMs")]
    public int MuteTailMs { get; set; } = 200;

    [JsonPropertyName("skipLeadMs")]
    public int SkipLeadMs { get; set; } = 800;

    [JsonPropertyName("skipLandingMs")]
    public int SkipLandingMs { get; set; } = 500;

    /// <summary>Grace period (ms) after a user seek during which skips do not fire (BUG 1 fix).</summary>
    [JsonPropertyName("userSeekGraceMs")]
    public int UserSeekGraceMs { get; set; } = 10_000;

    [JsonPropertyName("clusterSkipGapMs")]
    public int ClusterSkipGapMs { get; set; } = 60000;

    /// <summary>Per-category enablement. Defaults: substances false, all others true.</summary>
    [JsonPropertyName("categories")]
    public Dictionary<string, bool> Categories { get; set; } = DefaultCategories();

    /// <summary>Per-filter (or per-subcategory) action overrides, e.g. "skip" → "mute".</summary>
    [JsonPropertyName("actionOverrides")]
    public Dictionary<string, string> ActionOverrides { get; set; } = new();

    /// <summary>Minimum entry severity (1–5) to act on.</summary>
    [JsonPropertyName("minSeverity")]
    public int MinSeverity { get; set; } = 1;

    [JsonPropertyName("onlyReviewed")]
    public bool OnlyReviewed { get; set; }

    /// <summary>
    /// Enforcement mode; null = INHERIT the server default (spec §4). Persisted
    /// only when explicitly set (WhenWritingNull).
    /// </summary>
    [JsonPropertyName("mode")]
    public FilterMode? Mode { get; set; }

    public static Dictionary<string, bool> DefaultCategories() => new()
    {
        ["language"] = true,
        ["sexNudity"] = true,
        ["violence"] = true,
        ["substances"] = false,
        ["misc"] = true
    };

    /// <summary>Returns a deep copy with every field of this instance.</summary>
    public FilterPreferences Clone() => new()
    {
        MuteLeadMs = MuteLeadMs,
        MuteTailMs = MuteTailMs,
        SkipLeadMs = SkipLeadMs,
        SkipLandingMs = SkipLandingMs,
        UserSeekGraceMs = UserSeekGraceMs,
        ClusterSkipGapMs = ClusterSkipGapMs,
        Categories = new Dictionary<string, bool>(Categories),
        ActionOverrides = new Dictionary<string, string>(ActionOverrides),
        MinSeverity = MinSeverity,
        OnlyReviewed = OnlyReviewed,
        Mode = Mode
    };

    /// <summary>Clamps padding values to spec limits (leads 0–5000, gap 0–300000), in place.</summary>
    public void Clamp()
    {
        MuteLeadMs = Clamp(MuteLeadMs, MinLeadMs, MaxLeadMs);
        MuteTailMs = Clamp(MuteTailMs, MinLeadMs, MaxLeadMs);
        SkipLeadMs = Clamp(SkipLeadMs, MinLeadMs, MaxLeadMs);
        SkipLandingMs = Clamp(SkipLandingMs, MinLeadMs, MaxLeadMs);
        UserSeekGraceMs = Clamp(UserSeekGraceMs, 0, MaxUserSeekGraceMs);
        ClusterSkipGapMs = Clamp(ClusterSkipGapMs, MinClusterSkipGapMs, MaxClusterSkipGapMs);
    }

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : value > max ? max : value;
}
