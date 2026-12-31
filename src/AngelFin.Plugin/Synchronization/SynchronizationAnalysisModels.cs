using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization.Audio;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Evidence origin of an extracted anchor candidate.</summary>
public enum AnchorKind
{
    /// <summary>Full/partial dialogue label (wordlist or LLM) matched as text.</summary>
    LabelText,

    /// <summary>Descriptive non-language label (visual/action description).</summary>
    DescriptionLabel,

    /// <summary>
    /// Wave 6: single masked/plain profanity-term token from a language entry;
    /// matched by the term matcher against local cue words.
    /// </summary>
    TermToken
}

/// <summary>
/// One extracted dialogue anchor candidate from a filter timeline (spec §5).
/// <see cref="ReferenceAnchorMs"/> is the reference cue START: for wordlist
/// entries the label IS the cue text and the entry was built as
/// <c>cue.StartMs - CuePadMs .. cue.EndMs + CuePadMs</c>; for other provenance
/// the entry's own start is the best available reference and the anchor is
/// flagged <see cref="LowerConfidence"/>.
/// </summary>
public sealed record AnchorCandidate(
    long ReferenceAnchorMs,
    long ReferenceEndMs,
    string NormalizedText,
    string MatchForm,
    bool Truncated,
    int TokenCount,
    double Weight,
    bool LowerConfidence,
    string? ProvenanceSource,
    AnchorKind Kind = AnchorKind.LabelText);

/// <summary>One accepted anchor ↔ local cue correspondence.</summary>
public sealed record AnchorMatch(
    AnchorCandidate Anchor,
    int CueIndex,
    long LocalMs,
    long OffsetMs,
    double Weight,
    bool ResolvedFromAmbiguity);

/// <summary>Output of <see cref="SubtitleAnchorMatcher.Match"/>: accepted matches plus drop counters.</summary>
public sealed record AnchorMatchSet(
    IReadOnlyList<AnchorMatch> Matched,
    int TotalAnchors,
    int AmbiguousDropped,
    int ChronologyDropped,
    int DuplicateCueDropped,
    int PrefixMatched,
    int Unmatched);

/// <summary>Options for the robust constant-offset estimator.</summary>
public sealed record OffsetEstimationOptions(
    long MinInlierToleranceMs = 150,
    long MaxInlierToleranceMs = 400,
    int MaxIterations = 5,
    double MinHoldoutCoverage = 0.60)
{
    public static OffsetEstimationOptions From(SynchronizationSettings settings) => new(
        settings.MinInlierToleranceMs,
        settings.MaxInlierToleranceMs,
        MaxIterations: 5,
        settings.MinHoldoutCoverage);
}

/// <summary>Robust constant-offset estimate with residual / holdout diagnostics.</summary>
public sealed record EstimateResult(
    bool Sufficient,
    long OffsetMs,
    long MedianResidualMs,
    long P95ResidualMs,
    double InlierRatio,
    double ScaledMad,
    long ToleranceMs,
    int InlierCount,
    int OutlierCount,
    IReadOnlyList<int> Outliers,
    double HoldoutCoverage,
    long HoldoutMedianResidualMs,
    int HoldoutCount,
    bool HoldoutInsufficient)
{
    /// <summary>Returned for empty input / no usable offsets (never an exception).</summary>
    public static readonly EstimateResult Insufficient = new(
        Sufficient: false,
        OffsetMs: 0,
        MedianResidualMs: 0,
        P95ResidualMs: 0,
        InlierRatio: 0,
        ScaledMad: 0,
        ToleranceMs: 150,
        InlierCount: 0,
        OutlierCount: 0,
        Outliers: Array.Empty<int>(),
        HoldoutCoverage: 0,
        HoldoutMedianResidualMs: 0,
        HoldoutCount: 0,
        HoldoutInsufficient: true);
}

/// <summary>Gate thresholds derived from <see cref="SynchronizationSettings"/>.</summary>
public sealed record ConfidenceGates(
    int MinMatchedAnchors,
    double MinTemporalCoverage,
    double MinInlierRatio,
    long MaxMedianResidualMs,
    long MaxP95ResidualMs,
    double MinHoldoutCoverage,
    long AlreadyAlignedToleranceMs)
{
    public static ConfidenceGates From(SynchronizationSettings settings) => new(
        settings.MinMatchedAnchors,
        settings.MinTemporalCoverage,
        settings.MinInlierRatio,
        settings.MaxMedianResidualMs,
        settings.MaxP95ResidualMs,
        settings.MinHoldoutCoverage,
        settings.AlreadyAlignedToleranceMs);
}

/// <summary>Measured metrics fed to <see cref="ConfidenceModel.Evaluate"/>.</summary>
public sealed class ConfidenceMetrics
{
    public int MatchedAnchors { get; init; }

    public int TotalAnchors { get; init; }

    public int AmbiguousDropped { get; init; }

    public int DuplicateCueDropped { get; init; }

    public double TemporalCoverage { get; init; }

    public bool RuntimeUnknown { get; init; }

    public double InlierRatio { get; init; }

    public long MedianResidualMs { get; init; }

    public long P95ResidualMs { get; init; }

    /// <summary>Null when the holdout set was too small (gate passes vacuously).</summary>
    public double? HoldoutCoverage { get; init; }

    public bool HoldoutInsufficient { get; init; }

    public int HoldoutAnchorCount { get; init; }

    public bool AnyLowerConfidenceAnchor { get; init; }

    public long OffsetMs { get; init; }

    public bool NoLocalCues { get; init; }
}

/// <summary>Explainable confidence result: score, mapped state, failed gate names and JSON diagnostics.</summary>
public sealed record ConfidenceResult(
    double Confidence,
    SynchronizationState Status,
    IReadOnlyList<string> FailedGates,
    string DiagnosticsJson);

/// <summary>Request for one offline synchronization analysis (pure data; no Jellyfin types).</summary>
public sealed record SynchronizationAnalysisRequest(
    SynchronizationKey Key,
    FilterDocument Timeline,
    IReadOnlyList<SubtitleCue> LocalCues,
    long? RuntimeMs,
    string SubtitleKey = "",
    string AudioTrackKey = "",
    string FileIdentity = "",
    string LocalRuntimeFingerprint = "",
    AudioAlignmentObservation? AudioAlignment = null,
    SubtitleAudioValidation? AudioValidation = null);

/// <summary>Analyzer outcome: always a result record plus an optional human error.</summary>
public sealed record SynchronizationAnalysisOutcome(SynchronizationResult Result, string? Error);

/// <summary>Result of the weaker timing-only matcher (wordlist-only timelines).</summary>
public sealed record TimingOnlyMatchResult(
    long OffsetMs,
    double Confidence,
    int AlignedEvents,
    int ReferenceEvents,
    double TemporalCoverage);
