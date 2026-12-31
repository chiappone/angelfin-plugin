using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>
/// Wave 5 optional audio synchronization provider (spec §10). Disabled by
/// default (<c>settings.EnableAudioAnalysis == false</c>): every entry point
/// short-circuits without reading audio. Isolated from playback — only the
/// analysis paths (explicit analyze/reanalyze, scheduled analysis and the
/// benchmark runner) call it; FFmpeg never runs during playback.
///
/// Responsibilities:
///  - <see cref="TryAlignToReferenceAudio"/>: align local audio to a filter's
///    audio-landmark fingerprint using distributed short windows (envelope
///    cross-correlation, confidence threshold, weighted-median consensus).
///  - <see cref="TryValidateSubtitleAlignment"/>: validate local subtitle
///    alignment against local audio activity. It may only validate — never
///    establish reference alignment independently.
///
/// Only numeric descriptors are returned; decoded samples are discarded after
/// each window. Never throws except caller cancellation.
/// </summary>
public sealed class AudioSyncProvider
{
    /// <summary>Every window decode is capped to 30 s of audio per call.</summary>
    public const int MaxReadMs = 30_000;

    private const int MaxValidationWindowMs = 20_000;
    private const int MinValidationWindowMs = 5_000;
    private const double ValidationStartFraction = 0.05;
    private const double ValidationEndFraction = 0.85;

    private readonly IAudioSampleProvider? _samples;

    public AudioSyncProvider(IAudioSampleProvider? samples = null)
    {
        _samples = samples;
    }

    /// <summary>
    /// Aligns local audio to a filter's <c>audio-landmarks</c> fingerprint.
    /// Returns null when audio analysis is disabled, no provider/fingerprint is
    /// usable, fewer than the required windows pass, or the aggregated
    /// confidence falls below <c>settings.AudioMinConfidence</c> (never a guess).
    /// </summary>
    public async Task<AudioAlignmentResult?> TryAlignToReferenceAudio(
        string? mediaPath,
        FilterSynchronizationFingerprint? referenceFingerprint,
        SynchronizationSettings settings,
        CancellationToken ct = default)
    {
        try
        {
            if (settings is null || !settings.EnableAudioAnalysis || _samples is null
                || string.IsNullOrWhiteSpace(mediaPath) || referenceFingerprint is null)
            {
                return null;
            }

            if (!string.Equals(
                    referenceFingerprint.Method,
                    SynchronizationFingerprintValidator.MethodAudioLandmarks,
                    StringComparison.Ordinal))
            {
                return null;
            }

            if (!SynchronizationFingerprintValidator.Validate(referenceFingerprint, runtimeMs: null).Ok)
            {
                return null;
            }

            var windows = referenceFingerprint.Windows;
            if (windows is null || windows.Count == 0)
            {
                return null;
            }

            var maxOffset = Math.Max(0, settings.MaxAutomaticOffsetMs);
            var accepted = new List<(long OffsetMs, double Confidence, double Weight, long RefMs, double PeakCorr, double PeakRatio)>();
            var evaluated = 0;

            foreach (var window in windows)
            {
                ct.ThrowIfCancellationRequested();
                if (window?.OnsetMs is not { Count: > 0 } onsets)
                {
                    continue;
                }

                var refTime = Math.Max(0, window.ReferenceTimeMs);
                var spanMs = 0;
                foreach (var onset in onsets)
                {
                    if (onset > spanMs)
                    {
                        spanMs = onset;
                    }
                }

                if (spanMs <= 0)
                {
                    continue;
                }

                var searchMs = (int)Math.Min(maxOffset, Math.Max(0, (MaxReadMs - spanMs) / 2));
                var startMs = Math.Max(0, refTime - searchMs);
                var endMs = refTime + spanMs + searchMs;
                var durationMs = (int)Math.Min(MaxReadMs, endMs - startMs);
                if (durationMs < 200)
                {
                    continue;
                }

                evaluated++;
                var pcm = await _samples.ReadMonoAsync(mediaPath, startMs, durationMs, fine: false, ct)
                    .ConfigureAwait(false);
                if (pcm is null || pcm.Length == 0)
                {
                    continue;
                }

                var envelope = AudioEnvelope.FromPcm(pcm, AudioEnvelope.DefaultSampleRate);
                if (envelope is null || envelope.FrameCount == 0)
                {
                    continue;
                }

                var spanFrames = spanMs / AudioEnvelope.FrameIntervalMs;
                var referenceVector = new double[spanFrames + 1];
                foreach (var onset in onsets)
                {
                    var frame = onset / AudioEnvelope.FrameIntervalMs;
                    if (frame >= 0 && frame <= spanFrames)
                    {
                        referenceVector[frame] = 1.0;
                    }
                }

                var centerLagFrames = (int)Math.Round((refTime - startMs) / (double)AudioEnvelope.FrameIntervalMs);
                var searchFrames = searchMs / AudioEnvelope.FrameIntervalMs;
                var minOverlap = Math.Max(1, referenceVector.Length / 2);
                var candidate = AudioAlignment.SearchOffsetVectors(
                    referenceVector,
                    envelope.OnsetStrength,
                    centerLagFrames,
                    searchFrames,
                    minOverlap);

                if (candidate is null
                    || !double.IsFinite(candidate.Confidence)
                    || candidate.Confidence < settings.AudioMinConfidence)
                {
                    continue;
                }

                accepted.Add((
                    candidate.OffsetMs,
                    candidate.Confidence,
                    candidate.Confidence * onsets.Count,
                    refTime,
                    candidate.PeakCorrelation,
                    candidate.PeakRatio));
            }

            if (accepted.Count == 0)
            {
                return null;
            }

            var required = accepted.Count >= 2 ? 2 : 1;
            var tolerance = Math.Max(100, settings.AudioValidationToleranceMs);
            var allOffsets = new List<(long Value, double Weight)>(accepted.Count);
            foreach (var item in accepted)
            {
                allOffsets.Add((item.OffsetMs, item.Weight));
            }

            var median = WeightedMedian(allOffsets);
            var inliers = new List<(long OffsetMs, double Confidence, double Weight, long RefMs, double PeakCorr, double PeakRatio)>();
            foreach (var item in accepted)
            {
                if (Math.Abs(item.OffsetMs - median) <= tolerance)
                {
                    inliers.Add(item);
                }
            }

            if (inliers.Count < required)
            {
                return null;
            }

            if (accepted.Count >= 2 && inliers.Count * 2 < accepted.Count)
            {
                return null;
            }

            var inlierOffsets = new List<(long Value, double Weight)>(inliers.Count);
            var weightSum = 0.0;
            var confidenceSum = 0.0;
            var peakCorrSum = 0.0;
            var peakRatioSum = 0.0;
            long minRef = long.MaxValue;
            long maxRef = long.MinValue;
            foreach (var item in inliers)
            {
                inlierOffsets.Add((item.OffsetMs, item.Weight));
                weightSum += item.Weight;
                confidenceSum += item.Confidence * item.Weight;
                peakCorrSum += item.PeakCorr * item.Weight;
                peakRatioSum += item.PeakRatio * item.Weight;
                if (item.RefMs < minRef) minRef = item.RefMs;
                if (item.RefMs > maxRef) maxRef = item.RefMs;
            }

            if (weightSum <= 0)
            {
                return null;
            }

            var finalOffset = WeightedMedian(inlierOffsets);
            var inlierRatio = inliers.Count / (double)accepted.Count;
            var confidence = Math.Round(
                Math.Clamp((confidenceSum / weightSum) * inlierRatio, 0.0, 1.0), 4);
            if (confidence < settings.AudioMinConfidence)
            {
                return null;
            }

            var sourceRuntime = Math.Max(1, referenceFingerprint.SourceRuntimeMs);
            var coverage = Math.Round(
                Math.Clamp((maxRef - minRef) / (double)sourceRuntime, 0.0, 1.0), 4);

            return new AudioAlignmentResult(
                finalOffset,
                confidence,
                Math.Round(peakCorrSum / weightSum, 4),
                Math.Round(peakRatioSum / weightSum, 4),
                evaluated,
                accepted.Count,
                inliers.Count,
                coverage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates local subtitle alignment against local audio activity over
    /// distributed short windows. Consistent when the audio peak sits within
    /// <c>settings.AudioValidationToleranceMs</c> of the subtitle timing;
    /// Conflicting when a clear audio peak sits elsewhere; Unknown when no
    /// clear peak exists. Never establishes reference alignment independently.
    /// </summary>
    public async Task<SubtitleAudioValidationResult> TryValidateSubtitleAlignment(
        string? mediaPath,
        IReadOnlyList<SubtitleCue>? localCues,
        long runtimeMs,
        SynchronizationSettings settings,
        CancellationToken ct = default)
    {
        try
        {
            if (settings is null || !settings.EnableAudioAnalysis || _samples is null
                || string.IsNullOrWhiteSpace(mediaPath) || localCues is not { Count: > 0 }
                || runtimeMs <= 0)
            {
                return SubtitleAudioValidationResult.Unknown;
            }

            var windowCount = Math.Clamp(settings.AudioWindowCount, 1, 16);
            var requestedWindowMs = Math.Clamp(settings.AudioWindowSeconds, 5, 120) * 1000;
            var windowMs = Math.Min(requestedWindowMs, MaxValidationWindowMs);
            windowMs = Math.Min(windowMs, (int)Math.Min(runtimeMs, int.MaxValue));
            if (windowMs < MinValidationWindowMs)
            {
                return SubtitleAudioValidationResult.Unknown;
            }

            var searchMs = (int)Math.Min(
                Math.Max(0, settings.MaxAutomaticOffsetMs),
                Math.Max(0, (MaxReadMs - windowMs) / 2));
            var searchFrames = searchMs / AudioEnvelope.FrameIntervalMs;
            var windowFrames = windowMs / AudioEnvelope.FrameIntervalMs;

            var evaluated = 0;
            var used = 0;
            var consistent = 0;
            var conflicting = 0;
            var conflictingOffsets = new List<(long Value, double Weight)>();
            var confidenceSum = 0.0;
            var weightSum = 0.0;

            for (var i = 0; i < windowCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fraction = windowCount == 1
                    ? ValidationStartFraction
                    : ValidationStartFraction
                      + (ValidationEndFraction - ValidationStartFraction) * i / (windowCount - 1);
                var winStart = (long)Math.Round(runtimeMs * fraction, MidpointRounding.AwayFromZero);
                var maxStart = Math.Max(0, runtimeMs - windowMs);
                if (winStart > maxStart)
                {
                    winStart = maxStart;
                }

                var decodeStart = Math.Max(0, winStart - searchMs);
                var decodeEnd = Math.Min(runtimeMs, winStart + windowMs + searchMs);
                var durationMs = (int)(decodeEnd - decodeStart);
                if (durationMs < 500)
                {
                    continue;
                }

                var occupancy = new double[windowFrames];
                var anyActive = false;
                for (var f = 0; f < windowFrames; f++)
                {
                    var t = winStart + (long)f * AudioEnvelope.FrameIntervalMs + AudioEnvelope.FrameIntervalMs / 2;
                    var active = false;
                    foreach (var cue in localCues)
                    {
                        if (cue is null)
                        {
                            continue;
                        }

                        if (t >= cue.StartMs && t < cue.EndMs)
                        {
                            active = true;
                            break;
                        }
                    }

                    if (active)
                    {
                        occupancy[f] = 1.0;
                        anyActive = true;
                    }
                }

                if (!anyActive)
                {
                    continue;
                }

                evaluated++;
                var pcm = await _samples.ReadMonoAsync(mediaPath, decodeStart, durationMs, fine: false, ct)
                    .ConfigureAwait(false);
                if (pcm is null || pcm.Length == 0)
                {
                    continue;
                }

                var envelope = AudioEnvelope.FromPcm(pcm, AudioEnvelope.DefaultSampleRate);
                if (envelope is null || envelope.FrameCount == 0)
                {
                    continue;
                }

                var centerLagFrames = (int)Math.Round((winStart - decodeStart) / (double)AudioEnvelope.FrameIntervalMs);
                var minOverlap = Math.Max(1, windowFrames / 2);
                var candidate = AudioAlignment.SearchOffsetVectors(
                    occupancy,
                    envelope.EnergyDb,
                    centerLagFrames,
                    searchFrames,
                    minOverlap);

                if (candidate is null
                    || !double.IsFinite(candidate.Confidence)
                    || candidate.Confidence < settings.AudioMinConfidence)
                {
                    continue;
                }

                used++;
                confidenceSum += candidate.Confidence;
                weightSum += 1.0;
                if (Math.Abs(candidate.OffsetMs) <= settings.AudioValidationToleranceMs)
                {
                    consistent++;
                }
                else
                {
                    conflicting++;
                    conflictingOffsets.Add((candidate.OffsetMs, candidate.Confidence));
                }
            }

            if (used == 0 || weightSum <= 0)
            {
                return new SubtitleAudioValidationResult(
                    AudioValidationOutcome.Unknown, null, 0.0, evaluated, 0, 0, 0);
            }

            var meanConfidence = Math.Round(confidenceSum / weightSum, 4);
            if (conflicting > consistent)
            {
                var residual = WeightedMedian(conflictingOffsets);
                return new SubtitleAudioValidationResult(
                    AudioValidationOutcome.Conflicting,
                    residual,
                    meanConfidence,
                    evaluated,
                    used,
                    consistent,
                    conflicting);
            }

            return new SubtitleAudioValidationResult(
                conflicting >= consistent && conflicting > 0
                    ? AudioValidationOutcome.Conflicting
                    : AudioValidationOutcome.Consistent,
                conflicting > 0 ? WeightedMedian(conflictingOffsets) : 0,
                meanConfidence,
                evaluated,
                used,
                consistent,
                conflicting);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return SubtitleAudioValidationResult.Unknown;
        }
    }

    internal static long WeightedMedian(IReadOnlyList<(long Value, double Weight)> samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return 0;
        }

        var sorted = new List<(long Value, double Weight)>(samples);
        sorted.Sort(static (a, b) => a.Value.CompareTo(b.Value));
        var total = 0.0;
        foreach (var item in sorted)
        {
            total += Math.Max(0, item.Weight);
        }

        if (total <= 0)
        {
            sorted.Sort(static (a, b) => a.Value.CompareTo(b.Value));
            return sorted[sorted.Count / 2].Value;
        }

        var cumulative = 0.0;
        foreach (var item in sorted)
        {
            cumulative += Math.Max(0, item.Weight);
            if (cumulative >= total / 2.0)
            {
                return item.Value;
            }
        }

        return sorted[sorted.Count - 1].Value;
    }
}
