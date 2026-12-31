using System;
using System.Collections.Generic;
using System.Text.Json;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Outcome of fingerprint structural/size validation (never throws).</summary>
public sealed record FingerprintValidationResult(bool Ok, string? Reason);

/// <summary>
/// Wave 4: strict structural validation for <see cref="FilterSynchronizationFingerprint"/>.
///
/// Versioned + method-literal: unknown version/method is rejected and the
/// caller treats the fingerprint as absent (never guesses semantics).
/// Bounds: 4..32 windows, 4..32 cue deltas/durations per window, strictly
/// ascending non-negative deltas ≤ 120 s, duration 100..30 000 ms,
/// delta + duration ≤ 120 s, windows sorted and distinct by reference time,
/// sourceRuntimeMs within ±1 % of the document edition runtime when both are
/// known, and serialized size ≤ 16 KB. Pure, deterministic, never throws.
/// </summary>
public static class SynchronizationFingerprintValidator
{
    public const int CurrentVersion = 1;
    public const string MethodSubtitleTiming = "subtitle-timing";
    public const string MethodAudioLandmarks = "audio-landmarks";
    public const int MinWindows = 4;
    public const int MaxWindows = 32;
    public const int MinCuesPerWindow = 4;
    public const int MaxCuesPerWindow = 32;
    public const long MaxDeltaMs = 120_000;
    public const long MinDurationMs = 100;
    public const long MaxDurationMs = 30_000;
    public const int MaxSerializedBytes = 16 * 1024;
    public const double RuntimeToleranceFraction = 0.01;

    // Wave 5 audio-landmarks variant bounds.
    public const int MinAudioOnsetsPerWindow = 1;
    public const int MaxAudioOnsetsPerWindow = 64;
    public const int AudioOnsetQuantisationMs = 10;
    public const long MaxAudioOnsetMs = 30_000;
    public const int MaxWindowEnergyPoints = 100;

    private static readonly FingerprintValidationResult ValidResult = new(true, null);

    /// <summary>Estimated serialized UTF-8 size of the fingerprint in bytes.</summary>
    public static int EstimatedSizeBytes(FilterSynchronizationFingerprint fp)
    {
        if (fp is null)
        {
            return 0;
        }

        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(fp).Length;
        }
        catch
        {
            return int.MaxValue;
        }
    }

    /// <summary>
    /// Validates a fingerprint against the structural bounds and (when known)
    /// the document edition runtime.
    /// </summary>
    public static FingerprintValidationResult Validate(FilterSynchronizationFingerprint? fp, long? runtimeMs)
    {
        try
        {
            if (fp is null)
            {
                return Fail("fingerprint missing");
            }

            if (fp.Version != CurrentVersion)
            {
                return Fail("unsupported fingerprint version");
            }

            // Size bound checked early so even an oversized block with an
            // unusual method value is rejected rather than serialized/parsed.
            if (EstimatedSizeBytes(fp) > MaxSerializedBytes)
            {
                return Fail("fingerprint serialized size exceeds cap");
            }

            if (!string.Equals(fp.Method, MethodSubtitleTiming, StringComparison.Ordinal)
                && !string.Equals(fp.Method, MethodAudioLandmarks, StringComparison.Ordinal))
            {
                return Fail("unsupported fingerprint method");
            }

            if (fp.SourceRuntimeMs <= 0)
            {
                return Fail("sourceRuntimeMs must be positive");
            }

            if (runtimeMs is > 0)
            {
                var runtime = runtimeMs.Value;
                var allowed = runtime * RuntimeToleranceFraction;
                if (Math.Abs(fp.SourceRuntimeMs - runtime) > allowed)
                {
                    return Fail("sourceRuntimeMs differs from edition runtime by more than 1%");
                }
            }

            var windows = fp.Windows;
            if (windows is null || windows.Count < MinWindows || windows.Count > MaxWindows)
            {
                return Fail("windows count out of range");
            }

            return string.Equals(fp.Method, MethodAudioLandmarks, StringComparison.Ordinal)
                ? ValidateAudioLandmarks(windows)
                : ValidateSubtitleTiming(windows);
        }
        catch
        {
            return Fail("fingerprint validation failed");
        }
    }

    private static FingerprintValidationResult ValidateSubtitleTiming(
        List<SynchronizationFingerprintWindow> windows)
    {
        long previousReference = -1;
        for (var w = 0; w < windows.Count; w++)
        {
            var window = windows[w];
            if (window is null)
            {
                return Fail("null window");
            }

            if (window.ReferenceTimeMs < 0)
            {
                return Fail("referenceTimeMs must be non-negative");
            }

            if (window.ReferenceTimeMs <= previousReference)
            {
                return Fail("windows not sorted or not distinct");
            }

            previousReference = window.ReferenceTimeMs;

            var deltas = window.CueDeltasMs;
            var durations = window.CueDurationsMs;
            if (deltas is null || durations is null)
            {
                return Fail("window cue lists missing");
            }

            if (deltas.Count < MinCuesPerWindow || deltas.Count > MaxCuesPerWindow)
            {
                return Fail("cue deltas count out of range");
            }

            if (durations.Count != deltas.Count)
            {
                return Fail("cueDurationsMs length mismatch");
            }

            long previousDelta = long.MinValue;
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                var duration = durations[i];
                if (delta < 0 || delta > MaxDeltaMs)
                {
                    return Fail("cue delta out of range");
                }

                if (delta <= previousDelta)
                {
                    return Fail("cue deltas not strictly ascending");
                }

                previousDelta = delta;

                if (duration < MinDurationMs || duration > MaxDurationMs)
                {
                    return Fail("cue duration out of range");
                }

                if (delta + duration > MaxDeltaMs)
                {
                    return Fail("cue delta + duration exceeds bound");
                }
            }
        }

        return ValidResult;
    }

    private static FingerprintValidationResult ValidateAudioLandmarks(
        List<SynchronizationFingerprintWindow> windows)
    {
        long previousReference = -1;
        for (var w = 0; w < windows.Count; w++)
        {
            var window = windows[w];
            if (window is null)
            {
                return Fail("null window");
            }

            if (window.ReferenceTimeMs < 0)
            {
                return Fail("referenceTimeMs must be non-negative");
            }

            if (window.ReferenceTimeMs <= previousReference)
            {
                return Fail("windows not sorted or not distinct");
            }

            previousReference = window.ReferenceTimeMs;

            var onsets = window.OnsetMs;
            if (onsets is null || onsets.Count < MinAudioOnsetsPerWindow || onsets.Count > MaxAudioOnsetsPerWindow)
            {
                return Fail("onsetMs count out of range");
            }

            long previousOnset = -1;
            foreach (var onset in onsets)
            {
                if (onset < 0 || onset > MaxAudioOnsetMs)
                {
                    return Fail("onsetMs value out of range");
                }

                if (onset % AudioOnsetQuantisationMs != 0)
                {
                    return Fail("onsetMs value not quantised to 10 ms");
                }

                if (onset <= previousOnset)
                {
                    return Fail("onsetMs not strictly ascending");
                }

                previousOnset = onset;
            }

            var energy = window.WindowEnergyDb;
            if (energy is not null && energy.Count > MaxWindowEnergyPoints)
            {
                return Fail("windowEnergyDb count out of range");
            }
        }

        return ValidResult;
    }

    private static FingerprintValidationResult Fail(string reason) => new(false, reason);
}
