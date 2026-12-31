using System;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>
/// Wave 5: pure mono-PCM audio descriptor. Turns a short decoded sample window
/// into a 100 Hz energy/dB envelope (10 ms hop, 20 ms frame window) plus a
/// normalised spectral-flux-style onset strength (positive difference of
/// consecutive envelope frames). No FFT dependency, no media samples retained
/// beyond the caller's window; deterministic across runs.
/// </summary>
public sealed class AudioEnvelope
{
    /// <summary>Envelope frames per second (100 Hz).</summary>
    public const int EnvelopeRateHz = 100;
    public const int DefaultSampleRate = 8000;
    public const int FineSampleRate = 48000;

    /// <summary>Hop between envelope frames (10 ms at 100 Hz).</summary>
    public const int FrameIntervalMs = 10;

    /// <summary>Analysis frame window (20 ms) within each hop.</summary>
    public const int FrameWindowMs = 20;

    public const double MinDb = -80.0;
    public const double MaxDb = 0.0;

    /// <summary>dB rise that maps to a full-scale onset strength of 1.0.</summary>
    public const double OnsetFullScaleDb = 24.0;

    private AudioEnvelope(double[] energyDb, double[] onsetStrength, int sampleRate)
    {
        EnergyDb = energyDb;
        OnsetStrength = onsetStrength;
        SampleRate = sampleRate;
    }

    /// <summary>Per-frame energy in dBFS (clamped [-80, 0], 3-decimal rounding).</summary>
    public double[] EnergyDb { get; }

    /// <summary>Per-frame onset strength in [0, 1] (first frame 0).</summary>
    public double[] OnsetStrength { get; }

    public int FrameCount => EnergyDb.Length;

    public int SampleRate { get; }

    /// <summary>
    /// Builds an envelope from mono 16-bit PCM at <paramref name="sampleRate"/>.
    /// Returns null when the window is shorter than one analysis frame.
    /// </summary>
    public static AudioEnvelope? FromPcm(ReadOnlySpan<short> pcm, int sampleRate = 8000)
    {
        if (sampleRate <= 0 || pcm.Length == 0)
        {
            return null;
        }

        var frameWindow = Math.Max(1, sampleRate * FrameWindowMs / 1000);
        var hop = Math.Max(1, sampleRate * FrameIntervalMs / 1000);
        if (pcm.Length < frameWindow)
        {
            return null;
        }

        var frameCount = (pcm.Length - frameWindow) / hop + 1;
        if (frameCount <= 0)
        {
            return null;
        }

        var energyDb = new double[frameCount];
        var onset = new double[frameCount];

        for (var frame = 0; frame < frameCount; frame++)
        {
            var start = frame * hop;
            double sumSquares = 0;
            for (var i = 0; i < frameWindow; i++)
            {
                double sample = pcm[start + i] / 32768.0;
                sumSquares += sample * sample;
            }

            var rms = Math.Sqrt(sumSquares / frameWindow);
            var db = 20.0 * Math.Log10(Math.Max(rms, 1e-5));
            db = Math.Clamp(db, MinDb, MaxDb);
            energyDb[frame] = Math.Round(db, 3);

            if (frame > 0)
            {
                var delta = energyDb[frame] - energyDb[frame - 1];
                onset[frame] = Math.Round(Math.Clamp(delta / OnsetFullScaleDb, 0.0, 1.0), 3);
            }
        }

        return new AudioEnvelope(energyDb, onset, sampleRate);
    }
}
