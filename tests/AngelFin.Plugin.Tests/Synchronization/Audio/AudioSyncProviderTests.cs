using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioSyncProviderTests
{
    private const long RuntimeMs = 1_000_000;
    private static readonly int[] Onsets = { 0, 2000, 5000, 9000, 14000 };
    private static readonly long[] ReferenceTimes = { 100_000, 200_000, 300_000, 400_000 };

    private sealed class FakeAudioProvider : IAudioSampleProvider
    {
        private readonly Func<long, int, bool, short[]?> _factory;
        private int _calls;

        public FakeAudioProvider(Func<long, int, bool, short[]?> factory) => _factory = factory;

        public int Calls => _calls;
        public long LastStartMs { get; private set; }
        public int LastDurationMs { get; private set; }
        public bool LastFine { get; private set; }

        public Task<short[]?> ReadMonoAsync(
            string mediaPath, long startMs, int durationMs, bool fine, CancellationToken ct)
        {
            _calls++;
            LastStartMs = startMs;
            LastDurationMs = durationMs;
            LastFine = fine;
            return Task.FromResult(_factory(startMs, durationMs, fine));
        }
    }

    private static FilterSynchronizationFingerprint Fingerprint()
    {
        var windows = new List<SynchronizationFingerprintWindow>();
        foreach (var referenceTime in ReferenceTimes)
        {
            windows.Add(new SynchronizationFingerprintWindow
            {
                ReferenceTimeMs = referenceTime,
                CueDeltasMs = null!,
                CueDurationsMs = null!,
                OnsetMs = new List<int>(Onsets),
                WindowEnergyDb = new List<sbyte> { -30, -20, -25 }
            });
        }

        return new FilterSynchronizationFingerprint
        {
            Version = 1,
            Method = SynchronizationFingerprintValidator.MethodAudioLandmarks,
            SourceRuntimeMs = RuntimeMs,
            Windows = windows
        };
    }

    private static List<long> BurstTimes(long offsetMs)
    {
        var list = new List<long>();
        foreach (var referenceTime in ReferenceTimes)
        {
            foreach (var onset in Onsets)
            {
                list.Add(referenceTime + onset + offsetMs);
            }
        }

        return list;
    }

    private static SynchronizationSettings AudioSettings(bool enabled = true) => new SynchronizationSettings
    {
        EnableAudioAnalysis = enabled,
        AudioWindowCount = 4,
        AudioWindowSeconds = 20,
        AudioMinConfidence = 0.5,
        MaxAutomaticOffsetMs = 30_000,
        AudioValidationToleranceMs = 250
    }.Clamp();

    [Fact]
    public async Task TryAlign_Disabled_ShortCircuitsWithoutReading()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeBursts(start, duration, BurstTimes(1200)));
        var sync = new AudioSyncProvider(provider);

        var result = await sync.TryAlignToReferenceAudio("fake.mkv", Fingerprint(), AudioSettings(enabled: false));

        Assert.Null(result);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task TryAlign_PositiveOffset_RecoveredAboveThreshold()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeBursts(start, duration, BurstTimes(1200)));
        var sync = new AudioSyncProvider(provider);

        var result = await sync.TryAlignToReferenceAudio("fake.mkv", Fingerprint(), AudioSettings());

        Assert.NotNull(result);
        Assert.InRange(result!.OffsetMs, 1100, 1300);
        Assert.True(result.Confidence >= 0.5);
        Assert.True(result.WindowsUsed >= 2);
        Assert.Equal(4, result.WindowsEvaluated);
        Assert.True(result.PeakCorrelation > 0.5);
    }

    [Fact]
    public async Task TryAlign_NegativeOffset_Recovered()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeBursts(start, duration, BurstTimes(-2500)));
        var sync = new AudioSyncProvider(provider);

        var result = await sync.TryAlignToReferenceAudio("fake.mkv", Fingerprint(), AudioSettings());

        Assert.NotNull(result);
        Assert.InRange(result!.OffsetMs, -2650, -2350);
        Assert.True(result.Confidence >= 0.5);
    }

    [Fact]
    public async Task TryAlign_UnrelatedAudio_ReturnsNullNotAGuess()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeBursts(start, duration, new[] { start + 1500L, start + 4200L, start + 9300L }));
        var sync = new AudioSyncProvider(provider);

        var result = await sync.TryAlignToReferenceAudio("fake.mkv", Fingerprint(), AudioSettings());

        Assert.Null(result);
    }

    [Fact]
    public async Task TryAlign_RequiresAudioFingerprintMethod_AndEnabledSetting()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeBursts(start, duration, BurstTimes(1200)));
        var sync = new AudioSyncProvider(provider);
        var subtitleFp = FingerprintTestFixtures.MatchingFingerprint();

        Assert.Null(await sync.TryAlignToReferenceAudio("fake.mkv", subtitleFp, AudioSettings()));
        Assert.Null(await sync.TryAlignToReferenceAudio("fake.mkv", null, AudioSettings()));
        Assert.Null(await sync.TryAlignToReferenceAudio("", Fingerprint(), AudioSettings()));
        Assert.Equal(0, provider.Calls);
    }

    private static List<SubtitleCue> SlotCues(long runtimeMs)
    {
        var cues = new List<SubtitleCue>();
        var index = 0;
        for (long slot = 0; slot * 100 < runtimeMs; slot++)
        {
            if (!AudioTestSignals.SlotOn(slot * 100))
            {
                continue;
            }

            var start = slot * 100;
            cues.Add(new SubtitleCue(index++, start, start + 100, "x"));
        }

        return cues;
    }

    [Fact]
    public async Task Validate_AlignedAudio_IsConsistent()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeSlotPcm(start, duration, delayMs: 0));
        var sync = new AudioSyncProvider(provider);
        var cues = SlotCues(300_000);

        var validation = await sync.TryValidateSubtitleAlignment(
            "fake.mkv", cues, 300_000, AudioSettings());

        Assert.Equal(AudioValidationOutcome.Consistent, validation.Outcome);
        Assert.True(validation.WindowsUsed > 0);
        Assert.True(validation.WindowsConsistent > 0);
        Assert.Equal(0, validation.WindowsConflicting);
    }

    [Fact]
    public async Task Validate_ShiftedAudio_IsConflictingWithPeakOffset()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeSlotPcm(start, duration, delayMs: 2500));
        var sync = new AudioSyncProvider(provider);
        var cues = SlotCues(300_000);

        var validation = await sync.TryValidateSubtitleAlignment(
            "fake.mkv", cues, 300_000, AudioSettings());

        Assert.Equal(AudioValidationOutcome.Conflicting, validation.Outcome);
        Assert.NotNull(validation.AudioPeakOffsetMs);
        Assert.InRange(validation.AudioPeakOffsetMs!.Value, 2300, 2700);
        Assert.True(validation.WindowsConflicting > 0);
    }

    [Fact]
    public async Task Validate_SilenceOrNoCues_IsUnknown()
    {
        var silent = new FakeAudioProvider((start, duration, _) => AudioTestSignals.Silence(duration));
        var sync = new AudioSyncProvider(silent);
        var cues = SlotCues(300_000);

        var unknown = await sync.TryValidateSubtitleAlignment("fake.mkv", cues, 300_000, AudioSettings());
        Assert.Equal(AudioValidationOutcome.Unknown, unknown.Outcome);

        var empty = await sync.TryValidateSubtitleAlignment(
            "fake.mkv", Array.Empty<SubtitleCue>(), 300_000, AudioSettings());
        Assert.Equal(AudioValidationOutcome.Unknown, empty.Outcome);

        var zeroRuntime = await sync.TryValidateSubtitleAlignment("fake.mkv", cues, 0, AudioSettings());
        Assert.Equal(AudioValidationOutcome.Unknown, zeroRuntime.Outcome);
    }

    [Fact]
    public async Task Validate_Disabled_ReturnsUnknownWithoutReading()
    {
        var provider = new FakeAudioProvider((start, duration, _) =>
            AudioTestSignals.SynthesizeSlotPcm(start, duration, delayMs: 2500));
        var sync = new AudioSyncProvider(provider);
        var cues = SlotCues(300_000);

        var validation = await sync.TryValidateSubtitleAlignment(
            "fake.mkv", cues, 300_000, AudioSettings(enabled: false));

        Assert.Equal(AudioValidationOutcome.Unknown, validation.Outcome);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task Provider_NeverThrows_OnThrowingSampleProvider()
    {
        var provider = new FakeAudioProvider((_, _, _) => throw new InvalidOperationException("boom"));
        var sync = new AudioSyncProvider(provider);

        var aligned = await sync.TryAlignToReferenceAudio("fake.mkv", Fingerprint(), AudioSettings());
        Assert.Null(aligned);
        var validation = await sync.TryValidateSubtitleAlignment(
            "fake.mkv", SlotCues(300_000), 300_000, AudioSettings());
        Assert.Equal(AudioValidationOutcome.Unknown, validation.Outcome);
    }
}
