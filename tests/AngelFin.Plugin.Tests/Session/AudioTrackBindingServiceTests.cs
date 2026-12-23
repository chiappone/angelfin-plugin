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
    public void NoDeclaredFilterLanguage_UnknownTrack_ReturnsDegrade()
    {
        var decision = _service.Evaluate(Snapshot(null, new[] { "ger" }), null);

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }

    // ---- ISO 639-1 / 639-2 B/T normalization ----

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

    [Theory]
    [InlineData("fre", "fr")]
    [InlineData("fra", "fr")]
    [InlineData("ger", "de")]
    [InlineData("deu", "de")]
    [InlineData("cze", "cs")]
    [InlineData("chi", "zh")]
    [InlineData("dut", "nl")]
    [InlineData("rum", "ro")]
    [InlineData("gre", "el")]
    [InlineData("scr", "hr")]
    [InlineData("slo", "sk")]
    [InlineData("per", "fa")]
    [InlineData("alb", "sq")]
    [InlineData("arm", "hy")]
    [InlineData("baq", "eu")]
    [InlineData("bur", "my")]
    [InlineData("geo", "ka")]
    [InlineData("ice", "is")]
    [InlineData("mac", "mk")]
    [InlineData("mao", "mi")]
    [InlineData("may", "ms")]
    [InlineData("tib", "bo")]
    [InlineData("wel", "cy")]
    [InlineData("scc", "sr")]
    [InlineData("  ENG ", " en ")]
    [InlineData("FRE", "Fr")]
    public void Iso639Variants_AreEquivalent(string track, string filter)
    {
        Assert.True(AudioTrackBindingService.LanguagesEquivalent(track, filter));
    }

    [Theory]
    [InlineData("en", "fr")]
    [InlineData("eng", "fra")]
    [InlineData("ger", "eng")]
    [InlineData(null, "en")]
    [InlineData("eng", null)]
    [InlineData("", "en")]
    [InlineData("   ", "en")]
    [InlineData("und", "en")]
    [InlineData("unknown", "unknown")]
    [InlineData("und", "und")]
    public void DifferentOrUnknownLanguages_AreNotEquivalent(string? a, string? b)
    {
        Assert.False(AudioTrackBindingService.LanguagesEquivalent(a, b));
    }

    [Fact]
    public void DifferentLanguages_Degrade_AfterNormalization()
    {
        var decision = _service.Evaluate(Snapshot(0, new[] { "eng", "jpn" }), "fr");

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
    }

    [Fact]
    public void UnknownTrackLanguage_BlankFilter_ReturnsDegrade()
    {
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(Snapshot(0, new[] { "und" }), "en").Status);
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(Snapshot(0, new[] { "   " }), "en").Status);
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(Snapshot(0, new[] { "eng" }), "und").Status);
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(Snapshot(0, new[] { "eng" }), "unknown").Status);
    }
}
