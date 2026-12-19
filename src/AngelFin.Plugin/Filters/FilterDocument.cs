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

    /// <summary>
    /// Schema-v3 series documents carry a per-episode timeline block list;
    /// absent (null) on v1/v2 movie documents (series filters contract §1.2).
    /// </summary>
    [JsonPropertyName("episodes")]
    public List<FilterEpisode>? Episodes { get; set; }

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

    /// <summary>
    /// How this document was produced (§3.4 disclosure): which analyzers ran
    /// during generation. Lets consumers see at a glance whether vision
    /// analysis was used — entries from a subtitles-only run carry different
    /// confidence than visually confirmed ones.
    /// </summary>
    [JsonPropertyName("method")]
    public FilterMethod? Method { get; set; }

    /// <summary>
    /// Optional deterministic, spoiler-free plain-English summary of the
    /// filter's final entries (≤600 characters). Generated offline once at
    /// draft assembly from normalized entries; absent on legacy documents.
    /// </summary>
    [JsonPropertyName("filteredContentSummary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilteredContentSummary { get; set; }

    /// <summary>
    /// Generation provenance stamped by the series draft assembler: which
    /// pipeline produced the document and when. Absent (null) on movie drafts
    /// and legacy documents — omitted from JSON by WhenWritingNull options.
    /// </summary>
    [JsonPropertyName("generatedBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeneratedByInfo? GeneratedBy { get; set; }
}

/// <summary>Generation provenance block (<c>meta.generatedBy</c>).</summary>
public sealed class GeneratedByInfo
{
    [JsonPropertyName("pipeline")]
    public string? Pipeline { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("generatedAt")]
    public string? GeneratedAt { get; set; }
}

/// <summary>Draft/provenance method disclosure (subtitles-only vs vision).</summary>
public sealed class FilterMethod
{
    /// <summary>True when any vision stage ran (confirm and/or sweep).</summary>
    [JsonPropertyName("vision")]
    public bool Vision { get; set; }

    [JsonPropertyName("subtitles")]
    public bool Subtitles { get; set; } = true;

    /// <summary>True when the LLM classification stage ran (consent-gated).</summary>
    [JsonPropertyName("llm")]
    public bool Llm { get; set; }

    /// <summary>True when the vision confirm stage ran (per-candidate verification).</summary>
    [JsonPropertyName("visionConfirm")]
    public bool? VisionConfirm { get; set; }

    /// <summary>True when the vision sweep stage ran (broad scene scan).</summary>
    [JsonPropertyName("visionSweep")]
    public bool? VisionSweep { get; set; }

    /// <summary>Model identifier for the LLM/vision backend, when used.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }
}

public sealed class MetaCounts
{
    [JsonPropertyName("mute")]
    public int Mute { get; set; }

    [JsonPropertyName("skip")]
    public int Skip { get; set; }
}
