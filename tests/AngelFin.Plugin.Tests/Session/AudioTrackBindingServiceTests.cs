using System;
using System.Linq;
using AngelFin.Plugin.Session;
using MediaBrowser.Model.Entities;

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

    // ---- Absolute media-stream index resolution (video=0, audio=1 regression) ----

    private static SessionSnapshot SnapshotFromStreams(
        int? audioStreamIndex,
        params MediaStream[] streams) =>
        SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackStart,
            sessionId: "sess-track",
            userId: "user-1",
            itemId: Guid.NewGuid(),
            playSessionId: "play-1",
            mediaSourceId: "ms-1",
            positionTicks: 0,
            isPaused: false,
            audioStreamIndex: audioStreamIndex,
            mediaStreams: streams,
            observedAtUtc: DateTimeOffset.UtcNow);

    [Fact]
    public void SingleAudioTrack_AtAbsoluteIndex1AfterVideo_ResolvesEng()
    {
        // The Bear S01E01 shape: video=0, audio=1 (eng). AudioStreamIndex is the
        // ABSOLUTE media-stream index, not an index into the audio-only list.
        var snapshot = SnapshotFromStreams(
            1,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng" });

        Assert.Equal("eng", AudioTrackBindingService.ActiveLanguageOf(snapshot));

        var decision = _service.Evaluate(snapshot, "en"); // ISO 639-1 filter vs 639-2 track

        Assert.Equal(AudioBindingStatus.Ok, decision.Status);
        Assert.Equal("eng", decision.ActiveLanguage);
        Assert.Null(decision.Reason);
    }

    [Fact]
    public void MultiAudio_Index1SelectsFirstAudioTrack_NotSecond()
    {
        // Old positional indexing returned 'jpn' for index 1 here (bug); the
        // absolute-index lookup must return the track actually selected.
        var snapshot = SnapshotFromStreams(
            1,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, Language = "eng" });

        Assert.Equal("eng", AudioTrackBindingService.ActiveLanguageOf(snapshot));
        Assert.Equal(AudioBindingStatus.Ok, _service.Evaluate(snapshot, "en").Status);
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(snapshot, "ja").Status);
    }

    [Fact]
    public void MultiAudio_NonEnglishSelected_ResolvesJapaneseTrack()
    {
        var snapshot = SnapshotFromStreams(
            2,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" });

        Assert.Equal("jpn", AudioTrackBindingService.ActiveLanguageOf(snapshot));

        var mismatch = _service.Evaluate(snapshot, "en");
        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, mismatch.Status);
        Assert.Equal("jpn", mismatch.ActiveLanguage);

        var match = _service.Evaluate(snapshot, "ja"); // ISO 639-1 equivalence
        Assert.Equal(AudioBindingStatus.Ok, match.Status);
        Assert.Equal("jpn", match.ActiveLanguage);
    }

    [Fact]
    public void IndexPointingToMissingStream_ReturnsUnknown()
    {
        var missingAudioIndex = SnapshotFromStreams(
            5,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng" });
        Assert.Null(AudioTrackBindingService.ActiveLanguageOf(missingAudioIndex));
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(missingAudioIndex, "en").Status);

        // Index that names the video stream (non-audio) must also stay unknown.
        var videoIndex = SnapshotFromStreams(
            0,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng" });
        Assert.Null(AudioTrackBindingService.ActiveLanguageOf(videoIndex));
        Assert.Equal(
            AudioBindingStatus.DegradeLanguageMutesToReportOnly,
            _service.Evaluate(videoIndex, "en").Status);
    }

    [Fact]
    public void NoIndexReported_SingleAudioTrack_ResolvesThatTrack()
    {
        var snapshot = SnapshotFromStreams(
            null,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng" });

        Assert.Equal("eng", AudioTrackBindingService.ActiveLanguageOf(snapshot));
        Assert.Equal(AudioBindingStatus.Ok, _service.Evaluate(snapshot, "en").Status);
    }

    [Fact]
    public void NoIndexReported_MultiAudio_UnambiguousDefaultTrackResolves()
    {
        var withDefault = SnapshotFromStreams(
            null,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" });
        Assert.Equal("eng", AudioTrackBindingService.ActiveLanguageOf(withDefault));

        var noDefault = SnapshotFromStreams(
            null,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng" },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" });
        Assert.Null(AudioTrackBindingService.ActiveLanguageOf(noDefault));

        var twoDefaults = SnapshotFromStreams(
            null,
            new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Language = "jpn", IsDefault = true });
        Assert.Null(AudioTrackBindingService.ActiveLanguageOf(twoDefaults));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("und")]
    [InlineData("UND")]
    [InlineData("unknown")]
    public void UnknownLanguageFallback_AllowsEnforcement_WhenTrackLanguageIsUnknown(string? trackLanguage)
    {
        var snapshot = trackLanguage is null
            ? Snapshot(null, Array.Empty<string>())
            : Snapshot(0, new[] { trackLanguage });

        var degraded = _service.Evaluate(snapshot, "en", allowUnknownLanguageFallback: false);
        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, degraded.Status);

        var ok = _service.Evaluate(snapshot, "en", allowUnknownLanguageFallback: true);
        Assert.Equal(AudioBindingStatus.Ok, ok.Status);
    }

    [Fact]
    public void UnknownLanguageFallback_StillDegrades_WhenKnownLanguagesMismatch()
    {
        var decision = _service.Evaluate(
            Snapshot(0, new[] { "jpn" }),
            "en",
            allowUnknownLanguageFallback: true);

        Assert.Equal(AudioBindingStatus.DegradeLanguageMutesToReportOnly, decision.Status);
        Assert.Equal("jpn", decision.ActiveLanguage);
    }
}
