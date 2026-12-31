using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Filters;

/// <summary>
/// A single episode timeline block inside a schema-v3 series filter document
/// (series filters contract §1.1/§1.2). Entry validation is identical to v1,
/// evaluated against this episode's <see cref="EditionInfo.RuntimeMs"/>.
/// </summary>
public sealed class FilterEpisode
{
    [JsonPropertyName("seasonNumber")]
    public int? SeasonNumber { get; set; }

    [JsonPropertyName("episodeNumber")]
    public int? EpisodeNumber { get; set; }

    [JsonPropertyName("episodeTitle")]
    public string? EpisodeTitle { get; set; }

    [JsonPropertyName("episodeTmdbId")]
    public long? EpisodeTmdbId { get; set; }

    [JsonPropertyName("edition")]
    public EditionInfo Edition { get; set; } = new();

    [JsonPropertyName("coverage")]
    public CoverageInfo? Coverage { get; set; }

    [JsonPropertyName("entries")]
    public List<FilterEntry> Entries { get; set; } = new();

    /// <summary>
    /// Optional per-episode scan evidence block (same shape as movie
    /// <c>meta.analysis</c>). Absent on legacy episode blocks.
    /// </summary>
    [JsonPropertyName("analysis")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterAnalysis? Analysis { get; set; }

    /// <summary>
    /// Optional per-episode timing synchronization fingerprint (same shape as
    /// movie <c>meta.synchronization</c>). Absent on legacy episode blocks.
    /// </summary>
    [JsonPropertyName("synchronization")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterSynchronizationFingerprint? Synchronization { get; set; }
}
