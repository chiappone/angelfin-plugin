using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class FfmpegAudioSampleProviderTests : IDisposable
{
    private readonly string _dir;

    public FfmpegAudioSampleProviderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-audio-provider-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string WriteScript(string name, string body)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    [Fact]
    public void BuildArguments_ContainsShortWindowDecodeFlags()
    {
        var args = FfmpegAudioSampleProvider.BuildArguments("/media/movie.mkv", 1234, 5000, 8000);
        var joined = string.Join(" ", args);

        Assert.Contains("-ss 1.234", joined);
        Assert.Contains("-t 5", joined);
        Assert.Contains("-i /media/movie.mkv", joined);
        Assert.Contains("-ac 1", joined);
        Assert.Contains("-ar 8000", joined);
        Assert.Contains("-vn", joined);
        Assert.Contains("-f s16le", joined);
        Assert.EndsWith("pipe:1", joined);
        Assert.DoesNotContain("; ", joined);
        Assert.DoesNotContain("&&", joined);

        var fine = FfmpegAudioSampleProvider.BuildArguments("/media/movie.mkv", 0, 1000, 48000);
        Assert.Contains("-ar 48000", string.Join(" ", fine));
    }

    [Fact]
    public async Task NoFfmpegResolved_ReturnsNullWithSingleWarning()
    {
        var warnings = new List<string>();
        var provider = new FfmpegAudioSampleProvider(
            encoderPathProvider: () => null,
            configuredPathProvider: () => null,
            warn: warnings.Add);

        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None));
        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None));

        Assert.Single(warnings);
        Assert.Contains("ffmpeg", warnings[0]);
    }

    [Fact]
    public async Task MissingConfiguredPath_ReturnsNullWithWarning()
    {
        var warnings = new List<string>();
        var provider = new FfmpegAudioSampleProvider(
            encoderPathProvider: () => null,
            configuredPathProvider: () => Path.Combine(_dir, "does-not-exist-ffmpeg"),
            warn: warnings.Add);

        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None));

        Assert.Contains(warnings, warning => warning.Contains("ffmpegPath does not exist", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidInputs_ReturnNull_AndCancellationThrows()
    {
        var provider = new FfmpegAudioSampleProvider(configuredPathProvider: () => "/bin/true");
        Assert.Null(await provider.ReadMonoAsync("", 0, 1000, false, CancellationToken.None));
        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", -1, 1000, false, CancellationToken.None));
        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", 0, 0, false, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, false, cts.Token));
    }

    [Fact]
    public async Task ReadsPcmFromProcess_AndConvertsLittleEndianSamples()
    {
        var script = WriteScript("ffmpeg-ok", "printf '\\000\\100\\000\\300'");
        var provider = new FfmpegAudioSampleProvider(
            encoderPathProvider: () => script,
            configuredPathProvider: () => null);

        var samples = await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None);

        Assert.NotNull(samples);
        Assert.Equal(new short[] { 16384, -16384 }, samples);
    }

    [Fact]
    public async Task NonZeroExit_ReturnsNullWithBoundedDiagnostic()
    {
        var script = WriteScript("ffmpeg-fail", "echo 'simulated decode error' >&2\nexit 3");
        var warnings = new List<string>();
        var provider = new FfmpegAudioSampleProvider(
            encoderPathProvider: () => script,
            configuredPathProvider: () => null,
            warn: warnings.Add);

        Assert.Null(await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None));
        Assert.Contains(warnings, warning => warning.Contains("ffmpeg exited 3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timeout_KillsProcessAndReturnsNull()
    {
        var script = WriteScript("ffmpeg-slow", "sleep 5");
        var warnings = new List<string>();
        var provider = new FfmpegAudioSampleProvider(
            encoderPathProvider: () => script,
            configuredPathProvider: () => null,
            warn: warnings.Add,
            windowTimeout: TimeSpan.FromMilliseconds(150));

        var started = DateTime.UtcNow;
        var result = await provider.ReadMonoAsync("/media/movie.mkv", 0, 1000, fine: false, CancellationToken.None);
        var elapsed = DateTime.UtcNow - started;

        Assert.Null(result);
        Assert.True(elapsed < TimeSpan.FromSeconds(3));
        Assert.Contains(warnings, warning => warning.Contains("timed out", StringComparison.Ordinal));
    }
}
