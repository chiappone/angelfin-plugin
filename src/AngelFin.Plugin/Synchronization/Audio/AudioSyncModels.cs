using System;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>Result of optional audio-based alignment against a reference audio fingerprint.</summary>
public sealed record AudioAlignmentResult(
    long OffsetMs,
    double Confidence,
    double PeakCorrelation,
    double PeakRatio,
    int WindowsEvaluated,
    int WindowsUsed,
    int InlierCount,
    double TemporalCoverage);

/// <summary>Outcome of optional subtitle-audio validation (never establishes reference alignment itself).</summary>
public enum AudioValidationOutcome
{
    Unknown,
    Consistent,
    Conflicting
}

/// <summary>Subtitle-audio validation verdict with bounded numeric diagnostics.</summary>
public sealed record SubtitleAudioValidationResult(
    AudioValidationOutcome Outcome,
    long? AudioPeakOffsetMs,
    double Confidence,
    int WindowsEvaluated,
    int WindowsUsed,
    int WindowsConsistent,
    int WindowsConflicting)
{
    public static readonly SubtitleAudioValidationResult Unknown = new(
        AudioValidationOutcome.Unknown, null, 0.0, 0, 0, 0, 0);
}

/// <summary>
/// Pure observation passed to the analyzer when an optional audio provider
/// produced a passing audio-fingerprint alignment. Feeds the consensus path as
/// one independent evidence method — numeric only, no samples.
/// </summary>
public sealed record AudioAlignmentObservation(
    long OffsetMs,
    double Confidence,
    double PeakCorrelation,
    double PeakRatio,
    int WindowsUsed,
    int WindowsTotal,
    double TemporalCoverage);

/// <summary>
/// Pure observation passed to the analyzer for subtitle-audio validation.
/// Consistent may support approval in diagnostics but never raises confidence;
/// Conflicting sets RequiresReview and halves confidence.
/// </summary>
public sealed record SubtitleAudioValidation(
    AudioValidationOutcome Outcome,
    long? AudioPeakOffsetMs,
    double Confidence,
    int WindowsEvaluated,
    int WindowsUsed,
    int WindowsConsistent,
    int WindowsConflicting)
{
    public static readonly SubtitleAudioValidation Unknown = new(
        AudioValidationOutcome.Unknown, null, 0.0, 0, 0, 0, 0);
}
