using System;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioEnvelopeTests
{
    [Fact]
    public void FromPcm_Silence_ProducesFloorDbAndZeroOnsets()
    {
        var samples = new short[AudioTestSignals.SampleRate * 2];
        var envelope = AudioEnvelope.FromPcm(samples, AudioTestSignals.SampleRate);

        Assert.NotNull(envelope);
        Assert.True(envelope!.FrameCount >= 190 && envelope.FrameCount <= 200);
        Assert.All(envelope.EnergyDb, db => Assert.Equal(AudioEnvelope.MinDb, db));
        Assert.All(envelope.OnsetStrength, onset => Assert.Equal(0.0, onset));
    }

    [Fact]
    public void FromPcm_Burst_ProducesRisingOnsetAtExpectedFrame()
    {
        var pcm = AudioTestSignals.SynthesizeBursts(0, 2000, new[] { 1000L }, burstMs: 100);
        var envelope = AudioEnvelope.FromPcm(pcm, AudioTestSignals.SampleRate);

        Assert.NotNull(envelope);
        var burstFrame = 1000 / AudioEnvelope.FrameIntervalMs;
        Assert.True(envelope!.EnergyDb[burstFrame + 2] > -20);
        var maxOnset = 0.0;
        for (var i = Math.Max(0, burstFrame - 3); i <= Math.Min(envelope.FrameCount - 1, burstFrame + 3); i++)
        {
            maxOnset = Math.Max(maxOnset, envelope.OnsetStrength[i]);
        }

        Assert.True(maxOnset > 0.2);
        Assert.Equal(0.0, envelope.OnsetStrength[0]);
    }

    [Fact]
    public void FromPcm_IsDeterministic_AndRoundRounded()
    {
        var pcm = AudioTestSignals.DeterministicWave(8000);
        var first = AudioEnvelope.FromPcm(pcm, AudioTestSignals.SampleRate);
        var second = AudioEnvelope.FromPcm(pcm, AudioTestSignals.SampleRate);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.FrameCount, second!.FrameCount);
        for (var i = 0; i < first.FrameCount; i++)
        {
            Assert.Equal(first.EnergyDb[i], second.EnergyDb[i]);
            Assert.Equal(first.OnsetStrength[i], second.OnsetStrength[i]);
            Assert.InRange(first.EnergyDb[i], AudioEnvelope.MinDb, AudioEnvelope.MaxDb);
            Assert.InRange(first.OnsetStrength[i], 0.0, 1.0);
        }
    }

    [Fact]
    public void FromPcm_TooShortOrInvalid_ReturnsNull()
    {
        Assert.Null(AudioEnvelope.FromPcm(Array.Empty<short>()));
        Assert.Null(AudioEnvelope.FromPcm(new short[10], AudioTestSignals.SampleRate));
        Assert.Null(AudioEnvelope.FromPcm(new short[500], 0));
    }

    [Fact]
    public void EnvelopeRate_IsHundredHertz()
    {
        Assert.Equal(100, AudioEnvelope.EnvelopeRateHz);
        Assert.Equal(10, AudioEnvelope.FrameIntervalMs);
        var pcm = AudioTestSignals.DeterministicWave(AudioTestSignals.SampleRate);
        var envelope = AudioEnvelope.FromPcm(pcm, AudioTestSignals.SampleRate);
        Assert.NotNull(envelope);
        // 1 s at 100 Hz with a 20 ms frame window: 99 frames.
        Assert.Equal(99, envelope!.FrameCount);
    }
}
