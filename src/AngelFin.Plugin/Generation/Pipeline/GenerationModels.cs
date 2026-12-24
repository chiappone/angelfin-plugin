using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// Shared value types for the generation pipeline port (PLG-100/#34, spec
/// v0.2.4 §6). LEAD-OWNED file: only the pipeline integration may change it;
/// analysis modules code against these shapes as-is.
/// </summary>

/// <summary>One parsed subtitle cue (port of legacy TS parseSubtitles output).</summary>
public sealed record SubtitleCue(int Index, long StartMs, long EndMs, string Text);

/// <summary>
/// A candidate filter entry as extracted (leniently) from an LLM reply,
/// before the classification contract resolves its action and it becomes a
/// schema-v1 <see cref="Filters.FilterEntry"/>.
/// </summary>
public sealed record LlmEntryCandidate(
    long StartMs,
    long EndMs,
    string Category,
    int Severity,
    string? Subcategory,
    string? Label,
    string? Action);

/// <summary>
/// Classification contract (spec §6.3): spoken words → mute, visual
/// events/whole scenes → skip; an explicit classifier <c>action</c> overrides
/// the category default. The classifier prompt's category strings are the
/// keys of this map — both sides MUST be generated from this class.
/// </summary>
public static class CategoryActions
{
    public const string Language = "language";
    public const string SexNudity = "sexNudity";
    public const string Violence = "violence";
    public const string Substances = "substances";
    public const string Misc = "misc";

    public static readonly IReadOnlyList<string> Categories =
    [
        Language, SexNudity, Violence, Substances, Misc
    ];

    /// <summary>Category default action: language → mute, everything else → skip.</summary>
    public static string DefaultActionFor(string category) =>
        string.Equals(category, Language, StringComparison.OrdinalIgnoreCase) ? "mute" : "skip";

    /// <summary>
    /// Resolves the effective action: an explicit, recognised classifier
    /// action overrides the category default; null/empty/unknown falls back
    /// to the default (legacy TS behavior — never throws on a bad action).
    /// </summary>
    public static string ResolveAction(string category, string? explicitAction)
    {
        if (!string.IsNullOrWhiteSpace(explicitAction) &&
            (explicitAction.Equals("mute", StringComparison.OrdinalIgnoreCase) ||
             explicitAction.Equals("skip", StringComparison.OrdinalIgnoreCase)))
        {
            return explicitAction.ToLowerInvariant();
        }

        return DefaultActionFor(category);
    }

    /// <summary>Comma-joined category list for classifier prompts (single source of truth).</summary>
    public static string PromptCategoryList() => string.Join(", ", Categories);
}

/// <summary>
/// One frame window extracted from a Jellyfin trickplay sprite sheet, ready
/// for base64 encoding into a vision-model request.
/// </summary>
public sealed record TrickplayFrame(
    long TimestampMs,
    string SheetPath,
    int TileIndex,
    int TileRow,
    int TileColumn);

/// <summary>Outcome of the draft-time coverage gates (spec §6.3/§7).</summary>
public sealed record CoverageGateDecision(
    double SkipCoverage,
    bool ExceedsWarning,
    bool ExceedsHardCap,
    IReadOnlyList<string> Messages)
{
    public const double WarningThreshold = 0.15;
    public const double HardCapThreshold = 0.50;
}

/// <summary>
/// Evidence recorded by the llm-classify stage (<c>llm-stage.json</c>): whether
/// the stage really ran, per-chunk outcome counts and the LLM configuration
/// fingerprint it ran under. <c>meta.method.llm</c> is derived from this
/// artifact — never inferred from current configuration — and a resumed job
/// whose configuration changed no longer matches the fingerprint.
/// </summary>
public sealed record LlmStageEvidence(
    bool Ran,
    int TotalChunks,
    int SucceededChunks,
    int FailedChunks,
    int UnparseableChunks,
    int EntryCount,
    string? Model,
    string? Provider,
    string? EndpointUrl,
    string? ConfigFingerprint,
    int TotalAttempts = 0);
