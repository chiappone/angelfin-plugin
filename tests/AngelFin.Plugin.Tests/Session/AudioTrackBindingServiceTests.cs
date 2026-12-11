using System;
using AngelFin.Plugin.Session;

namespace AngelFin.Plugin.Tests.Session;

/// <summary>PLG-023: audio-track language binding decision rules (§3.3).</summary>
public class AudioTrackBindingServiceTests
{
    private readonly AudioTrackBindingService _service = new();

    private static SessionSnapshot Snapshot(int? audioStreamIndex, string[] languages) => new()
    {
        EventType = SessionEventType.PlaybackProgress,
        SessionId = "sess-1",
        ItemId = Guid.NewGuid(),
        AudioStreamIndex = audioStreamIndex,
        AudioLanguages = languages,
        ObservedAtUtc = DateTimeOffset.UtcNow
    };

    [Fact]
    public void MatchingLanguage_ReturnsOk()
    {
        var decision = _service.Evaluate(Snapshot(1, new[] { "eng", "jpn" }), "jpn");

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
        Assert.Equal("jpn", decision.ActiveLanguage);
        Assert.Null(decision.Reason);
    }

    [Fact]
    public void MatchingLanguage_IsCaseInsensitive()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "JPN" }), "jpn");

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
    }

    [Fact]
    public void DifferentLanguage_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "eng", "jpn" }), "jpn");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
        Assert.Equal("eng", decision.ActiveLanguage);
        Assert.NotNull(decision.Reason);
    }

    [Fact]
    public void UnknownTrackIndex_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(null, new[] { "jpn" }), "jpn");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
        Assert.Null(decision.ActiveLanguage);
    }

    [Fact]
    public void EmptyStreamLanguages_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(0, Array.Empty<string>()), "jpn");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }

    [Fact]
    public void OutOfRangeTrackIndex_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(5, new[] { "jpn" }), "jpn");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }

    [Fact]
    public void NoDeclaredFilterLanguage_KnownActiveTrack_ReturnsOk()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "ger" }), null);

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
    }

    [Fact]
    public void Iso639_1FilterLanguage_Matches_639_2TrackLanguage()
    {
        // Deploy route emits 'en'; Jellyfin reports the track as 'eng'.
        var decision = _service.Evaluate(Snapshot(0, new[] { "eng", "jpn" }), "en");

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
    }

    [Fact]
    public void Iso639_1TrackLanguage_Matches_639_2FilterLanguage()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "en" }), "eng");

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
    }

    [Fact]
    public void MappedIsoFormPair_Binds()
    {
        // Swedish across 639-2 ('swe') and 639-1 ('sv') — mapped explicitly
        // (unlike en/eng, most 639-1 codes are NOT prefixes of their 639-2 form).
        var decision = _service.Evaluate(Snapshot(0, new[] { "swe" }), "sv");

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
    }

    [Fact]
    public void DifferentLanguages_AfterNormalization_ReturnDegrade()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "eng", "jpn" }), "es");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }

    [Fact]
    public void NoDeclaredFilterLanguage_UnknownTrack_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(null, new[] { "ger" }), null);

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }
}
