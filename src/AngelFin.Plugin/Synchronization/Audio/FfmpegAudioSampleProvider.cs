using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>
/// Wave 5 Jellyfin adapter for short windowed FFmpeg audio reads.
///
/// Locates the server FFmpeg executable (Jellyfin's <c>IMediaEncoder.EncoderPath</c>
/// via the injected provider), falls back to the configurable
/// <c>ffmpegPath</c> setting, and returns null with a warning when neither
/// resolves — never crashes. Runs FFmpeg directly (no shell, argument list),
/// decodes ONLY the requested window (<c>-ss</c>, <c>-t</c>, <c>-ac 1</c>,
/// <c>-ar 8000|48000</c>, <c>-vn</c>, <c>-f s16le pipe:1</c>), enforces a hard
/// per-window timeout, caps the decoded audio at 30 s per call, kills the
/// process on cancellation/timeout, and captures only a bounded stderr tail
/// for diagnostics (no audio samples are logged or persisted).
/// </summary>
public sealed class FfmpegAudioSampleProvider : IAudioSampleProvider
{
    /// <summary>Maximum audio duration decoded per call (30 s).</summary>
    public const int MaxDurationSeconds = 30;

    private const int StderrTailChars = 2048;
    private const int StdoutOverheadBytes = 4096;

    private readonly Func<string?>? _encoderPathProvider;
    private readonly Func<string?>? _configuredPathProvider;
    private readonly Action<string>? _warn;
    private readonly TimeSpan _windowTimeout;
    private bool _warnedNoFfmpeg;
    private bool _warnedMissingPath;

    public FfmpegAudioSampleProvider(
        Func<string?>? encoderPathProvider = null,
        Func<string?>? configuredPathProvider = null,
        Action<string>? warn = null,
        TimeSpan? windowTimeout = null)
    {
        _encoderPathProvider = encoderPathProvider;
        _configuredPathProvider = configuredPathProvider;
        _warn = warn;
        _windowTimeout = windowTimeout is TimeSpan timeout && timeout > TimeSpan.Zero
            ? timeout
            : TimeSpan.FromSeconds(10);
    }

    /// <summary>Builds the FFmpeg argument list for one window (deterministic, no shell).</summary>
    public static IReadOnlyList<string> BuildArguments(
        string mediaPath,
        long startMs,
        int durationMs,
        int sampleRate)
    {
        var startSeconds = (Math.Max(0, startMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var durationSeconds = (Math.Max(1, durationMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        return new[]
        {
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-ss", startSeconds,
            "-i", mediaPath ?? string.Empty,
            "-t", durationSeconds,
            "-map", "0:a:0?",
            "-vn",
            "-sn",
            "-dn",
            "-ac", "1",
            "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le",
            "pipe:1"
        };
    }

    public async Task<short[]?> ReadMonoAsync(
        string mediaPath,
        long startMs,
        int durationMs,
        bool fine,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(mediaPath) || startMs < 0 || durationMs <= 0)
            {
                return null;
            }

            var ffmpeg = ResolveFfmpegPath();
            if (ffmpeg is null)
            {
                return null;
            }

            var cappedMs = Math.Min(durationMs, MaxDurationSeconds * 1000);
            var sampleRate = fine ? AudioEnvelope.FineSampleRate : AudioEnvelope.DefaultSampleRate;
            var expectedBytes = (int)((long)sampleRate * cappedMs / 1000 * 2);
            var maxBytes = expectedBytes + StdoutOverheadBytes;

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in BuildArguments(mediaPath, startMs, cappedMs, sampleRate))
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    Warn("ffmpeg failed to start");
                    return null;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                           or IOException)
            {
                Warn($"ffmpeg start failed ({ex.GetType().Name})");
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_windowTimeout);
            var token = timeoutCts.Token;

            var stdoutTask = ReadBoundedBytesAsync(process.StandardOutput.BaseStream, maxBytes, token);
            var stderrTask = ReadStderrTailAsync(process.StandardError, token);
            var exitTask = process.WaitForExitAsync(token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                await IgnoreAsync(stdoutTask).ConfigureAwait(false);
                await IgnoreAsync(stderrTask).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                Warn($"ffmpeg window timed out after {_windowTimeout.TotalSeconds:0.#} s");
                return null;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException
                                           or ObjectDisposedException or System.ComponentModel.Win32Exception)
            {
                TryKill(process);
                Warn($"ffmpeg window failed ({ex.GetType().Name})");
                return null;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                var tail = Truncate(stderr, 400);
                Warn($"ffmpeg exited {process.ExitCode}{(string.IsNullOrWhiteSpace(tail) ? string.Empty : ": " + tail)}");
                return null;
            }

            if (stdout is null || stdout.Length < 2)
            {
                return null;
            }

            var sampleCount = stdout.Length / 2;
            var samples = new short[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(stdout.AsSpan(i * 2, 2));
            }

            return samples;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Warn($"ffmpeg audio read failed ({ex.GetType().Name})");
            return null;
        }
    }

    private string? ResolveFfmpegPath()
    {
        string? encoderPath = null;
        try
        {
            encoderPath = _encoderPathProvider?.Invoke();
        }
        catch
        {
            encoderPath = null;
        }

        if (IsUsableExecutable(encoderPath))
        {
            return encoderPath!.Trim();
        }

        string? configured = null;
        try
        {
            configured = _configuredPathProvider?.Invoke();
        }
        catch
        {
            configured = null;
        }

        if (IsUsableExecutable(configured))
        {
            return configured!.Trim();
        }

        if (!string.IsNullOrWhiteSpace(configured) && !_warnedMissingPath)
        {
            _warnedMissingPath = true;
            Warn("configured ffmpegPath does not exist; audio analysis unavailable");
        }

        if (!_warnedNoFfmpeg)
        {
            _warnedNoFfmpeg = true;
            Warn("no ffmpeg executable resolved (server media encoder or ffmpegPath); audio analysis skipped");
        }

        return null;
    }

    private static bool IsUsableExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (File.Exists(trimmed))
        {
            return true;
        }

        // Allow a bare executable name resolved via PATH.
        return !trimmed.Contains('/') && !trimmed.Contains('\\') && !Path.IsPathRooted(trimmed);
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var output = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (output.Length + read > Math.Max(1, maxBytes))
            {
                return null;
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static async Task<string> ReadStderrTailAsync(StreamReader reader, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            builder.Append(buffer, 0, read);
            if (builder.Length > StderrTailChars * 2)
            {
                var tail = builder.ToString(builder.Length - StderrTailChars, StderrTailChars);
                builder.Clear();
                builder.Append(tail);
            }
        }

        return builder.Length > StderrTailChars
            ? builder.ToString(builder.Length - StderrTailChars, StderrTailChars)
            : builder.ToString();
    }

    private static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort drain after kill/timeout.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort kill.
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed.Substring(0, maxLength);
    }

    private void Warn(string message)
    {
        try
        {
            _warn?.Invoke("synchronization audio: " + message);
        }
        catch
        {
            // Logging must never break analysis.
        }
    }
}
