using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioFingerprintGeneratorTests
{
    private const long RuntimeMs = 1_000_000;

    private sealed class FakeAudioProvider : IAudioSampleProvider
    {
        private readonly Func<long, int, short[]?> _factory;
        private int _calls;

        public FakeAudioProvider(Func<long, int, short[]?> factory) => _factory = factory;

        public int Calls => _calls;

        public Task<short[]?> ReadMonoAsync(
            string mediaPath, long startMs, int durationMs, bool fine, CancellationToken ct)
        {
            _calls++;
            return Task.FromResult(_factory(startMs, durationMs));
        }
    }

    private static List<(long ReferenceTimeMs, AudioEnvelope Envelope)> BurstWindows(int count = 4)
    {
        var list = new List<(long, AudioEnvelope)>();
        for (var i = 0; i < count; i++)
        {
            var pcm = AudioTestSignals.SynthesizeBursts(
                0, 5000, new[] { 500L, 1500L, 2500L, 3500L, 4500L }, burstMs: 80);
            var envelope = AudioEnvelope.FromPcm(pcm, AudioTestSignals.SampleRate);
            Assert.NotNull(envelope);
            list.Add((50_000 + i * 100_000, envelope!));
        }

        return list;
    }

    [Fact]
    public void Generate_ValidWindows_ProducesValidatedAudioLandmarks()
    {
        var windows = BurstWindows();
        var fp = AudioFingerprintGenerator.Generate(windows, RuntimeMs);

        Assert.NotNull(fp);
        Assert.Equal(1, fp!.Version);
        Assert.Equal("audio-landmarks", fp.Method);
        Assert.Equal(RuntimeMs, fp.SourceRuntimeMs);
        Assert.Equal(4, fp.Windows.Count);
        Assert.True(SynchronizationFingerprintValidator.Validate(fp, RuntimeMs).Ok);
        foreach (var window in fp.Windows)
        {
            Assert.NotNull(window.OnsetMs);
            Assert.InRange(window.OnsetMs!.Count, 1, 64);
            Assert.All(window.OnsetMs, onset => Assert.Equal(0, onset % 10));
            for (var i = 1; i < window.OnsetMs.Count; i++)
            {
                Assert.True(window.OnsetMs[i] > window.OnsetMs[i - 1]);
            }

            Assert.NotNull(window.WindowEnergyDb);
            Assert.InRange(window.WindowEnergyDb!.Count, 1, 100);
            Assert.Null(window.CueDeltasMs);
            Assert.Null(window.CueDurationsMs);
        }
    }

    [Fact]
    public void Generate_IsDeterministic_AndJsonRoundTrips()
    {
        var first = AudioFingerprintGenerator.Generate(BurstWindows(), RuntimeMs);
        var second = AudioFingerprintGenerator.Generate(BurstWindows(), RuntimeMs);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));

        var doc = SyntheticFilterAndSubs.Filter(new List<FilterEntry>(), "flt_audio_gen");
        doc.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = RuntimeMs };
        doc.Meta = new FilterMeta { Synchronization = first };
        var json = JsonSerializer.Serialize(doc);
        var roundTripped = JsonSerializer.Deserialize<FilterDocument>(json)!;
        Assert.Equal(
            JsonSerializer.Serialize(first!.Windows[0].OnsetMs),
            JsonSerializer.Serialize(roundTripped.Meta!.Synchronization!.Windows[0].OnsetMs));
        Assert.True(SynchronizationFingerprintValidator.Validate(roundTripped.Meta!.Synchronization, RuntimeMs).Ok);
    }

    [Fact]
    public void Generate_SilentOrSparseWindows_ReturnsNull()
    {
        var silentEnvelope = AudioEnvelope.FromPcm(AudioTestSignals.Silence(5000), AudioTestSignals.SampleRate)!;
        var silent = new List<(long, AudioEnvelope)>
        {
            (100_000, silentEnvelope),
            (200_000, silentEnvelope),
            (300_000, silentEnvelope),
            (400_000, silentEnvelope)
        };
        Assert.Null(AudioFingerprintGenerator.Generate(silent, RuntimeMs));

        var tooFew = BurstWindows(3);
        Assert.Null(AudioFingerprintGenerator.Generate(tooFew, RuntimeMs));

        Assert.Null(AudioFingerprintGenerator.Generate(null, RuntimeMs));
        Assert.Null(AudioFingerprintGenerator.Generate(BurstWindows(), 0));
    }

    [Fact]
    public async Task GenerateAsync_Disabled_DoesNotReadAudio()
    {
        var provider = new FakeAudioProvider((_, duration) =>
            AudioTestSignals.SynthesizeBursts(0, duration, new[] { 500L, 1500L, 2500L, 3500L }, burstMs: 80));
        var settings = new SynchronizationSettings { EnableAudioAnalysis = false }.Clamp();

        var fp = await AudioFingerprintGenerator.GenerateAsync("fake.mkv", RuntimeMs, provider, settings);

        Assert.Null(fp);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task GenerateAsync_Enabled_ReadsWindowsAndBuildsFingerprint()
    {
        var provider = new FakeAudioProvider((_, duration) =>
            AudioTestSignals.SynthesizeBursts(0, duration, new[] { 500L, 1500L, 2500L, 3500L }, burstMs: 80));
        var settings = new SynchronizationSettings
        {
            EnableAudioAnalysis = true,
            AudioWindowCount = 4,
            AudioWindowSeconds = 5
        }.Clamp();

        var fp = await AudioFingerprintGenerator.GenerateAsync("fake.mkv", RuntimeMs, provider, settings);

        Assert.NotNull(fp);
        Assert.Equal("audio-landmarks", fp!.Method);
        Assert.Equal(4, provider.Calls);
        Assert.True(SynchronizationFingerprintValidator.Validate(fp, RuntimeMs).Ok);
    }

    [Fact]
    public async Task GenerateAsync_NullProviderOrBlankPath_ReturnsNull()
    {
        var settings = new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp();
        Assert.Null(await AudioFingerprintGenerator.GenerateAsync("fake.mkv", RuntimeMs, null, settings));
        var provider = new FakeAudioProvider((_, _) => null);
        Assert.Null(await AudioFingerprintGenerator.GenerateAsync("", RuntimeMs, provider, settings));
        Assert.Null(await AudioFingerprintGenerator.GenerateAsync("fake.mkv", RuntimeMs, provider, settings));
    }
}
