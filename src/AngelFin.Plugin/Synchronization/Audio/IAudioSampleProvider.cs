using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>
/// Wave 5: pure contract for cheap windowed mono PCM reads (no MediaBrowser
/// types). Implementations must decode only the requested window, cap the
/// duration per call, enforce a hard timeout and kill the decoder on
/// cancellation, and return null on any failure — never throw into playback
/// or request handling.
/// </summary>
public interface IAudioSampleProvider
{
    /// <summary>
    /// Reads mono 16-bit PCM starting at <paramref name="startMs"/> for at most
    /// <paramref name="durationMs"/> milliseconds. 8 kHz unless
    /// <paramref name="fine"/> is true (48 kHz). Returns null on failure/timeout
    /// or when no audio is present.
    /// </summary>
    Task<short[]?> ReadMonoAsync(
        string mediaPath,
        long startMs,
        int durationMs,
        bool fine,
        CancellationToken ct);
}

/// <summary>Convenience helpers over <see cref="IAudioSampleProvider"/>.</summary>
public static class AudioSampleProviderExtensions
{
    /// <summary>
    /// Reads one 8 kHz window and derives its <see cref="AudioEnvelope"/>;
    /// null on any failure (never throws except caller cancellation).
    /// </summary>
    public static async Task<AudioEnvelope?> GetEnvelopeAsync(
        this IAudioSampleProvider? provider,
        string mediaPath,
        long startMs,
        int durationMs,
        CancellationToken ct = default)
    {
        if (provider is null)
        {
            return null;
        }

        try
        {
            var pcm = await provider.ReadMonoAsync(mediaPath, startMs, durationMs, fine: false, ct)
                .ConfigureAwait(false);
            if (pcm is null || pcm.Length == 0)
            {
                return null;
            }

            return AudioEnvelope.FromPcm(pcm, AudioEnvelope.DefaultSampleRate);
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
}
