using System.Collections.Generic;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioFingerprintValidatorTests
{
    private const long RuntimeMs = 1_000_000;

    private static SynchronizationFingerprintWindow AudioWindow(int index) => new()
    {
        ReferenceTimeMs = 100_000 + index * 100_000,
        CueDeltasMs = null!,
        CueDurationsMs = null!,
        OnsetMs = new List<int> { 0, 1000, 5000, 9000 },
        WindowEnergyDb = new List<sbyte> { -30, -20, -40, -25 }
    };

    private static FilterSynchronizationFingerprint AudioFingerprint(int windowCount = 4)
    {
        var windows = new List<SynchronizationFingerprintWindow>();
        for (var i = 0; i < windowCount; i++)
        {
            windows.Add(AudioWindow(i));
        }

        return new FilterSynchronizationFingerprint
        {
            Version = 1,
            Method = SynchronizationFingerprintValidator.MethodAudioLandmarks,
            SourceRuntimeMs = RuntimeMs,
            Windows = windows
        };
    }

    [Fact]
    public void Validate_ValidAudioLandmarks_Accepted()
    {
        var fp = AudioFingerprint();
        var result = SynchronizationFingerprintValidator.Validate(fp, RuntimeMs);
        Assert.True(result.Ok, result.Reason);
        Assert.True(SynchronizationFingerprintValidator.Validate(fp, (long)(RuntimeMs * 1.005)).Ok);
    }

    [Fact]
    public void Validate_InvalidAudioCases_Rejected()
    {
        var badVersion = AudioFingerprint();
        badVersion.Version = 2;
        Assert.False(SynchronizationFingerprintValidator.Validate(badVersion, RuntimeMs).Ok);

        var badMethod = AudioFingerprint();
        badMethod.Method = "audio-timing";
        Assert.False(SynchronizationFingerprintValidator.Validate(badMethod, RuntimeMs).Ok);

        var tooFew = AudioFingerprint(3);
        Assert.False(SynchronizationFingerprintValidator.Validate(tooFew, RuntimeMs).Ok);

        var tooMany = AudioFingerprint(33);
        Assert.False(SynchronizationFingerprintValidator.Validate(tooMany, RuntimeMs).Ok);

        var emptyOnsets = AudioFingerprint();
        emptyOnsets.Windows[0].OnsetMs = new List<int>();
        Assert.False(SynchronizationFingerprintValidator.Validate(emptyOnsets, RuntimeMs).Ok);

        var tooManyOnsets = AudioFingerprint();
        var onsets = new List<int>();
        for (var i = 0; i < 65; i++)
        {
            onsets.Add(i * 10);
        }

        tooManyOnsets.Windows[0].OnsetMs = onsets;
        Assert.False(SynchronizationFingerprintValidator.Validate(tooManyOnsets, RuntimeMs).Ok);

        var notQuantised = AudioFingerprint();
        notQuantised.Windows[0].OnsetMs = new List<int> { 0, 1005 };
        Assert.False(SynchronizationFingerprintValidator.Validate(notQuantised, RuntimeMs).Ok);

        var unsorted = AudioFingerprint();
        unsorted.Windows[0].OnsetMs = new List<int> { 0, 5000, 1000 };
        Assert.False(SynchronizationFingerprintValidator.Validate(unsorted, RuntimeMs).Ok);

        var negative = AudioFingerprint();
        negative.Windows[0].OnsetMs = new List<int> { -10, 1000 };
        Assert.False(SynchronizationFingerprintValidator.Validate(negative, RuntimeMs).Ok);

        var tooLargeOnset = AudioFingerprint();
        tooLargeOnset.Windows[0].OnsetMs = new List<int> { 30_010 };
        Assert.False(SynchronizationFingerprintValidator.Validate(tooLargeOnset, RuntimeMs).Ok);

        var tooMuchEnergy = AudioFingerprint();
        var energy = new List<sbyte>();
        for (var i = 0; i < 101; i++)
        {
            energy.Add(-20);
        }

        tooMuchEnergy.Windows[0].WindowEnergyDb = energy;
        Assert.False(SynchronizationFingerprintValidator.Validate(tooMuchEnergy, RuntimeMs).Ok);

        var unsortedWindows = AudioFingerprint();
        unsortedWindows.Windows[1].ReferenceTimeMs = unsortedWindows.Windows[0].ReferenceTimeMs;
        Assert.False(SynchronizationFingerprintValidator.Validate(unsortedWindows, RuntimeMs).Ok);

        var runtimeMismatch = ReportRuntimeMismatch();
        Assert.False(SynchronizationFingerprintValidator.Validate(runtimeMismatch, RuntimeMs).Ok);

        var oversized = Oversized();
        Assert.False(SynchronizationFingerprintValidator.Validate(oversized, RuntimeMs).Ok);
    }

    private static FilterSynchronizationFingerprint ReportRuntimeMismatch()
    {
        var fp = AudioFingerprint();
        fp.SourceRuntimeMs = RuntimeMs + 20_000; // > 1%
        return fp;
    }

    private static FilterSynchronizationFingerprint Oversized()
    {
        var fp = AudioFingerprint(32);
        var onsets = new List<int>();
        for (var i = 0; i < 64; i++)
        {
            onsets.Add(i * 100);
        }

        var energy = new List<sbyte>();
        for (var i = 0; i < 100; i++)
        {
            energy.Add(-100);
        }

        foreach (var window in fp.Windows)
        {
            window.OnsetMs = onsets;
            window.WindowEnergyDb = energy;
        }

        return fp;
    }

    [Fact]
    public void Validate_SubtitleTiming_Unchanged_AndUnknownMethodRejected()
    {
        var subtitle = FingerprintTestFixtures.MatchingFingerprint();
        Assert.True(SynchronizationFingerprintValidator.Validate(subtitle, FingerprintTestFixtures.RuntimeMs).Ok);
        Assert.True(FingerprintTestFixtures.MatchingFingerprint().Method == "subtitle-timing");
        Assert.False(SynchronizationFingerprintValidator.Validate(null, RuntimeMs).Ok);
    }

    [Fact]
    public void JsonRoundTrip_AudioFingerprint_PreservesVariant_WithoutCueArrays()
    {
        var doc = SyntheticFilterAndSubs.Filter(new List<FilterEntry>(), "flt_audio_fp");
        doc.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = RuntimeMs };
        doc.Meta = new FilterMeta { Synchronization = AudioFingerprint() };

        var json = JsonSerializer.Serialize(doc);
        Assert.Contains("\"method\":\"audio-landmarks\"", json);
        Assert.Contains("\"onsetMs\":[0,1000,5000,9000]", json);
        Assert.Contains("\"windowEnergyDb\":[-30,-20,-40,-25]", json);
        Assert.DoesNotContain("\"cueDeltasMs\"", json);
        Assert.DoesNotContain("\"cueDurationsMs\"", json);

        var roundTripped = JsonSerializer.Deserialize<FilterDocument>(json)!;
        var fp = roundTripped.Meta!.Synchronization!;
        Assert.Equal(1, fp.Version);
        Assert.Equal("audio-landmarks", fp.Method);
        Assert.Equal(4, fp.Windows.Count);
        Assert.Equal(new List<int> { 0, 1000, 5000, 9000 }, fp.Windows[0].OnsetMs);
        Assert.Equal(new List<sbyte> { -30, -20, -40, -25 }, fp.Windows[0].WindowEnergyDb);
        Assert.True(SynchronizationFingerprintValidator.Validate(fp, RuntimeMs).Ok);
    }
}
