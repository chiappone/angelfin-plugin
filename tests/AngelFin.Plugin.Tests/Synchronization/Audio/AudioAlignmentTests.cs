using System;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioAlignmentTests
{
    private static double[] Noise(int length, int seed = 4242)
    {
        var values = new double[length];
        uint state = (uint)seed;
        for (var i = 0; i < length; i++)
        {
            state = state * 1664525u + 1013904223u;
            values[i] = ((state >> 8) % 1000) / 1000.0;
        }

        return values;
    }

    [Fact]
    public void SearchOffsetVectors_RecoversPositiveOffset_WithHighConfidence()
    {
        var reference = Noise(400);
        var local = new double[600];
        const int lag = 170; // centre 100 -> +70 frames = +700 ms
        for (var i = 0; i < reference.Length; i++)
        {
            local[i + lag] = reference[i];
        }

        var candidate = AudioAlignment.SearchOffsetVectors(
            reference, local, centerLagFrames: 100, searchFrames: 100, minOverlapFrames: 200);

        Assert.NotNull(candidate);
        Assert.Equal(700, candidate!.OffsetMs);
        Assert.True(candidate.Confidence >= 0.8);
        Assert.True(candidate.PeakRatio > 0.5);
        Assert.True(candidate.PeakCorrelation > 0.9);
    }

    [Fact]
    public void SearchOffsetVectors_RecoversNegativeOffset()
    {
        var reference = Noise(400, seed: 99);
        var local = new double[500];
        const int lag = 70; // centre 100 -> -30 frames = -300 ms
        for (var i = 0; i < reference.Length; i++)
        {
            local[i + lag] = reference[i];
        }

        var candidate = AudioAlignment.SearchOffsetVectors(
            reference, local, centerLagFrames: 100, searchFrames: 100, minOverlapFrames: 180);

        Assert.NotNull(candidate);
        Assert.Equal(-300, candidate!.OffsetMs);
        Assert.True(candidate.Confidence >= 0.7);
    }

    [Fact]
    public void SearchOffsetVectors_UnrelatedSequences_HaveLowConfidence()
    {
        var reference = Noise(400, seed: 1);
        var local = Noise(400, seed: 777);

        var candidate = AudioAlignment.SearchOffsetVectors(
            reference, local, centerLagFrames: 0, searchFrames: 150, minOverlapFrames: 200);

        Assert.True(candidate is null || candidate.Confidence < 0.5);
    }

    [Fact]
    public void RefinePeakParabolic_RefinesBetweenFrames_AndClamps()
    {
        var symmetric = new[] { 0.1, 0.5, 1.0, 0.5, 0.1 };
        Assert.Equal(2.0, AudioAlignment.RefinePeakParabolic(symmetric, 2), 6);
        Assert.Equal(0.0, AudioAlignment.RefinePeakParabolic(new[] { 1.0, 0.5 }, 0), 6);
        Assert.Equal(1.0, AudioAlignment.RefinePeakParabolic(new[] { 0.5, 1.0 }, 1), 6);

        var asymmetric = new[] { 0.2, 0.9, 0.8, 0.1 };
        var refined = AudioAlignment.RefinePeakParabolic(asymmetric, 1);
        Assert.True(refined > 1.0 && refined < 2.0);

        var flat = new[] { 0.5, 0.5, 0.5 };
        Assert.Equal(1.0, AudioAlignment.RefinePeakParabolic(flat, 1), 6);
        Assert.Equal(0.0, AudioAlignment.RefinePeakParabolic(new[] { 1.0, 0.5 }, 0), 6);
    }

    [Fact]
    public void AlignEnvelopes_ShiftedPcm_RecoversOffsetAboveThreshold()
    {
        var signal = AudioTestSignals.SynthesizeBursts(0, 3000, new[] { 500L, 1400L }, burstMs: 120);
        var shifted = new short[signal.Length];
        var shiftSamples = 560; // 70 ms at 8 kHz
        for (var i = 0; i < signal.Length; i++)
        {
            shifted[i] = i >= shiftSamples ? signal[i - shiftSamples] : (short)0;
        }

        var reference = AudioEnvelope.FromPcm(signal, AudioTestSignals.SampleRate);
        var local = AudioEnvelope.FromPcm(shifted, AudioTestSignals.SampleRate);

        var candidate = AudioAlignment.AlignEnvelopes(reference, local, maxLagMs: 1000, minConfidence: 0.5);

        Assert.NotNull(candidate);
        Assert.InRange(candidate!.OffsetMs, 50, 90);
        Assert.True(candidate.Confidence >= 0.5);
    }

    [Fact]
    public void AlignEnvelopes_NullOrBelowThreshold_ReturnsNull()
    {
        Assert.Null(AudioAlignment.AlignEnvelopes(null, null, 1000));
        var reference = AudioEnvelope.FromPcm(AudioTestSignals.DeterministicWave(8000), AudioTestSignals.SampleRate);
        var other = AudioEnvelope.FromPcm(AudioTestSignals.SynthesizeSlotPcm(0, 1000, 0), AudioTestSignals.SampleRate);
        Assert.Null(AudioAlignment.AlignEnvelopes(reference, other, maxLagMs: 500, minConfidence: 0.99));
    }

    [Fact]
    public void FineAlign_RecoversShiftedSamples()
    {
        var reference = AudioTestSignals.DeterministicWave(AudioTestSignals.SampleRate * 2);
        const int shiftSamples = 96; // 12 ms at 8 kHz
        var local = new short[reference.Length + shiftSamples];
        for (var i = 0; i < reference.Length; i++)
        {
            local[i + shiftSamples] = reference[i];
        }

        var fine = AudioAlignment.FineAlign(reference, local, coarseLagMs: 10, sampleRate: 8000, maxFineMs: 20);

        Assert.NotNull(fine);
        Assert.InRange(fine!.OffsetMs, 11, 13);
        Assert.True(fine.Confidence >= 0.5);
    }

    [Fact]
    public void FineAlign_InvalidInputs_ReturnNull()
    {
        Assert.Null(AudioAlignment.FineAlign(null, new short[100], 0, 8000));
        Assert.Null(AudioAlignment.FineAlign(new short[4], new short[4], 0, 8000));
        Assert.Null(AudioAlignment.FineAlign(new short[100], new short[100], 0, 0));
    }

    [Fact]
    public void AlignmentConvention_PositiveOffset_MeansLocalLater()
    {
        var reference = Noise(300);
        var local = new double[300];
        const int lag = 45; // 450 ms
        for (var i = 0; i < reference.Length - lag; i++)
        {
            local[i + lag] = reference[i];
        }

        var candidate = AudioAlignment.SearchOffsetVectors(
            reference, local, centerLagFrames: 0, searchFrames: 60, minOverlapFrames: 150);
        Assert.NotNull(candidate);
        Assert.InRange(candidate!.OffsetMs, 420, 480);
    }
}
