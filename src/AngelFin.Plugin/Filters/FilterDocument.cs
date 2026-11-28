using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Filters;

/// <summary>
/// Schema-v1 AngelFin Filter Document (spec §3).
/// Unknown optional fields are ignored on deserialize (spec §3.2).
/// </summary>
public sealed class FilterDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("filterId")]
    public string FilterId { get; set; } = string.Empty;

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; set; }

    [JsonPropertyName("revision")]
    public int? Revision { get; set; }

    [JsonPropertyName("work")]
    public WorkInfo Work { get; set; } = new();

    [JsonPropertyName("edition")]
    public EditionInfo Edition { get; set; } = new();

    [JsonPropertyName("coverage")]
    public CoverageInfo? Coverage { get; set; }

    [JsonPropertyName("entries")]
    public List<FilterEntry> Entries { get; set; } = new();

    [JsonPropertyName("meta")]
    public FilterMeta? Meta { get; set; }
}

public sealed class WorkInfo
{
    [JsonPropertyName("tmdbId")]
    public long? TmdbId { get; set; }

    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("mediaType")]
    public string? MediaType { get; set; }
}

public sealed class EditionInfo
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("runtimeMs")]
    public long RuntimeMs { get; set; }

    [JsonPropertyName("frameRate")]
    public double? FrameRate { get; set; }

    [JsonPropertyName("audioLanguage")]
    public string? AudioLanguage { get; set; }
}

public sealed class CoverageInfo
{
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("sexNudity")]
    public string? SexNudity { get; set; }

    [JsonPropertyName("violence")]
    public string? Violence { get; set; }

    [JsonPropertyName("substances")]
    public string? Substances { get; set; }

    [JsonPropertyName("misc")]
    public string? Misc { get; set; }
}

/// <summary>A single atomic annotation interval (spec §3).</summary>
public sealed class FilterEntry
{
    [JsonPropertyName("startMs")]
    public long StartMs { get; set; }

    [JsonPropertyName("endMs")]
    public long EndMs { get; set; }

    [JsonPropertyName("recommendedAction")]
    public string RecommendedAction { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("subcategory")]
    public string? Subcategory { get; set; }

    /// <summary>1–5 (spec §3.2).</summary>
    [JsonPropertyName("severity")]
    public int Severity { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("provenance")]
    public ProvenanceInfo? Provenance { get; set; }
}

public sealed class ProvenanceInfo
{
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }

    [JsonPropertyName("reviewed")]
    public bool? Reviewed { get; set; }
}

public sealed class FilterMeta
{
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("counts")]
    public MetaCounts? Counts { get; set; }
}

public sealed class MetaCounts
{
    [JsonPropertyName("mute")]
    public int Mute { get; set; }

    [JsonPropertyName("skip")]
    public int Skip { get; set; }
}
