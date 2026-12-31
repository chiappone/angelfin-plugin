using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>Raw normalised cross-correlation search output (never throws).</summary>
public sealed record NccSearchResult(
    int PeakLagFrames,
    double PeakScore,
    double SecondPeakScore,
    double PeakRatio,
    double Confidence,
    double RefinedLagFrames,
    int OverlapFrames,
    int LagsEvaluated);

/// <summary>Envelope alignment candidate with sub-frame payload refinement.</summary>
public sealed record AudioAlignmentCandidate(
    long OffsetMs,
    double Confidence,
    double PeakCorrelation,
    double PeakRatio,
    double RefinedLagMs);

/// <summary>Sample-level fine alignment candidate (±MaxFineMs around a coarse lag).</summary>
public sealed record FineAlignmentResult(
    long OffsetMs,
    double Confidence,
    double PeakCorrelation,
    double PeakRatio);

/// <summary>
/// Wave 5: pure normalised cross-correlation alignment (spec §10).
///
/// Convention matches the timeline transformer: positive offset moves filter
/// events LATER (<c>localMs = referenceMs + offsetMs</c>); a positive
/// correlation lag L pairs <c>reference[i]</c> with <c>local[i + L]</c>.
/// Confidence is a composite of the normalised peak and the peak-to-second-peak
/// ratio; below the configured threshold the caller must produce no result
/// (never guess). Parabolic interpolation refines the peak to sub-frame
/// precision. Fine alignment runs sample-level correlation on raw PCM within
/// ±20 ms of a coarse lag (mkv-offset's coarse/fine shape). Deterministic,
/// pure and exception-safe.
/// </summary>
public static class AudioAlignment
{
    public const double DefaultMinConfidence = 0.5;

    /// <summary>Parabolic peak refinement; returns fractional frame lag.</summary>
    public static double RefinePeakParabolic(IReadOnlyList<double> scores, int peakIndex)
    {
        if (scores is null || peakIndex <= 0 || peakIndex >= scores.Count - 1)
        {
            return peakIndex;
        }

        var yPeak = scores[peakIndex];
        var yPrev = peakIndex > 0 ? scores[peakIndex - 1] : yPeak;
        var yNext = peakIndex < scores.Count - 1 ? scores[peakIndex + 1] : yPeak;
        var denominator = yPrev - 2.0 * yPeak + yNext;
        if (Math.Abs(denominator) < 1e-9)
        {
            return peakIndex;
        }

        var delta = 0.5 * (yPrev - yNext) / denominator;
        delta = Math.Clamp(delta, -1.0, 1.0);
        return peakIndex + delta;
    }

    /// <summary>
    /// Zero-mean normalised cross-correlation over an explicit lag range.
    /// Lag L pairs reference[i] with local[i + L]; the overlap must be at
    /// least <paramref name="minOverlapFrames"/>. Returns null when no lag has
    /// enough overlap or the peak correlation is non-positive.
    /// </summary>
    public static NccSearchResult? Search(
        IReadOnlyList<double> reference,
        IReadOnlyList<double> local,
        int minLag,
        int maxLag,
        int minOverlapFrames,
        int minPeakSeparationFrames = 30)
    {
        if (reference is null || local is null || reference.Count == 0 || local.Count == 0)
        {
            return null;
        }

        if (maxLag < minLag)
        {
            return null;
        }

        var refLen = reference.Count;
        var localLen = local.Count;
        var minOverlap = Math.Max(1, minOverlapFrames);

        // Prefix sums for reference / local means and variances.
        var refSum = new double[refLen + 1];
        var refSq = new double[refLen + 1];
        for (var i = 0; i < refLen; i++)
        {
            var v = reference[i];
            refSum[i + 1] = refSum[i] + v;
            refSq[i + 1] = refSq[i] + v * v;
        }

        var localSum = new double[localLen + 1];
        var localSq = new double[localLen + 1];
        for (var i = 0; i < localLen; i++)
        {
            var v = local[i];
            localSum[i + 1] = localSum[i] + v;
            localSq[i + 1] = localSq[i] + v * v;
        }

        var lagCount = maxLag - minLag + 1;
        var scores = new double[lagCount];
        var overlaps = new int[lagCount];
        var peakIndex = -1;
        var peakScore = double.NegativeInfinity;
        var evaluated = 0;

        for (var lag = minLag; lag <= maxLag; lag++)
        {
            var lo = Math.Max(0, -lag);
            var hi = Math.Min(refLen - 1, localLen - 1 - lag);
            var n = hi - lo + 1;
            if (n < minOverlap)
            {
                continue;
            }

            var sumX = refSum[hi + 1] - refSum[lo];
            var sumX2 = refSq[hi + 1] - refSq[lo];
            var sumY = localSum[hi + lag + 1] - localSum[lo + lag];
            var sumY2 = localSq[hi + lag + 1] - localSq[lo + lag];

            double sumXY = 0;
            for (var i = lo; i <= hi; i++)
            {
                sumXY += reference[i] * local[i + lag];
            }

            var varianceX = sumX2 - (sumX * sumX) / n;
            var varianceY = sumY2 - (sumY * sumY) / n;
            double score = 0;
            if (varianceX > 1e-12 && varianceY > 1e-12)
            {
                var numerator = sumXY - (sumX * sumY) / n;
                var denominator = Math.Sqrt(varianceX * varianceY);
                if (denominator > 1e-12)
                {
                    score = Math.Clamp(numerator / denominator, -1.0, 1.0);
                }
            }

            var idx = lag - minLag;
            scores[idx] = score;
            overlaps[idx] = n;
            evaluated++;

            if (score > peakScore)
            {
                peakScore = score;
                peakIndex = idx;
            }
        }

        if (peakIndex < 0 || evaluated == 0 || peakScore <= 0)
        {
            return null;
        }

        var peakLag = peakIndex + minLag;
        var separation = Math.Max(1, minPeakSeparationFrames);
        var secondPeak = 0.0;
        for (var idx = 0; idx < lagCount; idx++)
        {
            var lag = idx + minLag;
            if (Math.Abs(lag - peakLag) < separation)
            {
                continue;
            }

            var s = scores[idx];
            if (s > secondPeak)
            {
                secondPeak = s;
            }
        }

        var peakRatio = peakScore > 1e-9
            ? Math.Clamp((peakScore - secondPeak) / peakScore, 0.0, 1.0)
            : 0.0;
        var confidence = Math.Clamp(peakScore, 0.0, 1.0) * (0.5 + 0.5 * peakRatio);
        confidence = Math.Round(Math.Clamp(confidence, 0.0, 1.0), 4);

        var refined = RefinePeakParabolic(scores, peakIndex);
        return new NccSearchResult(
            PeakLagFrames: peakLag,
            PeakScore: Math.Round(peakScore, 4),
            SecondPeakScore: Math.Round(secondPeak, 4),
            PeakRatio: Math.Round(peakRatio, 4),
            Confidence: confidence,
            RefinedLagFrames: refined + minLag,
            OverlapFrames: overlaps[peakIndex],
            LagsEvaluated: evaluated);
    }

    /// <summary>
    /// Searches lags centred on <paramref name="centerLagFrames"/> ±
    /// <paramref name="searchFrames"/> and converts the refined peak into an
    /// offset in milliseconds (positive = local later than reference).
    /// </summary>
    public static AudioAlignmentCandidate? SearchOffsetVectors(
        IReadOnlyList<double> reference,
        IReadOnlyList<double> local,
        int centerLagFrames,
        int searchFrames,
        int minOverlapFrames,
        int minPeakSeparationFrames = 30)
    {
        var search = Math.Max(0, searchFrames);
        var result = Search(
            reference,
            local,
            centerLagFrames - search,
            centerLagFrames + search,
            minOverlapFrames,
            minPeakSeparationFrames);
        if (result is null)
        {
            return null;
        }

        var offsetFrames = result.RefinedLagFrames - centerLagFrames;
        var offsetMs = (long)Math.Round(offsetFrames * AudioEnvelope.FrameIntervalMs, MidpointRounding.AwayFromZero);
        var refinedLagMs = Math.Round(offsetFrames * AudioEnvelope.FrameIntervalMs, 3);
        return new AudioAlignmentCandidate(
            offsetMs,
            result.Confidence,
            result.PeakScore,
            result.PeakRatio,
            refinedLagMs);
    }

    /// <summary>
    /// Aligns two equal-rate envelopes over ±<paramref name="maxLagMs"/> and
    /// returns null when the composite confidence is below
    /// <paramref name="minConfidence"/> (never a guess).
    /// </summary>
    public static AudioAlignmentCandidate? AlignEnvelopes(
        AudioEnvelope? reference,
        AudioEnvelope? local,
        long maxLagMs,
        double minConfidence = DefaultMinConfidence)
    {
        if (reference is null || local is null || reference.FrameCount == 0 || local.FrameCount == 0)
        {
            return null;
        }

        if (reference.SampleRate != local.SampleRate)
        {
            return null;
        }

        var lagFrames = (int)Math.Max(1, maxLagMs / AudioEnvelope.FrameIntervalMs);
        var minOverlap = Math.Max(1, (int)Math.Ceiling(Math.Min(reference.FrameCount, local.FrameCount) * 0.6));
        var minSeparation = Math.Max(1, 30);

        return AlignVectors(
            reference.EnergyDb,
            local.EnergyDb,
            lagFrames,
            minOverlap,
            minConfidence,
            minSeparation);
    }

    private static AudioAlignmentCandidate? AlignVectors(
        IReadOnlyList<double> reference,
        IReadOnlyList<double> local,
        int lagFrames,
        int minOverlapFrames,
        double minConfidence,
        int minPeakSeparationFrames)
    {
        var result = Search(
            reference,
            local,
            -lagFrames,
            lagFrames,
            minOverlapFrames,
            minPeakSeparationFrames);
        if (result is null || result.Confidence < minConfidence)
        {
            return null;
        }

        var offsetMs = (long)Math.Round(
            result.RefinedLagFrames * AudioEnvelope.FrameIntervalMs, MidpointRounding.AwayFromZero);
        return new AudioAlignmentCandidate(
            offsetMs,
            result.Confidence,
            result.PeakScore,
            result.PeakRatio,
            Math.Round(result.RefinedLagFrames * AudioEnvelope.FrameIntervalMs, 3));
    }

    /// <summary>
    /// Fine sample-level correlation on raw PCM within ±
    /// <paramref name="maxFineMs"/> (default 20 ms) of a coarse lag. PCM is
    /// box-decimated to ~2 kHz before correlation so the search stays cheap;
    /// parabolic interpolation gives sub-step refinement. Returns null when
    /// the windows are too short, sample rates differ, or the peak is
    /// non-positive.
    /// </summary>
    public static FineAlignmentResult? FineAlign(
        IReadOnlyList<short>? referencePcm,
        IReadOnlyList<short>? localPcm,
        int coarseLagMs,
        int sampleRate,
        int maxFineMs = 20)
    {
        if (referencePcm is null || localPcm is null || referencePcm.Count == 0 || localPcm.Count == 0
            || sampleRate <= 0 || maxFineMs < 0)
        {
            return null;
        }

        const int targetRate = 2000;
        var factor = Math.Max(1, sampleRate / targetRate);
        var effectiveRate = Math.Max(1, sampleRate / factor);

        var reference = Decimate(referencePcm, factor);
        var local = Decimate(localPcm, factor);
        if (reference.Count < 8 || local.Count < 8)
        {
            return null;
        }

        var rangeSamples = (int)Math.Ceiling(maxFineMs / 1000.0 * effectiveRate);
        var coarseSamples = (int)Math.Round(coarseLagMs / 1000.0 * effectiveRate);
        var minOverlap = Math.Max(1, (int)Math.Ceiling(Math.Min(reference.Count, local.Count) * 0.5));

        var result = Search(
            reference,
            local,
            coarseSamples - rangeSamples,
            coarseSamples + rangeSamples,
            minOverlap,
            minPeakSeparationFrames: 1);
        if (result is null || result.PeakScore <= 0)
        {
            return null;
        }

        var offsetMs = (long)Math.Round(
            result.RefinedLagFrames / effectiveRate * 1000.0, MidpointRounding.AwayFromZero);
        return new FineAlignmentResult(
            offsetMs,
            result.Confidence,
            result.PeakScore,
            result.PeakRatio);
    }

    private static List<double> Decimate(IReadOnlyList<short> samples, int factor)
    {
        if (factor <= 1)
        {
            var direct = new List<double>(samples.Count);
            for (var i = 0; i < samples.Count; i++)
            {
                direct.Add(samples[i] / 32768.0);
            }

            return direct;
        }

        var output = new List<double>(samples.Count / factor);
        for (var i = 0; i + factor <= samples.Count; i += factor)
        {
            double sum = 0;
            for (var j = 0; j < factor; j++)
            {
                sum += samples[i + j] / 32768.0;
            }

            output.Add(sum / factor);
        }

        return output;
    }
}
