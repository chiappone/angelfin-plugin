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

    /// <summary>
    /// Truthful scan evidence for this document: which subtitle track/source
    /// produced the transcript and how it scored, plus which vision stages
    /// really ran and how many trickplay frames they scanned. Optional; absent
    /// on legacy documents (which load and enforce exactly as before).
    /// Field names are a cross-repo contract with Community — do not rename.
    /// </summary>
    [JsonPropertyName("analysis")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterAnalysis? Analysis { get; set; }

    /// <summary>
    /// Wave 4: optional lightweight, versioned timing synchronization
    /// fingerprint (subtitle cue timing patterns: relative deltas and
    /// durations only — no cue text, paths or media ids). Absent on legacy
    /// documents; an unknown version/method is treated as absent by
    /// <c>SynchronizationFingerprintValidator</c>.
    /// </summary>
    [JsonPropertyName("synchronization")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterSynchronizationFingerprint? Synchronization { get; set; }
}

/// <summary>
/// Timing synchronization fingerprint (spec §9): compact relative cue timing
/// patterns from the reference subtitle track. Contains NO raw subtitle text,
/// audio samples, video frames or reversible media representation.
/// </summary>
public sealed class FilterSynchronizationFingerprint
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("method")]
    public string Method { get; set; } = "subtitle-timing";

    [JsonPropertyName("sourceRuntimeMs")]
    public long SourceRuntimeMs { get; set; }

    [JsonPropertyName("sourceFrameRate")]
    public double? SourceFrameRate { get; set; }

    [JsonPropertyName("windows")]
    public List<SynchronizationFingerprintWindow> Windows { get; set; } = new();
}

/// <summary>
/// One fingerprint timing window.
///
/// <c>subtitle-timing</c>: cue start deltas and cue durations (ms).
/// <c>audio-landmarks</c> (Wave 5, optional variant): <see cref="OnsetMs"/>
/// quantised onset times relative to <see cref="ReferenceTimeMs"/> (10 ms
/// quantisation, ≤ 64 entries) plus an optional coarse
/// <see cref="WindowEnergyDb"/> envelope (≤ 100 points). No audio samples are
/// stored.
/// </summary>
public sealed class SynchronizationFingerprintWindow
{
    [JsonPropertyName("referenceTimeMs")]
    public long ReferenceTimeMs { get; set; }

    [JsonPropertyName("cueDeltasMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<long> CueDeltasMs { get; set; } = new();

    [JsonPropertyName("cueDurationsMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<long> CueDurationsMs { get; set; } = new();

    /// <summary>Audio-landmarks variant: onset times relative to referenceTimeMs (10 ms quantisation).</summary>
    [JsonPropertyName("onsetMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? OnsetMs { get; set; }

    /// <summary>Audio-landmarks variant: coarse energy envelope points (sbyte, ≤ 100 points).</summary>
    [JsonPropertyName("windowEnergyDb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<sbyte>? WindowEnergyDb { get; set; }
}

/// <summary>
/// <c>meta.analysis</c> (movie/v1) and <c>episodes[i].analysis</c> (series v3)
/// evidence block contract. Field names are a cross-repo contract with the
/// Community registry — do not rename.
/// </summary>
public sealed class FilterAnalysis
{
    [JsonPropertyName("subtitles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterSubtitlesAnalysis? Subtitles { get; set; }

    [JsonPropertyName("vision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FilterVisionAnalysis? Vision { get; set; }
}

/// <summary><c>analysis.subtitles</c> — the track actually used and its gate result.</summary>
public sealed class FilterSubtitlesAnalysis
{
    /// <summary><c>"embedded"</c> or <c>"subtitlecat"</c>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("language")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Language { get; set; }

    [JsonPropertyName("cueCount")]
    public int CueCount { get; set; }

    [JsonPropertyName("dialogueWordCount")]
    public int DialogueWordCount { get; set; }

    [JsonPropertyName("firstCueMs")]
    public long FirstCueMs { get; set; }

    [JsonPropertyName("lastCueMs")]
    public long LastCueMs { get; set; }

    /// <summary>lastCueMs / runtimeMs, or null when runtime was unknown.</summary>
    [JsonPropertyName("runtimeRatio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? RuntimeRatio { get; set; }

    [JsonPropertyName("checksPassed")]
    public bool ChecksPassed { get; set; }
}

/// <summary><c>analysis.vision</c> — what the vision stages really did this run.</summary>
public sealed class FilterVisionAnalysis
{
    [JsonPropertyName("confirmRan")]
    public bool ConfirmRan { get; set; }

    [JsonPropertyName("sweepRan")]
    public bool SweepRan { get; set; }

    [JsonPropertyName("sheetsAvailable")]
    public bool SheetsAvailable { get; set; }

    /// <summary>Trickplay thumbnail frames actually sent to the vision model; null when no vision stage ran.</summary>
    [JsonPropertyName("framesScanned")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? FramesScanned { get; set; }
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

    [JsonPropertyName("warn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Warn { get; set; }
}
