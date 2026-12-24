using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Subtitles;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

/// <summary>
/// Truthful subtitle acquisition: track choice (full English SDH/CC then full
/// English, never forced or signs-and-songs, never a non-English track when
/// English is wanted), one shared quality gate for embedded and downloaded
/// subtitles (English likelihood + runtime match + dialogue sufficiency; the
/// dialogue minimum only flips checksPassed, never discards sparse valid subs)
/// and rejection reporting so the pipeline can fall through candidate by
/// candidate.
/// </summary>
public sealed class SubtitleTruthfulnessTests
{
    private static string SrtTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static string Srt(params (long StartMs, long EndMs, string Text)[] cues) =>
        string.Join("\n\n", cues.Select((c, i) =>
            $"{i + 1}\n{SrtTime(c.StartMs)} --> {SrtTime(c.EndMs)}\n{c.Text}")) + "\n";

    /// <summary>N evenly spaced cues ending at endMs, each carrying English dialogue words.</summary>
    private static string FullMovieSrt(long endMs, int cueCount = 12,
        string text = "The quick brown fox jumps over the lazy dog while we are going to the old house tonight") =>
        Srt(Enumerable.Range(0, cueCount)
            .Select(i =>
            {
                var start = 1000 + (long)((double)i / cueCount * (endMs - 4000));
                return (start, start + 3000, text);
            })
            .ToArray());

    private static readonly string GoodEnglishSrt =
        Srt(
            (1_000, 2_000, "What are you doing here with all of them?"),
            (3_000, 4_000, "I don't know, he said that we were not going to have it."),
            (5_000, 6_000, "She was there when they found the one thing you can see."),
            (7_000, 8_000, "So get it done, this is what we came for at the end."));

    // Ends near runtime (0.95) with valid English but far too few dialogue words.
    private const string SparseEnglishSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nThe end\n\n" +
        "2\n00:09:30,000 --> 00:09:32,000\nIs it\n\n";

    private const string ArabicSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nلا أعرف ماذا تريد مني الآن\n\n" +
        "2\n00:00:03,000 --> 00:00:04,000\nهذا ليس ما قلته لك من قبل\n\n";

    private sealed class CandidateEmbeddedProvider : IMultiTrackEmbeddedSubtitleProvider
    {
        private readonly IReadOnlyList<EmbeddedSubtitleExtraction> _candidates;

        public CandidateEmbeddedProvider(params EmbeddedSubtitleExtraction[] candidates) =>
            _candidates = candidates;

        public int Calls { get; private set; }

        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null)
        {
            Calls++;
            return Task.FromResult(_candidates.FirstOrDefault());
        }

        public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
            string title, string preferredLanguage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            string? itemId = null)
        {
            Calls++;
            foreach (var candidate in _candidates)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return candidate;
            }
        }
    }

    private sealed class StubSubtitlecatClient(
        IReadOnlyList<SubtitlecatResult> results,
        Dictionary<string, string> detailPages,
        Dictionary<string, string> downloads) : ISubtitlecatClient
    {
        public List<string> RequestedDetailUrls { get; } = [];
        public List<string> RequestedDownloadUrls { get; } = [];

        public Task<IReadOnlyList<SubtitlecatResult>> SearchAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(results);

        public Task<IReadOnlyList<SubtitlecatLanguage>> GetLanguagesAsync(string detailUrl, CancellationToken cancellationToken = default)
        {
            RequestedDetailUrls.Add(detailUrl);
            var html = detailPages.GetValueOrDefault(detailUrl, string.Empty);
            return Task.FromResult(SubtitlecatClient.ParseDetailLanguages(html));
        }

        public Task<string?> DownloadSrtAsync(string url, CancellationToken cancellationToken = default)
        {
            RequestedDownloadUrls.Add(url);
            return Task.FromResult(downloads.TryGetValue(url, out var text) ? text : null);
        }
    }

    private const string DetailUrl = "https://subtitlecat.com/subs/1/movie.html";
    private const string DownloadUrl = "https://subtitlecat.com/subs/1/movie-1-en.srt";

    private static string DetailPage =>
        """<div class="sub-single"><span>English</span><span><a href="/subs/1/movie-1-en.srt">download</a></span></div>""";

    private static StubSubtitlecatClient Subtitlecat(string text) =>
        new(
            [new SubtitlecatResult("1", "Movie 1999", DetailUrl, "English", 3)],
            new Dictionary<string, string> { [DetailUrl] = DetailPage },
            new Dictionary<string, string> { [DownloadUrl] = text });

    // ---- track choice -----------------------------------------------------

    [Fact]
    public void SelectSubtitleCandidates_PrefersFullEnglishSdhThenFullEnglish_AndExcludesForcedAndSignsSongs()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(1, "en", "English Forced", IsTextSubtitleStream: true, DeliveryUrl: null, IsForced: true),
            new SubtitleMediaStream(2, "fr", "French", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(3, "en", "English", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(4, "en", "English SDH", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(5, "en", "English - Signs & Songs", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(6, "en", "Signs and Songs", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(7, "en", "English", IsTextSubtitleStream: true, DeliveryUrl: null, IsHearingImpaired: true),
        };

        var candidates = JellyfinEmbeddedSubtitleProvider.SelectSubtitleCandidates(streams);

        Assert.Equal([4, 7, 3], candidates.Select(c => c.Index).ToArray());
        Assert.DoesNotContain(candidates, c => c.Index is 1 or 5 or 6);
    }

    [Fact]
    public void SelectSubtitleCandidates_OnlyForcedEnglish_ReturnsEmpty()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(1, "en", "English Forced", IsTextSubtitleStream: true, DeliveryUrl: null, IsForced: true),
            new SubtitleMediaStream(2, "en", "Signs & Songs", IsTextSubtitleStream: true, DeliveryUrl: null),
        };

        Assert.Empty(JellyfinEmbeddedSubtitleProvider.SelectSubtitleCandidates(streams));
    }

    [Fact]
    public void SelectSubtitleCandidates_OnlyNonEnglish_ReturnsEmpty_WhenEnglishWanted()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(1, "fr", "French", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(2, "es", "Spanish", IsTextSubtitleStream: true, DeliveryUrl: null),
        };

        Assert.Empty(JellyfinEmbeddedSubtitleProvider.SelectSubtitleCandidates(streams));
        Assert.Null(JellyfinEmbeddedSubtitleProvider.SelectSubtitleStream(streams));
    }

    [Fact]
    public void SelectSubtitleCandidates_FullEnglishOnly_StillPreferredOverNonEnglish()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(1, "fr", "French", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(2, "en", "English", IsTextSubtitleStream: true, DeliveryUrl: null),
        };

        Assert.Equal([2], JellyfinEmbeddedSubtitleProvider.SelectSubtitleCandidates(streams).Select(c => c.Index).ToArray());
    }

    // ---- acquisition: track fallthrough ----------------------------------

    [Fact]
    public async Task ForcedEnglishTrackBesideFullEnglishTrack_RejectsForcedAndUsesFull()
    {
        const long runtimeMs = 600_000;
        var full = FullMovieSrt((long)(runtimeMs * 0.96));
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction("1\n00:00:01,000 --> 00:00:02,000\nThe end\n\n", 1, "en", "English Forced", IsForced: true),
            new EmbeddedSubtitleExtraction(full, 2, "en", "English"));
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(full, result.SubtitleText);
        Assert.Equal(2, result.EmbeddedTrackIndex);
        Assert.NotNull(result.Analysis);
        Assert.True(result.Analysis!.ChecksPassed);
        Assert.Equal("embedded", result.Analysis.Source);
        Assert.Equal(12, result.Analysis.CueCount);
        Assert.NotEmpty(result.Rejections ?? []);
        Assert.Contains(result.Rejections!, r => r.Contains("forced", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OnlyForcedTrack_IsRejected_AndYieldsEmptyWhenFallbackDisabled()
    {
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction("1\n00:00:01,000 --> 00:00:02,000\nThe end\n\n", 1, "en", "English Forced", IsForced: true));
        var service = new SubtitleAcquisitionService(
            embedded, null, new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: 600_000));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Null(result.SubtitleText);
        Assert.Contains(result.Rejections ?? [], r => r.Contains("forced", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OnlyNonEnglishTrack_IsRejected_WhenEnglishWanted()
    {
        var full = FullMovieSrt((long)(600_000 * 0.96));
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction(full, 1, "fr", "French"));
        var service = new SubtitleAcquisitionService(
            embedded, null, new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: 600_000));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Contains(result.Rejections ?? [], r =>
            r.Contains("not English", StringComparison.OrdinalIgnoreCase) ||
            r.Contains("English", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TruncatedEmbeddedTrack_IsRejectedByRuntime_AndNextTrackIsUsed()
    {
        const long runtimeMs = 600_000;
        var truncated = FullMovieSrt((long)(runtimeMs * 0.55));
        var full = FullMovieSrt((long)(runtimeMs * 0.96));
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction(truncated, 1, "en", "English"),
            new EmbeddedSubtitleExtraction(full, 2, "en", "English SDH"));
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(2, result.EmbeddedTrackIndex);
        Assert.Equal(full, result.SubtitleText);
        Assert.Contains(result.Rejections ?? [], r => r.Contains("runtime", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SparseButValidTrack_IsUsed_ButChecksPassedIsFalse()
    {
        const long runtimeMs = 600_000;
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction(SparseEnglishSrt, 4, "en", "English SDH"));
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(SparseEnglishSrt, result.SubtitleText);
        Assert.NotNull(result.Analysis);
        Assert.False(result.Analysis!.ChecksPassed);
        Assert.Equal(2, result.Analysis.CueCount);
        Assert.True(result.Analysis.DialogueWordCount < 20);
        Assert.NotNull(result.Analysis.RuntimeRatio);
    }

    [Fact]
    public async Task EmbeddedFailure_ThenSuccessfulSubtitlecatDownload_ReturnsDownloadWithAnalysis()
    {
        const long runtimeMs = 600_000;
        var full = FullMovieSrt((long)(runtimeMs * 0.96));
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction(ArabicSrt, 1, "en", "English"));
        var client = Subtitlecat(full);
        var service = new SubtitleAcquisitionService(embedded, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(full, result.SubtitleText);
        Assert.Equal(DetailUrl, result.SubtitlecatDetailUrl);
        Assert.NotNull(result.Analysis);
        Assert.Equal("subtitlecat", result.Analysis!.Source);
        Assert.True(result.Analysis.ChecksPassed);
        Assert.Contains(result.Rejections ?? [], r => r.Contains("embedded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EverythingFails_ReturnsEmpty_WithRejections()
    {
        const long runtimeMs = 600_000;
        var embedded = new CandidateEmbeddedProvider(
            new EmbeddedSubtitleExtraction(ArabicSrt, 1, "en", "English"));
        var client = Subtitlecat(ArabicSrt);
        var service = new SubtitleAcquisitionService(embedded, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Null(result.SubtitleText);
        Assert.NotEmpty(result.Rejections ?? []);
    }

    [Fact]
    public async Task DownloadedSubtitle_IsAlsoRuntimeGated_AndFallsThroughToNext()
    {
        const long runtimeMs = 600_000;
        var truncated = FullMovieSrt((long)(runtimeMs * 0.5));
        var good = FullMovieSrt((long)(runtimeMs * 0.96));
        var client = new StubSubtitlecatClient(
            [
                new SubtitlecatResult("1", "Movie 1999 A", "https://subtitlecat.com/subs/1/a.html", "English", 5),
                new SubtitlecatResult("2", "Movie 1999 B", "https://subtitlecat.com/subs/2/b.html", "English", 3),
            ],
            new Dictionary<string, string>
            {
                ["https://subtitlecat.com/subs/1/a.html"] = """<div class="sub-single"><span>English</span><span><a href="/subs/1/movie-1-en.srt">d</a></span></div>""",
                ["https://subtitlecat.com/subs/2/b.html"] = """<div class="sub-single"><span>English</span><span><a href="/subs/2/movie-2-en.srt">d</a></span></div>""",
            },
            new Dictionary<string, string>
            {
                ["https://subtitlecat.com/subs/1/movie-1-en.srt"] = truncated,
                ["https://subtitlecat.com/subs/2/movie-2-en.srt"] = good,
            });
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(good, result.SubtitleText);
        Assert.Equal("https://subtitlecat.com/subs/2/b.html", result.SubtitlecatDetailUrl);
        Assert.Contains(result.Rejections ?? [], r => r.Contains("runtime", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void QualityGate_NoParsableCues_IsNotUsable_AndRuntimeDoesNotMatch()
    {
        var assessment = SubtitleQualityGate.Evaluate("not a subtitle at all", 600_000, englishPreferred: true);

        Assert.Equal(0, assessment.CueCount);
        Assert.False(assessment.RuntimeMatch);
        Assert.False(assessment.Usable);
        Assert.False(assessment.ChecksPassed);
        Assert.NotNull(assessment.RejectionReason);
    }

    [Fact]
    public void QualityGate_UnknownRuntime_UsableButChecksNotPassed()
    {
        var assessment = SubtitleQualityGate.Evaluate(GoodEnglishSrt, null, englishPreferred: true);

        Assert.True(assessment.Usable);
        Assert.False(assessment.ChecksPassed);
        Assert.Null(assessment.RuntimeRatio);
    }
}
