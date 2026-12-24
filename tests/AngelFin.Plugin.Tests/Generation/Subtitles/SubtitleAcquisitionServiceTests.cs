using AngelFin.Plugin.Generation.Subtitles;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

public sealed class SubtitleAcquisitionServiceTests
{
    private const string GoodEnglishSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nWhat are you doing here with all of them?\n\n" +
        "2\n00:00:03,000 --> 00:00:04,000\nI don't know, he said that we were not going to have it.\n\n" +
        "3\n00:00:05,000 --> 00:00:06,000\nShe was there when they found the one thing you can see.\n\n" +
        "4\n00:00:07,000 --> 00:00:08,000\nSo get it done, this is what we came for at the end.\n\n";

    private const string AltEnglishSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nThis is another English line for the anchor file.\n\n" +
        "2\n00:00:03,000 --> 00:00:04,000\nThe anchor copy is not the original upload they said.\n\n" +
        "3\n00:00:05,000 --> 00:00:06,000\nWe were there when they said it was the one thing for you.\n\n" +
        "4\n00:00:07,000 --> 00:00:08,000\nGet it done and tell him this is what we came for.\n\n";

    private const string ArabicSrt =
        "1\n00:00:01,000 --> 00:00:02,000\nلا أعرف ماذا تريد مني الآن\n\n" +
        "2\n00:00:03,000 --> 00:00:04,000\nهذا ليس ما قلته لك من قبل\n\n" +
        "3\n00:00:05,000 --> 00:00:06,000\nذهب إلى هناك مع كل ما لديه\n\n" +
        "4\n00:00:07,000 --> 00:00:08,000\nقال إنها كانت في ذلك المكان\n\n";

    private sealed class StubEmbeddedProvider(string? text) : IEmbeddedSubtitleProvider
    {
        public string? LastItemId { get; private set; }

        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null)
        {
            LastItemId = itemId;
            return Task.FromResult(text is null ? null : new EmbeddedSubtitleExtraction(text, 3));
        }
    }

    /// <summary>Never completes on its own — the cancellation token (timeout) must cut it off.</summary>
    private sealed class StalledEmbeddedProvider : IEmbeddedSubtitleProvider
    {
        public bool CancelledObserved;

        public async Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            }
            catch (OperationCanceledException)
            {
                CancelledObserved = true;
                throw;
            }
        }
    }

    private sealed class StubSubtitlecatClient(
        IReadOnlyList<SubtitlecatResult> results,
        Dictionary<string, string> detailPages,
        Dictionary<string, string> downloads,
        Dictionary<string, IReadOnlyList<SubtitlecatResult>>? resultsByQuery = null) : ISubtitlecatClient
    {
        public List<string> SearchedTitles { get; } = [];
        public List<string> RequestedDetailUrls { get; } = [];
        public List<string> RequestedDownloadUrls { get; } = [];

        public Task<IReadOnlyList<SubtitlecatResult>> SearchAsync(string title, CancellationToken cancellationToken = default)
        {
            SearchedTitles.Add(title);
            return Task.FromResult(resultsByQuery?.GetValueOrDefault(title) ?? results);
        }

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

    private sealed class SubtitlecatClientStubBuilder
    {
        private readonly List<SubtitlecatResult> _results = [];
        private readonly Dictionary<string, string> _detailPages = [];
        private readonly Dictionary<string, string> _downloads = [];

        public SubtitlecatClientStubBuilder Result(string id, string name, string url, string? sourceLang = null, int? langCount = null)
        {
            _results.Add(new SubtitlecatResult(id, name, url, sourceLang, langCount));
            return this;
        }

        public SubtitlecatClientStubBuilder DetailPage(string url, string html)
        {
            _detailPages[url] = html;
            return this;
        }

        public SubtitlecatClientStubBuilder Download(string url, string text)
        {
            _downloads[url] = text;
            return this;
        }

        public StubSubtitlecatClient Build() => new(_results, _detailPages, _downloads);
    }

    private static SubtitlecatClientStubBuilder Builder() => new();

    /// <summary>Detail-page fixture whose srt href/id matches the candidate id under test.</summary>
    private static string DetailPageFor(string id) =>
        $"""<div class="sub-single"><span>English</span><span><a href="/subs/{id}/movie-{id}-en.srt">download</a></span></div>""";

    private static string DownloadUrlFor(string id) => $"https://subtitlecat.com/subs/{id}/movie-{id}-en.srt";

    [Fact]
    public async Task EmbeddedExtraction_OnTimeout_FallsBackToSubtitlecat()
    {
        var stalled = new StalledEmbeddedProvider();
        var client = Builder()
            .Result("1", "Movie", "https://subtitlecat.com/subs/1/movie.html")
            .DetailPage("https://subtitlecat.com/subs/1/movie.html", DetailPageFor("1"))
            .Download(DownloadUrlFor("1"), GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(
            stalled,
            client,
            new SubtitleAcquisitionOptions { EmbeddedExtractionTimeout = TimeSpan.FromMilliseconds(100) });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.True(stalled.CancelledObserved, "extraction must be cancelled by the short timeout");
        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        Assert.Single(client.SearchedTitles); // fallback must trigger immediately after the timeout
    }

    [Fact]
    public async Task EmbeddedExtraction_Success_DoesNotTouchSubtitlecat()
    {
        var client = Builder().Build();
        var service = new SubtitleAcquisitionService(new StubEmbeddedProvider(GoodEnglishSrt), client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie", RuntimeMs: 8000));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal(3, result.EmbeddedTrackIndex);
        Assert.Empty(client.SearchedTitles);
    }

    [Fact]
    public async Task MislabeledNonEnglishUpload_IsRejectedAndNextResultIsTried()
    {
        // Fixture from the observed subtitlecat mislabel: Arabic upload claimed as English.
        var client = Builder()
            .Result("111", "Movie 1999 (Arabic upload)", "https://subtitlecat.com/subs/111/a.html", sourceLang: "English", langCount: 8)
            .Result("222", "Movie 1999 (Real English)", "https://subtitlecat.com/subs/222/b.html", sourceLang: "English", langCount: 5)
            .DetailPage("https://subtitlecat.com/subs/111/a.html", DetailPageFor("111"))
            .Download(DownloadUrlFor("111"), ArabicSrt)
            .DetailPage("https://subtitlecat.com/subs/222/b.html", DetailPageFor("222"))
            .Download(DownloadUrlFor("222"), GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal("https://subtitlecat.com/subs/222/b.html", result.SubtitlecatDetailUrl);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
    }

    [Fact]
    public async Task AllCandidatesRejectedByGate_ReturnsEmpty()
    {
        var client = Builder()
            .Result("111", "Mislabel A", "https://subtitlecat.com/subs/111/a.html", sourceLang: "English")
            .DetailPage("https://subtitlecat.com/subs/111/a.html", DetailPageFor("111"))
            .Download(DownloadUrlFor("111"), ArabicSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Null(result.SubtitleText);
    }

    [Fact]
    public async Task SourceLanguageMatchAndLanguageCount_SortCandidates()
    {
        // "222" has claimed-English source; "111" has more languages but no source match.
        var client = Builder()
            .Result("111", "Movie 1999 (Spanish source)", "https://subtitlecat.com/subs/111/a.html", sourceLang: "Spanish", langCount: 9)
            .Result("222", "Movie 1999 (English source)", "https://subtitlecat.com/subs/222/b.html", sourceLang: "English", langCount: 2)
            .DetailPage("https://subtitlecat.com/subs/222/b.html", DetailPageFor("222"))
            .Download(DownloadUrlFor("222"), GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.Equal("https://subtitlecat.com/subs/222/b.html", result.SubtitlecatDetailUrl);
    }

    [Fact]
    public async Task FallbackDisabled_ReturnsEmptyWithoutNetwork()
    {
        var client = Builder().Build();
        var service = new SubtitleAcquisitionService(
            null, client, new SubtitleAcquisitionOptions { SubtitleFallbackEnabled = false });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Empty(client.SearchedTitles);
    }

    [Fact]
    public async Task YearKnown_SearchesTitleYearFirst_ThenBareTitle()
    {
        // Live finding 2026-12-14 ("Deadpool"): a bare one-word title query
        // returns franchise junk; the year-qualified query surfaces real
        // releases. Pass 1 (title+year) must be tried before pass 2 (title),
        // and a candidate that failed in pass 1 is not refetched in pass 2.
        var fallback = new Dictionary<string, IReadOnlyList<SubtitlecatResult>>
        {
            ["Movie"] =
            [
                new SubtitlecatResult("1", "Movie 1999 720p BluRay", "https://subtitlecat.com/subs/1/a.html", "English", 5),
                new SubtitlecatResult("2", "Movie (unqualified release)", "https://subtitlecat.com/subs/2/b.html", "English", 3),
            ],
            ["Movie 1999"] =
            [
                new SubtitlecatResult("1", "Movie 1999 720p BluRay", "https://subtitlecat.com/subs/1/a.html", "English", 5),
            ],
        };
        var detailPages = new Dictionary<string, string>
        {
            ["https://subtitlecat.com/subs/1/a.html"] = DetailPageFor("1"),
            ["https://subtitlecat.com/subs/2/b.html"] = DetailPageFor("2"),
        };
        var downloads = new Dictionary<string, string>
        {
            [DownloadUrlFor("1")] = ArabicSrt, // the shared candidate is unusable
            [DownloadUrlFor("2")] = GoodEnglishSrt,
        };
        var client = new StubSubtitlecatClient([], detailPages, downloads, fallback);

        var result = await new SubtitleAcquisitionService(null, client)
            .AcquireAsync(new SubtitleAcquisitionRequest("Movie", Year: 1999));

        Assert.Equal(["Movie 1999", "Movie"], client.SearchedTitles);
        // The pass-1 candidate that failed (Arabic text) was NOT refetched in pass 2.
        Assert.Equal(["https://subtitlecat.com/subs/1/a.html", "https://subtitlecat.com/subs/2/b.html"],
            client.RequestedDetailUrls);
        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
    }

    [Fact]
    public async Task YearKnown_Pass1Success_NeverRunsBareTitleQuery()
    {
        var client = Builder()
            .Result("1", "Movie.1999.1080p.BluRay.x264", "https://subtitlecat.com/subs/1/a.html", sourceLang: "English")
            .DetailPage("https://subtitlecat.com/subs/1/a.html", DetailPageFor("1"))
            .Download(DownloadUrlFor("1"), GoodEnglishSrt)
            .Build();

        var result = await new SubtitleAcquisitionService(null, client)
            .AcquireAsync(new SubtitleAcquisitionRequest("Movie", Year: 1999, RuntimeMs: 8000));

        Assert.Equal(["Movie 1999"], client.SearchedTitles);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
    }

    [Fact]
    public void MaxSubtitlecatResults_DefaultsToTen()
    {
        Assert.Equal(10, new SubtitleAcquisitionOptions().MaxSubtitlecatResults);
    }

    [Fact]
    public async Task EnglishSourcePage_NoEnAnchor_DownloadsOrigSrt()
    {
        const string detailUrl =
            "https://subtitlecat.com/subs/1538/The.AI.Doc.Or.How.I.Became.An.Apocaloptimist.2026.720p.html";
        const string origUrl =
            "https://subtitlecat.com/subs/1538/The.AI.Doc.Or.How.I.Became.An.Apocaloptimist.2026.720p-orig.srt";
        var html = """
            <div class="sub-single">
              <span><img class="flag" alt="fi" src="/flags/fi.png"></span>
              <span>Finnish</span>
              <span><a id="download_fi" href="/subs/1538/movie-1538-fi.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="el" src="/flags/el.png"></span>
              <span>Greek</span>
              <span><a id="download_el" href="/subs/1538/movie-1538-el.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="pt" src="/flags/pt.png"></span>
              <span>Portuguese</span>
              <span><a id="download_pt" href="/subs/1538/movie-1538-pt.srt">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'The.AI.Doc.Or.How.I.Became.An.Apocaloptimist.2026.720p-orig.srt', '/subs/1538/')" class="yellow-link">Translate</button>
            """;
        var client = Builder()
            .Result("1538", "The AI Doc 2026", detailUrl, sourceLang: "English", langCount: 3)
            .DetailPage(detailUrl, html)
            .Download(origUrl, GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("The AI Doc", Year: 2026, RuntimeMs: 8000));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(detailUrl, result.SubtitlecatDetailUrl);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        Assert.Equal([origUrl], client.RequestedDownloadUrls);
    }

    [Fact]
    public async Task FailingEnglishAnchor_FallsThroughToOrigOnSamePage()
    {
        const string detailUrl = "https://subtitlecat.com/subs/1447/movie.html";
        const string enUrl = "https://subtitlecat.com/subs/1449/The.AI.Doc.2026-en.srt";
        const string origUrl = "https://subtitlecat.com/subs/1447/movie-orig.srt";
        var html = """
            <div class="sub-single">
              <span><img class="flag" alt="en" src="/flags/en.png"></span>
              <span>English</span>
              <span><a id="download_en" href="/subs/1449/The.AI.Doc.2026-en.srt" class="green-link">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Portuguese</span>
              <span><a id="download_pt" href="/subs/1447/movie-pt.srt">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'movie-orig.srt', '/subs/1447/')" class="yellow-link">Translate</button>
            """;
        var client = Builder()
            .Result("1447", "The AI Doc 2026", detailUrl, sourceLang: null, langCount: 2)
            .DetailPage(detailUrl, html)
            .Download(enUrl, ArabicSrt) // en-labeled anchor is mislabeled/ad junk -> fails the gate
            .Download(origUrl, GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("The AI Doc", Year: 2026, RuntimeMs: 8000));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        // Exact-match en anchor was tried first (sourceLang unknown), rejected by the gate, then
        // the page's orig fallback succeeded — all on the SAME candidate page.
        Assert.Equal([enUrl, origUrl], client.RequestedDownloadUrls);
        Assert.Equal([detailUrl], client.RequestedDetailUrls);
    }

    [Fact]
    public async Task SourceLangEnglish_WithEnAnchorAndOrig_FetchesOrigFirst()
    {
        const string detailUrl = "https://subtitlecat.com/subs/1462/movie.html";
        const string enUrl = "https://subtitlecat.com/subs/1463/movie-en.srt";
        const string origUrl = "https://subtitlecat.com/subs/1462/movie-orig.srt";
        var html = """
            <div class="sub-single">
              <span><img class="flag" alt="en" src="/flags/en.png"></span>
              <span>English</span>
              <span><a id="download_en" href="/subs/1463/movie-en.srt" class="green-link">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'movie-orig.srt', '/subs/1462/')" class="yellow-link">Translate</button>
            """;
        var client = Builder()
            .Result("1462", "The AI Doc 2026", detailUrl, sourceLang: "English", langCount: 2)
            .DetailPage(detailUrl, html)
            .Download(enUrl, AltEnglishSrt)
            .Download(origUrl, GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("The AI Doc", Year: 2026, RuntimeMs: 8000));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        Assert.Equal([origUrl], client.RequestedDownloadUrls);
    }

    [Fact]
    public async Task AllCandidatesOnPageFail_NextSearchResultIsTried()
    {
        const string page1 = "https://subtitlecat.com/subs/111/a.html";
        const string page2 = "https://subtitlecat.com/subs/222/b.html";
        const string page1En = "https://subtitlecat.com/subs/111/movie-111-en.srt";
        const string page1Orig = "https://subtitlecat.com/subs/111/movie-orig.srt";
        var page1Html = """
            <div class="sub-single">
              <span>English</span>
              <span><a id="download_en" href="/subs/111/movie-111-en.srt">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'movie-orig.srt', '/subs/111/')" class="yellow-link">Translate</button>
            """;
        var client = Builder()
            .Result("111", "Movie 1999 A", page1, sourceLang: "English", langCount: 2)
            .Result("222", "Movie 1999 B", page2, sourceLang: "English", langCount: 1)
            .DetailPage(page1, page1Html)
            .Download(page1Orig, ArabicSrt) // sourceLang English -> orig tried first, fails the gate
            .Download(page1En, ArabicSrt)   // then the en anchor, also fails
            .DetailPage(page2, DetailPageFor("222"))
            .Download(DownloadUrlFor("222"), GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie", Year: 1999));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(page2, result.SubtitlecatDetailUrl);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        Assert.Equal([page1, page2], client.RequestedDetailUrls);
        Assert.Equal([page1Orig, page1En], client.RequestedDownloadUrls.Take(2));
    }

    [Fact]
    public async Task LastResortAnchors_AreBoundedToThreePerPage()
    {
        const string detailUrl = "https://subtitlecat.com/subs/111/a.html";
        const string origUrl = "https://subtitlecat.com/subs/111/movie-orig.srt";
        var html = """
            <div class="sub-single">
              <span>French</span>
              <span><a id="download_fr" href="/subs/111/movie-fr.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>German</span>
              <span><a id="download_de" href="/subs/111/movie-de.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Italian</span>
              <span><a id="download_it" href="/subs/111/movie-it.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Spanish</span>
              <span><a id="download_es" href="/subs/111/movie-es.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Portuguese</span>
              <span><a id="download_pt" href="/subs/111/movie-pt.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Russian</span>
              <span><a id="download_ru" href="/subs/111/movie-ru.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Japanese</span>
              <span><a id="download_ja" href="/subs/111/movie-ja.srt">Download</a></span>
            </div>
            <div class="sub-single">
              <span>Korean</span>
              <span><a id="download_ko" href="/subs/111/movie-ko.srt">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'movie-orig.srt', '/subs/111/')" class="yellow-link">Translate</button>
            """;
        var builder = Builder()
            .Result("111", "Movie 1999 (Spanish source)", detailUrl, sourceLang: "Spanish", langCount: 9)
            .DetailPage(detailUrl, html)
            .Download(origUrl, ArabicSrt);
        foreach (var code in new[] { "fr", "de", "it", "es", "pt", "ru", "ja", "ko" })
        {
            builder = builder.Download($"https://subtitlecat.com/subs/111/movie-{code}.srt", ArabicSrt);
        }

        var client = builder.Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie", Year: 1999));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        // Non-English source + no exact English anchor: orig (1) + first 3 remaining anchors
        // only — NOT all 8 anchors (9 downloads) from the legacy unbounded fallback.
        Assert.Equal(
            [
                origUrl,
                "https://subtitlecat.com/subs/111/movie-fr.srt",
                "https://subtitlecat.com/subs/111/movie-de.srt",
                "https://subtitlecat.com/subs/111/movie-it.srt",
            ],
            client.RequestedDownloadUrls);
        Assert.Equal(4, client.RequestedDownloadUrls.Distinct().Count());
        Assert.Equal([detailUrl], client.RequestedDetailUrls);
    }

    [Fact]
    public async Task MaxResults_LimitsCandidatesTried()
    {
        var client = Builder()
            .Result("1", "Movie 1999 A", "https://subtitlecat.com/subs/1/a.html", sourceLang: "English")
            .Result("2", "Movie 1999 B", "https://subtitlecat.com/subs/2/b.html", sourceLang: "English")
            .Result("3", "Movie 1999 C", "https://subtitlecat.com/subs/3/c.html", sourceLang: "English")
            .Result("4", "Movie 1999 D", "https://subtitlecat.com/subs/4/d.html", sourceLang: "English")
            .DetailPage("https://subtitlecat.com/subs/1/a.html", DetailPageFor("1"))
            .Download(DownloadUrlFor("1"), ArabicSrt)
            .DetailPage("https://subtitlecat.com/subs/2/b.html", DetailPageFor("2"))
            .Download(DownloadUrlFor("2"), ArabicSrt)
            .DetailPage("https://subtitlecat.com/subs/3/c.html", DetailPageFor("3"))
            .Download(DownloadUrlFor("3"), ArabicSrt)
            .Build();
        var service = new SubtitleAcquisitionService(
            null, client, new SubtitleAcquisitionOptions { MaxSubtitlecatResults = 3 });

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie"));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        // Only the top 3 sorted candidates were tried; the 4th result was never fetched.
        Assert.Equal(3, client.RequestedDetailUrls.Count);
    }

    [Fact]
    public void SelectSubtitleStream_PrefersEnglishSdhThenEnglishThenFirstText()
    {
        var streams = new[]
        {
            new SubtitleMediaStream(0, "en", "Forced", IsTextSubtitleStream: false, DeliveryUrl: null),
            new SubtitleMediaStream(1, "fr", "French SDH", IsTextSubtitleStream: true, DeliveryUrl: "/x.srt"),
            new SubtitleMediaStream(2, "en", "English", IsTextSubtitleStream: true, DeliveryUrl: "/e.srt"),
            new SubtitleMediaStream(3, "en", "English SDH", IsTextSubtitleStream: true, DeliveryUrl: "/sdh.srt"),
        };

        Assert.Equal(3, Select(streams)!.Index);

        var noSdh = new[]
        {
            new SubtitleMediaStream(1, "fr", "French", IsTextSubtitleStream: true, DeliveryUrl: null),
            new SubtitleMediaStream(2, "en", "English", IsTextSubtitleStream: true, DeliveryUrl: null),
        };
        Assert.Equal(2, Select(noSdh)!.Index);

        // A non-English track must NOT be accepted when English is wanted
        // (truthful-subtitles contract): only forced/signs/non-English tracks
        // yield no eligible candidate.
        var onlyForeign = new[]
        {
            new SubtitleMediaStream(1, "fr", "French", IsTextSubtitleStream: true, DeliveryUrl: null),
        };
        Assert.Null(Select(onlyForeign));

        // Forced and signs-and-songs English tracks are never preferred.
        var onlyForced = new[]
        {
            new SubtitleMediaStream(1, "en", "English Forced", IsTextSubtitleStream: true, DeliveryUrl: null, IsForced: true),
        };
        Assert.Null(Select(onlyForced));

        Assert.Null(Select(
        [
            new SubtitleMediaStream(0, "en", "Graphic", IsTextSubtitleStream: false, DeliveryUrl: null),
        ]));
    }

    private static SubtitleMediaStream? Select(IEnumerable<SubtitleMediaStream> streams) =>
        JellyfinEmbeddedSubtitleProvider.SelectSubtitleStream(streams);

    // ---- series filters wave 2a: item id + episode-aware acquisition ----

    [Fact]
    public async Task AcquireAsync_PassesItemIdToEmbeddedProvider()
    {
        var embedded = new StubEmbeddedProvider(GoodEnglishSrt);
        var service = new SubtitleAcquisitionService(embedded, null);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest("Movie", ItemId: "item-abc-123"));

        Assert.Equal(SubtitleAcquisitionSource.Embedded, result.Source);
        Assert.Equal("item-abc-123", embedded.LastItemId);
    }

    [Fact]
    public async Task EpisodeRequest_AcceptsSameEpisodeCandidate_RejectsOtherEpisode()
    {
        const string detailUrl = "https://subtitlecat.com/subs/222/ep2.html";
        var client = Builder()
            .Result("111", "Breaking Bad S01E03 720p", "https://subtitlecat.com/subs/111/ep3.html", sourceLang: "English")
            .Result("222", "Breaking Bad S01E02 720p", detailUrl, sourceLang: "English")
            .DetailPage("https://subtitlecat.com/subs/111/ep3.html", DetailPageFor("111"))
            .Download(DownloadUrlFor("111"), AltEnglishSrt)
            .DetailPage(detailUrl, DetailPageFor("222"))
            .Download(DownloadUrlFor("222"), GoodEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Breaking Bad S01E02", Year: 2008, ItemId: "ep-2", SeasonNumber: 1, EpisodeNumber: 2));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(detailUrl, result.SubtitlecatDetailUrl);
        Assert.Equal(GoodEnglishSrt, result.SubtitleText);
        // The different-episode candidate never reached the download stage.
        Assert.Equal([detailUrl], client.RequestedDetailUrls);
        Assert.Equal([DownloadUrlFor("222")], client.RequestedDownloadUrls);
    }

    [Fact]
    public async Task EpisodeRequest_OnlyOtherEpisodeCandidates_ReturnsEmpty()
    {
        var client = Builder()
            .Result("111", "Breaking Bad S01E03 720p", "https://subtitlecat.com/subs/111/ep3.html", sourceLang: "English")
            .DetailPage("https://subtitlecat.com/subs/111/ep3.html", DetailPageFor("111"))
            .Download(DownloadUrlFor("111"), AltEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "Breaking Bad S01E02", SeasonNumber: 1, EpisodeNumber: 2));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Null(result.SubtitleText);
        Assert.Empty(client.RequestedDetailUrls);
    }

    [Fact]
    public async Task EpisodeRequest_UsesSingleQueryPass_NoYearSuffixAndNoBareTitleSecondPass()
    {
        // Even with Year set, an episode request searches ONLY the
        // episode-qualified title (no "title year" first pass, no fallback
        // second pass).
        var fallback = new Dictionary<string, IReadOnlyList<SubtitlecatResult>>
        {
            ["Breaking Bad S01E02"] =
            [
                new SubtitlecatResult("222", "Breaking Bad S01E02 720p", "https://subtitlecat.com/subs/222/ep2.html", "English", 2),
            ],
        };
        var detailPages = new Dictionary<string, string>
        {
            ["https://subtitlecat.com/subs/222/ep2.html"] = DetailPageFor("222"),
        };
        var downloads = new Dictionary<string, string>
        {
            [DownloadUrlFor("222")] = ArabicSrt, // fails the language gate -> no fallback pass
        };
        var client = new StubSubtitlecatClient([], detailPages, downloads, fallback);

        var result = await new SubtitleAcquisitionService(null, client)
            .AcquireAsync(new SubtitleAcquisitionRequest(
                "Breaking Bad S01E02", Year: 2008, SeasonNumber: 1, EpisodeNumber: 2));

        Assert.Equal(["Breaking Bad S01E02"], client.SearchedTitles);
        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
    }

    // ---- wrong-show defenses (2026-12-21: The Bear S01E01 impostor) ----

    private static string SrtTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        var hours = (int)ts.TotalHours;
        return $"{hours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static string EnglishSrtEndingAt(long endMs) =>
        "1\n00:00:01,000 --> 00:00:02,000\nWhat are you doing here with all of them?\n\n" +
        $"2\n00:00:03,000 --> {SrtTime(endMs)}\nI don't know, he said that we were not going to have it.\n\n";

    [Fact]
    public async Task EpisodeRequest_RejectsImpostorSeries_ChoosesGenuineCandidate()
    {
        // Live fixture: "I Kill the Bear S01E01 The Bear ..." (different series,
        // 16 languages) shares all request tokens and the S01E01 marker with
        // "The Bear S01E01"; the genuine release has only 4 languages. The old
        // token-set gate and LangCount sort let the impostor win.
        const string impostorUrl = "https://subtitlecat.com/subs/901/impostor.html";
        const string genuineUrl = "https://subtitlecat.com/subs/902/genuine.html";
        var client = Builder()
            .Result("901", "I Kill the Bear S01E01 The Bear 1080p AMZN WEB-DL DDP5 1 H 264-RAWR",
                impostorUrl, sourceLang: "English", langCount: 16)
            .Result("902", "The.Bear.S01E01.WEBRip.x264-ION10",
                genuineUrl, sourceLang: "English", langCount: 4)
            .DetailPage(impostorUrl, DetailPageFor("901"))
            .Download(DownloadUrlFor("901"), GoodEnglishSrt)
            .DetailPage(genuineUrl, DetailPageFor("902"))
            .Download(DownloadUrlFor("902"), AltEnglishSrt)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "The Bear S01E01", SeasonNumber: 1, EpisodeNumber: 1));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(genuineUrl, result.SubtitlecatDetailUrl);
        Assert.Equal(AltEnglishSrt, result.SubtitleText);
        Assert.Equal([genuineUrl], client.RequestedDetailUrls); // impostor rejected before download
    }

    [Theory]
    [InlineData(0.80)]
    [InlineData(0.70)]
    [InlineData(1.24)]
    [InlineData(1.30)]
    public async Task RuntimeMismatch_RejectsWrongShowSubtitle(double ratio)
    {
        const long runtimeMs = 2_900_000;
        const string detailUrl = "https://subtitlecat.com/subs/321/wrong.html";
        var badText = EnglishSrtEndingAt((long)(runtimeMs * ratio));
        var client = Builder()
            .Result("321", "The Bear S01E01 720p", detailUrl, sourceLang: "English")
            .DetailPage(detailUrl, DetailPageFor("321"))
            .Download(DownloadUrlFor("321"), badText)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "The Bear S01E01", SeasonNumber: 1, EpisodeNumber: 1, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.None, result.Source);
        Assert.Null(result.SubtitleText);
        Assert.Equal([detailUrl], client.RequestedDetailUrls);
    }

    [Theory]
    [InlineData(0.85)]
    [InlineData(0.92)]
    [InlineData(1.00)]
    [InlineData(1.15)]
    public async Task RuntimeMatch_AcceptsGenuineEpisodeSubtitle(double ratio)
    {
        const long runtimeMs = 2_900_000;
        const string detailUrl = "https://subtitlecat.com/subs/322/genuine.html";
        var goodText = EnglishSrtEndingAt((long)(runtimeMs * ratio));
        var client = Builder()
            .Result("322", "The Bear S01E01 720p", detailUrl, sourceLang: "English")
            .DetailPage(detailUrl, DetailPageFor("322"))
            .Download(DownloadUrlFor("322"), goodText)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "The Bear S01E01", SeasonNumber: 1, EpisodeNumber: 1, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(detailUrl, result.SubtitlecatDetailUrl);
        Assert.Equal(goodText, result.SubtitleText);
    }

    [Fact]
    public async Task RuntimeMismatch_FallsThroughToNextCandidate()
    {
        const long runtimeMs = 2_900_000;
        const string badUrl = "https://subtitlecat.com/subs/331/bad.html";
        const string goodUrl = "https://subtitlecat.com/subs/332/good.html";
        var badText = EnglishSrtEndingAt((long)(runtimeMs * 0.80));
        var goodText = EnglishSrtEndingAt((long)(runtimeMs * 0.96));
        var client = Builder()
            .Result("331", "The Bear S01E01 720p", badUrl, sourceLang: "English", langCount: 8)
            .Result("332", "The Bear S01E01 1080p", goodUrl, sourceLang: "English", langCount: 4)
            .DetailPage(badUrl, DetailPageFor("331"))
            .Download(DownloadUrlFor("331"), badText)
            .DetailPage(goodUrl, DetailPageFor("332"))
            .Download(DownloadUrlFor("332"), goodText)
            .Build();
        var service = new SubtitleAcquisitionService(null, client);

        var result = await service.AcquireAsync(new SubtitleAcquisitionRequest(
            "The Bear S01E01", SeasonNumber: 1, EpisodeNumber: 1, RuntimeMs: runtimeMs));

        Assert.Equal(SubtitleAcquisitionSource.Subtitlecat, result.Source);
        Assert.Equal(goodUrl, result.SubtitlecatDetailUrl);
        Assert.Equal(goodText, result.SubtitleText);
        Assert.Equal([badUrl, goodUrl], client.RequestedDetailUrls);
    }
}
