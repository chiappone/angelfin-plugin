using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

/// <summary>Deterministic synthetic PCM signal builders for audio tests.</summary>
internal static class AudioTestSignals
{
    public const int SampleRate = 8000;

    public static bool SlotOn(long slotMs)
    {
        var x = (uint)(slotMs * 2654435761L + 0x9E3779B9L);
        x ^= x >> 15;
        x *= 2246822519u;
        x ^= x >> 13;
        return (x & 7) < 3;
    }

    /// <summary>Low background noise (deterministic) with high-energy bursts at absolute ms positions.</summary>
    public static short[] SynthesizeBursts(
        long startMs,
        int durationMs,
        IEnumerable<long> burstStartAbsMs,
        int burstMs = 60,
        int sampleRate = SampleRate)
    {
        var samples = new short[(int)((long)durationMs * sampleRate / 1000)];
        var background = new short[samples.Length];
        uint state = 12345;
        for (var i = 0; i < background.Length; i++)
        {
            state = state * 1664525u + 1013904223u;
            background[i] = (short)(((state >> 24) % 7) - 3);
        }

        Array.Copy(background, samples, samples.Length);
        var endAbs = startMs + durationMs;
        foreach (var burst in burstStartAbsMs)
        {
            var burstEnd = burst + burstMs;
            var lo = Math.Max(startMs, burst);
            var hi = Math.Min(endAbs, burstEnd);
            if (hi <= lo)
            {
                continue;
            }

            var from = (int)((lo - startMs) * sampleRate / 1000);
            var to = (int)((hi - startMs) * sampleRate / 1000);
            for (var i = from; i < to && i < samples.Length; i++)
            {
                samples[i] = (short)((i % 2 == 0) ? 24000 : -24000);
            }
        }

        return samples;
    }

    /// <summary>
    /// PCM whose 10 ms slot energy follows the deterministic slot schedule,
    /// shifted by <paramref name="delayMs"/> (audio activity delayed relative
    /// to the unshifted schedule).
    /// </summary>
    public static short[] SynthesizeSlotPcm(
        long startMs,
        int durationMs,
        int delayMs = 0,
        int sampleRate = SampleRate)
    {
        var samples = new short[(int)((long)durationMs * sampleRate / 1000)];
        var samplesPerMillisecond = sampleRate / 1000;
        for (var ms = 0; ms < durationMs; ms++)
        {
            var abs = startMs + ms;
            var slot = ((abs - delayMs) / 100) * 100;
            var on = SlotOn(slot);
            var value = (short)(on ? 24000 : 300);
            var from = ms * samplesPerMillisecond;
            for (var s = 0; s < samplesPerMillisecond && from + s < samples.Length; s++)
            {
                samples[from + s] = (short)((s % 2 == 0) ? value : -value);
            }
        }

        return samples;
    }

    public static short[] Silence(int durationMs, int sampleRate = SampleRate) =>
        new short[(int)((long)durationMs * sampleRate / 1000)];

    public static short[] DeterministicWave(int sampleCount, int sampleRate = SampleRate)
    {
        var samples = new short[sampleCount];
        uint state = 777;
        for (var i = 0; i < sampleCount; i++)
        {
            state = state * 1664525u + 1013904223u;
            var value = (int)((state >> 16) % 20001) - 10000;
            samples[i] = (short)value;
        }

        return samples;
    }
}
