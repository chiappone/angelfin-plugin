using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>Tuning knobs for audio-landmark fingerprint generation.</summary>
public sealed class AudioFingerprintGenerationOptions
{
    public double StartFraction { get; set; } = 0.04;
    public double EndFraction { get; set; } = 0.92;
    public int MinOnsetsPerWindow { get; set; } = 4;
    public int MaxOnsetsPerWindow { get; set; } = 64;
    public int MaxEnergyPoints { get; set; } = 100;
    public double OnsetThreshold { get; set; } = 0.15;
    public int MinWindows { get; set; } = 4;
    public int MaxWindows { get; set; } = 32;
}

/// <summary>
/// Wave 5 optional audio-landmark fingerprint generator (spec §10). Compact
/// onset times (10 ms quantisation, ≤ 64 per window) plus a coarse energy
/// envelope (sbyte, ≤ 100 points) — never audio samples. Pure/deterministic
/// over already-decoded windows; <see cref="GenerateAsync"/> orchestrates
/// short window reads through an injected <see cref="IAudioSampleProvider"/>
/// only when audio analysis is enabled. Generation stays opt-in (no automatic
/// pipeline attachment yet).
/// </summary>
public static class AudioFingerprintGenerator
{
    /// <summary>
    /// Builds a validated <c>audio-landmarks</c> fingerprint from already
    /// decoded envelope windows. Returns null when too few windows qualify or
    /// validation fails.
    /// </summary>
    public static FilterSynchronizationFingerprint? Generate(
        IReadOnlyList<(long ReferenceTimeMs, AudioEnvelope Envelope)>? windows,
        long runtimeMs,
        double? sourceFrameRate = null,
        AudioFingerprintGenerationOptions? options = null)
    {
        try
        {
            options ??= new AudioFingerprintGenerationOptions();
            if (windows is null || windows.Count == 0 || runtimeMs <= 0)
            {
                return null;
            }

            var minOnsets = Math.Max(SynchronizationFingerprintValidator.MinAudioOnsetsPerWindow, options.MinOnsetsPerWindow);
            var maxOnsets = Math.Clamp(
                options.MaxOnsetsPerWindow,
                minOnsets,
                SynchronizationFingerprintValidator.MaxAudioOnsetsPerWindow);
            var maxEnergy = Math.Clamp(options.MaxEnergyPoints, 1, SynchronizationFingerprintValidator.MaxWindowEnergyPoints);

            var built = new List<SynchronizationFingerprintWindow>();
            foreach (var (referenceTimeMs, envelope) in windows)
            {
                if (envelope is null || envelope.FrameCount == 0 || referenceTimeMs < 0)
                {
                    continue;
                }

                var onsets = ExtractOnsets(envelope, options.OnsetThreshold, maxOnsets);
                if (onsets.Count < minOnsets)
                {
                    continue;
                }

                var energy = CoarseEnergy(envelope, maxEnergy);
                built.Add(new SynchronizationFingerprintWindow
                {
                    ReferenceTimeMs = referenceTimeMs,
                    CueDeltasMs = null!,
                    CueDurationsMs = null!,
                    OnsetMs = onsets,
                    WindowEnergyDb = energy
                });
            }

            var minWindows = Math.Max(
                SynchronizationFingerprintValidator.MinWindows,
                Math.Min(options.MinWindows, SynchronizationFingerprintValidator.MaxWindows));
            if (built.Count < minWindows || built.Count > SynchronizationFingerprintValidator.MaxWindows)
            {
                return null;
            }

            built.Sort(static (a, b) => a.ReferenceTimeMs.CompareTo(b.ReferenceTimeMs));
            var unique = new List<SynchronizationFingerprintWindow>(built.Count);
            foreach (var window in built)
            {
                if (unique.Count > 0 && unique[^1].ReferenceTimeMs == window.ReferenceTimeMs)
                {
                    continue;
                }

                unique.Add(window);
            }

            if (unique.Count < minWindows)
            {
                return null;
            }

            var fingerprint = new FilterSynchronizationFingerprint
            {
                Version = SynchronizationFingerprintValidator.CurrentVersion,
                Method = SynchronizationFingerprintValidator.MethodAudioLandmarks,
                SourceRuntimeMs = runtimeMs,
                SourceFrameRate = sourceFrameRate is double rate && rate > 0 && double.IsFinite(rate)
                    ? rate
                    : null,
                Windows = unique
            };

            return SynchronizationFingerprintValidator.Validate(fingerprint, runtimeMs).Ok
                ? fingerprint
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads short 8 kHz windows distributed over the runtime through
    /// <paramref name="provider"/> and builds an audio-landmark fingerprint.
    /// Short-circuits to null when audio analysis is disabled, the provider is
    /// missing, the media path is blank, or too few windows qualify.
    /// </summary>
    public static async Task<FilterSynchronizationFingerprint?> GenerateAsync(
        string? mediaPath,
        long runtimeMs,
        IAudioSampleProvider? provider,
        SynchronizationSettings settings,
        double? sourceFrameRate = null,
        AudioFingerprintGenerationOptions? options = null,
        CancellationToken ct = default)
    {
        try
        {
            if (settings is null || !settings.EnableAudioAnalysis || provider is null
                || string.IsNullOrWhiteSpace(mediaPath) || runtimeMs <= 0)
            {
                return null;
            }

            options ??= new AudioFingerprintGenerationOptions();
            var count = Math.Clamp(settings.AudioWindowCount, 1, 16);
            if (count < options.MinWindows)
            {
                return null;
            }

            var windowMs = Math.Clamp(settings.AudioWindowSeconds, 5, 120) * 1000;
            windowMs = Math.Min(windowMs, (int)Math.Min(runtimeMs, 30_000));
            if (windowMs < 1000)
            {
                return null;
            }

            var windows = new List<(long ReferenceTimeMs, AudioEnvelope Envelope)>();
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fraction = count == 1
                    ? options.StartFraction
                    : options.StartFraction + (options.EndFraction - options.StartFraction) * i / (count - 1);
                var start = (long)Math.Round(runtimeMs * fraction, MidpointRounding.AwayFromZero);
                var maxStart = Math.Max(0, runtimeMs - windowMs);
                if (start > maxStart)
                {
                    start = maxStart;
                }

                var envelope = await provider.GetEnvelopeAsync(mediaPath, start, windowMs, ct)
                    .ConfigureAwait(false);
                if (envelope is not null)
                {
                    windows.Add((start, envelope));
                }
            }

            return Generate(windows, runtimeMs, sourceFrameRate, options);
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

    private static List<int> ExtractOnsets(AudioEnvelope envelope, double threshold, int maxOnsets)
    {
        var strength = envelope.OnsetStrength;
        var candidates = new List<(int Frame, double Strength)>();
        var minStrength = Math.Clamp(threshold, 0.0, 1.0);

        for (var i = 1; i < strength.Length; i++)
        {
            var value = strength[i];
            if (value < minStrength)
            {
                continue;
            }

            if (value < strength[i - 1])
            {
                continue;
            }

            if (i + 1 < strength.Length && value < strength[i + 1])
            {
                continue;
            }

            candidates.Add((i, value));
        }

        if (candidates.Count == 0)
        {
            return new List<int>();
        }

        if (candidates.Count > maxOnsets)
        {
            // Keep the strongest onsets deterministically (tie-break earliest).
            var sorted = new List<(int Frame, double Strength)>(candidates);
            sorted.Sort(static (a, b) =>
            {
                var byStrength = b.Strength.CompareTo(a.Strength);
                return byStrength != 0 ? byStrength : a.Frame.CompareTo(b.Frame);
            });
            candidates = sorted.GetRange(0, maxOnsets);
        }

        var onsetMs = new List<int>(candidates.Count);
        var seen = new HashSet<int>();
        foreach (var (frame, _) in candidates)
        {
            var ms = frame * AudioEnvelope.FrameIntervalMs;
            if (ms < 0 || ms > SynchronizationFingerprintValidator.MaxAudioOnsetMs)
            {
                continue;
            }

            ms -= ms % SynchronizationFingerprintValidator.AudioOnsetQuantisationMs;
            if (seen.Add(ms))
            {
                onsetMs.Add(ms);
            }
        }

        onsetMs.Sort();
        return onsetMs;
    }

    private static List<sbyte> CoarseEnergy(AudioEnvelope envelope, int maxPoints)
    {
        var db = envelope.EnergyDb;
        var count = Math.Min(maxPoints, db.Length);
        var result = new List<sbyte>(count);
        if (count <= 0)
        {
            return result;
        }

        if (db.Length <= maxPoints)
        {
            foreach (var value in db)
            {
                result.Add(ToSbyte(value));
            }

            return result;
        }

        var lastIndex = -1;
        for (var i = 0; i < count; i++)
        {
            var index = count == 1
                ? 0
                : (int)Math.Round(i * (db.Length - 1) / (double)(count - 1), MidpointRounding.AwayFromZero);
            if (index <= lastIndex)
            {
                index = lastIndex + 1;
            }

            if (index >= db.Length)
            {
                break;
            }

            lastIndex = index;
            result.Add(ToSbyte(db[index]));
        }

        return result;
    }

    private static sbyte ToSbyte(double db)
    {
        var rounded = (int)Math.Round(db, MidpointRounding.AwayFromZero);
        return (sbyte)Math.Clamp(rounded, sbyte.MinValue, sbyte.MaxValue);
    }
}
