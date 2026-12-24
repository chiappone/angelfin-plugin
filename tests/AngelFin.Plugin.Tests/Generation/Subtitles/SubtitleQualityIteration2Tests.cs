using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Subtitles;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

/// <summary>
/// Lead-review iteration 2 (subtitle side):
/// - dialogue minimum raised to 15 words/min (data-confirmed), sparse stays usable/unconfirmed
/// - sparse tracks never stop the search (embedded tracks, downloads, timeout preserves candidate)
/// - SDH cleaning + data-supported English threshold rejecting Spanish/French/German/Dutch
/// - unknown-language ("und"/no tag) tracks tried last, accepted only on text
/// - extreme runtime ratios rejected; Ash no longer matches Avatar: Fire and Ash
/// </summary>
public sealed class SubtitleQualityIteration2Tests
{
    private static string Stamp(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static string SrtLines(params string[] lines) =>
        string.Join("\n\n", lines.Select((text, i) =>
            $"{i + 1}\n{Stamp(1000 + i * 2000)} --> {Stamp(2500 + i * 2000)}\n{text}")) + "\n";

    private static readonly string[] EnglishWords =
    [
        "the", "you", "and", "what", "is", "it", "for", "that", "with", "not",
        "have", "this", "from", "they", "were", "she", "said", "there", "all", "can"
    ];

    /// <summary>Builds a valid English SRT ending at runtime * endRatio with exactly <paramref name="wordCount"/> words.</summary>
    private static string SrtWithWords(long runtimeMs, double endRatio, int wordCount, int cueCount = 4)
    {
        var endMs = (long)(runtimeMs * endRatio);
        var span = Math.Max(4000L, endMs - 1000);
        var perCue = Math.Max(1, wordCount / cueCount);
        var remaining = wordCount;
        var cues = new List<string>();
        for (var i = 0; i < cueCount; i++)
        {
            var count = i == cueCount - 1 ? remaining : Math.Min(perCue, remaining);
            remaining -= count;
            var start = 1000 + (long)((double)i / cueCount * (span - 2000));
            var end = i == cueCount - 1 ? endMs : start + 2000;
            var text = string.Join(" ", Enumerable.Range(0, Math.Max(1, count))
                .Select(j => EnglishWords[(i * perCue + j) % EnglishWords.Length]));
            cues.Add($"{i + 1}\n{Stamp(start)} --> {Stamp(end)}\n{text}");
        }

        return string.Join("\n\n", cues) + "\n";
    }

    private sealed class CandidateProvider : IMultiTrackEmbeddedSubtitleProvider
    {
        private readonly IReadOnlyList<EmbeddedSubtitleExtraction> _candidates;
        private readonly bool _stallAfterCandidates;

        public CandidateProvider(bool stallAfterCandidates = false, params EmbeddedSubtitleExtraction[] candidates)
        {
            _stallAfterCandidates = stallAfterCandidates;
            _candidates = candidates;
        }

        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null) =>
            Task.FromResult(_candidates.FirstOrDefault());

        public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
            string title, string preferredLanguage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            string? itemId = null)
        {
            foreach (var candidate in _candidates)
            {
                await Task.Yield();
                yield return candidate;
            }

            if (_stallAfterCandidates)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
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
            return Task.FromResult(SubtitlecatClient.ParseDetailLanguages(
                detailPages.GetValueOrDefault(detailUrl, string.Empty)));
        }

        public Task<string?> DownloadSrtAsync(string url, CancellationToken cancellationToken = default)
        {
            RequestedDownloadUrls.Add(url);
            return Task.FromResult(downloads.TryGetValue(url, out var text) ? text : null);
        }
    }

    private static StubSubtitlecatClient SubtitlecatPages(
        params (string DetailUrl, string Srt)[] pages)
    {
        var results = new List<SubtitlecatResult>();
        var detailPages = new Dictionary<string, string>();
        var downloads = new Dictionary<string, string>();
        for (var i = 0; i < pages.Length; i++)
        {
            var id = (i + 1).ToString();
            var page = pages[i];
            results.Add(new SubtitlecatResult(id, $"Movie 1999 Part{i + 1}", page.DetailUrl, "English", 3));
            var downloadUrl = $"https://subtitlecat.com/subs/{id}/movie-{id}-en.srt";
            detailPages[page.DetailUrl] =
                $"""<div class="sub-single"><span>English</span><span><a href="/subs/{id}/movie-{id}-en.srt">d</a></span></div>""";
            downloads[downloadUrl] = page.Srt;
        }

        return new StubSubtitlecatClient(results, detailPages, downloads);
    }

    private static readonly string ArabicSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nلا أعرف ماذا تريد مني الآن\n\n" +
        "2\n00:00:03,000 --> 00:00:04,000\nهذا ليس ما قلته لك من قبل\n\n";

    // ---- item 1: 15 words/minute dialogue minimum --------------------------

    [Fact]
    public void QualityGate_DialogueMinimum_Is15WordsPerMinute()
    {
        Assert.Equal(15.0, SubtitleQualityGate.MinimumDialogueWordsPerMinute);
        Assert.Equal(150, SubtitleQualityGate.MinimumDialogueWordsFor(600_000)); // 10 min
        Assert.Equal(2544, SubtitleQualityGate.MinimumDialogueWordsFor(10_175_200)); // 169.6 min

        var below = SrtWithWords(600_000, 0.96, 149);
        var belowAssessment = SubtitleQualityGate.Evaluate(below, 600_000, englishPreferred: true);
        Assert.True(belowAssessment.Usable);
        Assert.False(belowAssessment.ChecksPassed);
        Assert.True(belowAssessment.DialogueSufficient == false);

        var at = SrtWithWords(600_000, 0.96, 150);
        var atAssessment = SubtitleQualityGate.Evaluate(at, 600_000, englishPreferred: true);
        Assert.True(atAssessment.Usable);
        Assert.True(atAssessment.ChecksPassed);
    }

    [Theory]
    [InlineData(172, 10_175_200, 0.894)] // Mission: Impossible - The Final Reckoning
    [InlineData(162, 7_527_588, 0.931)]  // The Mandalorian and Grogu
    [InlineData(215, 6_070_826, 0.885)]  // Lorne
    [InlineData(136, 5_161_301, 0.911)]  // Azrael
    public void QualityGate_SparseButRuntimeValidStaysUsableUnconfirmed(int words, long runtimeMs, double ratio)
    {
        var srt = SrtWithWords(runtimeMs, ratio, words, cueCount: Math.Min(8, Math.Max(2, words / 10)));
        var assessment = SubtitleQualityGate.Evaluate(srt, runtimeMs, englishPreferred: true);

        Assert.True(assessment.Usable);
        Assert.False(assessment.ChecksPassed);
        Assert.False(assessment.DialogueSufficient);
    }

    [Theory]
    [InlineData(3581, 8_479_679, 0.943)]  // The Substance ~25 wpm
    [InlineData(2575, 6_448_000, 0.919)]  // Predator: Badlands ~24 wpm
    public void QualityGate_RealLowDialogueFilmsNear24Wpm_Pass(int words, long runtimeMs, double ratio)
    {
        var srt = SrtWithWords(runtimeMs, ratio, words, cueCount: 12);
        var assessment = SubtitleQualityGate.Evaluate(srt, runtimeMs, englishPreferred: true);

        Assert.True(assessment.Usable);
        Assert.True(assessment.ChecksPassed);
    }

    // ---- item 2: sparse never stops the search -----------------------------

    [Fact]
    public async Task SparseEmbeddedThenFullEmbedded_SearchContinuesAndUsesFull()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var full = SrtWithWords(runtimeMs, 0.96, 200);
        var embedded = new CandidateProvider(false,
            new EmbeddedSubtitleExtraction(sparse, 1, "en", "English"),
            new EmbeddedSubtitleExtraction(full, 2, "en", "English SDH"));
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(2, result.EmbeddedTrackIndex);
        Assert.Equal(full, result.SubtitleText);
        Assert.True(result.Analysis!.ChecksPassed);
    }

    [Fact]
    public async Task SparseEmbeddedThenGoodDownload_SearchContinuesAndUsesDownload()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var full = SrtWithWords(runtimeMs, 0.96, 200);
        var embedded = new CandidateProvider(false,
            new EmbeddedSubtitleExtraction(sparse, 1, "en", "English"));
        var client = SubtitlecatPages(("https://subtitlecat.com/subs/1/a.html", full));
        var service = new SubtitleAcquisitionService(embedded, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(full, result.SubtitleText);
        Assert.True(result.Analysis!.ChecksPassed);
    }

    [Fact]
    public async Task OnlySparseEmbedded_UsedWhenDownloadsFail()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var embedded = new CandidateProvider(false,
            new EmbeddedSubtitleExtraction(sparse, 1, "en", "English"));
        var client = SubtitlecatPages(("https://subtitlecat.com/subs/1/a.html", ArabicSrt));
        var service = new SubtitleAcquisitionService(embedded, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(sparse, result.SubtitleText);
        Assert.False(result.Analysis!.ChecksPassed);
    }

    [Fact]
    public async Task SparseDownloadThenFullDownload_SearchContinuesAndUsesFull()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var full = SrtWithWords(runtimeMs, 0.96, 200);
        var client = SubtitlecatPages(
            ("https://subtitlecat.com/subs/1/a.html", sparse),
            ("https://subtitlecat.com/subs/2/b.html", full));
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal("https://subtitlecat.com/subs/2/b.html", result.SubtitlecatDetailUrl);
        Assert.Equal(full, result.SubtitleText);
        Assert.True(result.Analysis!.ChecksPassed);
    }

    [Fact]
    public async Task TwoSparseDownloads_KeepsBestSparse()
    {
        const long runtimeMs = 600_000;
        var smaller = SrtWithWords(runtimeMs, 0.96, 60);
        var larger = SrtWithWords(runtimeMs, 0.96, 120);
        var client = SubtitlecatPages(
            ("https://subtitlecat.com/subs/1/a.html", smaller),
            ("https://subtitlecat.com/subs/2/b.html", larger));
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal("https://subtitlecat.com/subs/2/b.html", result.SubtitlecatDetailUrl);
        Assert.Equal(120, result.Analysis!.DialogueWordCount);
        Assert.False(result.Analysis.ChecksPassed);
    }

    [Fact]
    public async Task EmbeddedTimeoutAfterSparseCandidate_PreservesSparseCandidate()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var embedded = new CandidateProvider(true,
            new EmbeddedSubtitleExtraction(sparse, 1, "en", "English"));
        var service = new SubtitleAcquisitionService(
            embedded, null,
            new SubtitleAcquisitionOptions
            {
                EmbeddedExtractionTimeout = TimeSpan.FromMilliseconds(100),
                SubtitleFallbackEnabled = false
            });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(sparse, result.SubtitleText);
        Assert.False(result.Analysis!.ChecksPassed);
    }

    [Fact]
    public async Task EmbeddedTimeoutAfterSparseCandidate_StillFallsThroughToDownload()
    {
        const long runtimeMs = 600_000;
        var sparse = SrtWithWords(runtimeMs, 0.96, 100);
        var full = SrtWithWords(runtimeMs, 0.96, 200);
        var embedded = new CandidateProvider(true,
            new EmbeddedSubtitleExtraction(sparse, 1, "en", "English"));
        var client = SubtitlecatPages(("https://subtitlecat.com/subs/1/a.html", full));
        var service = new SubtitleAcquisitionService(
            embedded, client,
            new SubtitleAcquisitionOptions { EmbeddedExtractionTimeout = TimeSpan.FromMilliseconds(100) });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", Year: 1999, ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(full, result.SubtitleText);
        Assert.True(result.Analysis!.ChecksPassed);
    }

    // ---- item 3: cleaned English gate + supported threshold ----------------

    [Fact]
    public void EnglishGate_CleanedSdhCaptions_Pass()
    {
        var text = SrtLines(
            "(grand orchestral fanfare playing)",
            "♪ ♪",
            "[grunts and sighs]",
            "PRINCESS PEACH: Toad.",
            "- Yes! - (giggling)",
            "(muffled): Illumination!",
            "BOWSER: Hmm.",
            "[Bokushi] Good? -[crewman] You doing really great.",
            "- (yelps, sighs) - (music stops)",
            "Did you wash your face?",
            "The Space Junk Galaxy.",
            "We need some help getting off your planet.",
            "You will have to speak to the queen.",
            "But the scary-looking guy stays here.",
            "I got this.");

        var assessment = EnglishLikelihoodGate.Analyze(text);

        Assert.True(assessment.LooksLikeEnglish);
        Assert.True(assessment.LineRatio >= EnglishLikelihoodGate.MinimumLineEnglishRatio);
        Assert.True(assessment.ForeignStopwordRatio <= EnglishLikelihoodGate.MaximumForeignStopwordRatio);
    }

    [Fact]
    public void EnglishGate_ShortCuesAreHandled()
    {
        var text = SrtLines(
            "Yes.",
            "No.",
            "Okay.",
            "Hi.",
            "Hey.",
            "Wait.",
            "Go.",
            "What are you doing here with all of them?",
            "I don't know, he said that we were not going to have it.");

        Assert.True(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }

    [Theory]
    [InlineData("No sé qué quieres de mí, pero tienes que escucharme.|Tú no eres mi padre y nunca lo serás.|Vamos a salir de aquí antes de que lleguen.|Ella dijo que no había nada que hacer.")]
    [InlineData("Je ne sais pas ce que tu veux de moi, mais tu dois m'écouter.|Tu n'es pas mon père et tu ne le seras jamais.|Nous allons sortir d'ici avant qu'ils arrivent.|Elle a dit qu'il n'y avait rien à faire.")]
    [InlineData("Ich weiß nicht, was du von mir willst, aber du musst mir zuhören.|Du bist nicht mein Vater und wirst es nie sein.|Wir gehen hier raus, bevor sie ankommen.|Sie sagte, dass es nichts zu tun gab.")]
    [InlineData("Ik weet niet wat je van me wilt, maar je moet naar me luisteren.|Je bent mijn vader niet en dat zult u nooit zijn.|We gaan hier weg voordat ze aankomen.|Ze zei dat er niets te doen was.")]
    public void EnglishGate_RejectsOtherLatinScriptLanguages(string fixture)
    {
        var text = SrtLines(fixture.Split('|'));

        var assessment = EnglishLikelihoodGate.Analyze(text);

        Assert.False(assessment.LooksLikeEnglish);
    }

    [Fact]
    public void EnglishGate_StripsFormattingTagsAndSpeakerLabels()
    {
        var text = SrtLines(
            "{\\an8}<i>What are you doing here?</i>",
            "&quot;I don't know, just get out of the way,&quot; she said.",
            "<font color=\"#ffffff\">He said that we were not going to have it.</font>",
            "MARIO: Thank you so much for all of it.");

        Assert.True(EnglishLikelihoodGate.LooksLikeEnglish(text));
    }

    // ---- item 4: unknown/und language tracks tried last --------------------

    [Fact]
    public void SelectSubtitleCandidates_TriesUnknownLanguageTracksLast()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(1, "en", "English Forced", true, null, IsForced: true),
            new SubtitleMediaStream(2, "fr", "French", true, null),
            new SubtitleMediaStream(3, null, "English", true, null),
            new SubtitleMediaStream(4, "und", "English", true, null),
            new SubtitleMediaStream(5, "en", "English", true, null),
            new SubtitleMediaStream(6, "en", "English SDH", true, null),
            new SubtitleMediaStream(7, "und", "SDH", true, null),
        };

        var candidates = JellyfinEmbeddedSubtitleProvider.SelectSubtitleCandidates(streams);

        // Full English SDH, full English, then unknown/und (SDH then plain) last.
        Assert.Equal([6, 5, 7, 3, 4], candidates.Select(c => c.Index).ToArray());
        Assert.DoesNotContain(candidates, c => c.Index is 1 or 2);
    }

    [Fact]
    public async Task UnknownLanguageEnglishTrack_AcceptedOnTextCheck()
    {
        const long runtimeMs = 600_000;
        var full = SrtWithWords(runtimeMs, 0.96, 200);
        var embedded = new CandidateProvider(false,
            new EmbeddedSubtitleExtraction(full, 4, "und", "English"));
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(full, result.SubtitleText);
        Assert.True(result.Analysis!.ChecksPassed);
        Assert.Null(result.Analysis.Language);
    }

    [Fact]
    public async Task UnknownLanguageNonEnglishTrack_RejectedByTextCheck()
    {
        const long runtimeMs = 600_000;
        var embedded = new CandidateProvider(false,
            new EmbeddedSubtitleExtraction(ArabicSrt, 4, "und", "English"));
        var service = new SubtitleAcquisitionService(
            embedded, null, new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Movie", ItemId: "item-1", RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Contains(result.Rejections!, r => r.Contains("not English", StringComparison.OrdinalIgnoreCase));
    }

    // ---- item 8: extreme runtime ratios + Ash title gate ------------------

    [Theory]
    [InlineData(0.028)]
    [InlineData(0.030)]
    [InlineData(0.094)]
    [InlineData(2.04)]
    public void QualityGate_ExtremeRuntimeRatios_Rejected(double ratio)
    {
        const long runtimeMs = 5_000_000;
        var srt = SrtWithWords(runtimeMs, ratio, 200);

        var assessment = SubtitleQualityGate.Evaluate(srt, runtimeMs, englishPreferred: true);

        Assert.False(assessment.Usable);
        Assert.False(assessment.ChecksPassed);
        Assert.Contains("runtime", assessment.RejectionReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TitleMatchGate_Ash_DoesNotMatchAvatarFireAndAsh_ButMatchesOwnRelease()
    {
        Assert.False(TitleMatchGate.Matches("Ash", "Avatar.Fire.and.Ash.2025.1080p.WEB-DL"));
        Assert.False(TitleMatchGate.Matches("Ash", "Avatar - Fire and Ash (2025)"));
        Assert.True(TitleMatchGate.Matches("Ash", "Ash.2025.1080p.WEB-DL"));
        Assert.True(TitleMatchGate.Matches("Ash", "Ash (2025) 720p"));
    }
}
