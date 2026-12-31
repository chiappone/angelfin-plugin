using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Tests.Synchronization;

/// <summary>Deterministic fingerprint fixtures for Wave 4 tests.</summary>
internal static class FingerprintTestFixtures
{
    public const long RuntimeMs = 1_800_000;

    public static FilterSynchronizationFingerprint ValidFingerprint(
        long runtimeMs = RuntimeMs,
        int windowCount = 4,
        string method = "subtitle-timing",
        int version = 1)
    {
        var windows = new List<SynchronizationFingerprintWindow>(windowCount);
        for (var i = 0; i < windowCount; i++)
        {
            windows.Add(new SynchronizationFingerprintWindow
            {
                ReferenceTimeMs = 100_000 + i * 100_000,
                CueDeltasMs = new List<long> { 0, 10_000, 20_000, 30_000 },
                CueDurationsMs = new List<long> { 1_500, 1_500, 1_500, 1_500 }
            });
        }

        return new FilterSynchronizationFingerprint
        {
            Version = version,
            Method = method,
            SourceRuntimeMs = runtimeMs,
            SourceFrameRate = 23.976,
            Windows = windows
        };
    }

    /// <summary>
    /// 12-window fingerprint spread over a 30-minute runtime, 6 cues per window
    /// (deltas 0..50 s, duration 1.5 s). Passes the validator at RuntimeMs.
    /// </summary>
    public static FilterSynchronizationFingerprint MatchingFingerprint(
        int windowCount = 12,
        long runtimeMs = RuntimeMs)
    {
        var windows = new List<SynchronizationFingerprintWindow>(windowCount);
        for (var i = 0; i < windowCount; i++)
        {
            var reference = 100_000 + i * 150_000;
            var deltas = new List<long>();
            var durations = new List<long>();
            for (var j = 0; j < 6; j++)
            {
                deltas.Add(j * 10_000);
                durations.Add(1_500);
            }

            windows.Add(new SynchronizationFingerprintWindow
            {
                ReferenceTimeMs = reference,
                CueDeltasMs = deltas,
                CueDurationsMs = durations
            });
        }

        return new FilterSynchronizationFingerprint
        {
            Version = 1,
            Method = "subtitle-timing",
            SourceRuntimeMs = runtimeMs,
            SourceFrameRate = 23.976,
            Windows = windows
        };
    }

    /// <summary>Local cues generated from a fingerprint with no cue text at all.</summary>
    public static List<SubtitleCue> CuesForFingerprint(
        FilterSynchronizationFingerprint fingerprint,
        long offsetMs = 0,
        double scale = 1.0,
        int jitterMs = 0,
        int seed = 17,
        int skipWindow = -1,
        bool shuffleLocalDeltas = false,
        int shuffleSeed = 23)
    {
        var cues = new List<SubtitleCue>();
        var random = new Random(seed);
        var shuffleRandom = new Random(shuffleSeed);
        for (var w = 0; w < fingerprint.Windows.Count; w++)
        {
            if (w == skipWindow)
            {
                continue;
            }

            var window = fingerprint.Windows[w];
            var order = new List<int>();
            for (var j = 0; j < window.CueDeltasMs.Count; j++)
            {
                order.Add(j);
            }

            if (shuffleLocalDeltas)
            {
                for (var i = order.Count - 1; i > 0; i--)
                {
                    var k = shuffleRandom.Next(i + 1);
                    (order[i], order[k]) = (order[k], order[i]);
                }
            }

            for (var oi = 0; oi < order.Count; oi++)
            {
                var deltaIndex = order[oi];
                var jitter = jitterMs > 0 ? random.Next(-jitterMs, jitterMs + 1) : 0;
                var local = (long)Math.Round(
                    (window.ReferenceTimeMs + window.CueDeltasMs[deltaIndex]) * scale + offsetMs,
                    MidpointRounding.AwayFromZero) + jitter;
                if (local < 0)
                {
                    local = 0;
                }

                var duration = window.CueDurationsMs[deltaIndex];
                cues.Add(new SubtitleCue(cues.Count + 1, local, local + duration, string.Empty));
            }
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }
}
