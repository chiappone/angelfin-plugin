using AngelFin.Plugin.Generation.Subtitles;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

public sealed class SubtitlecatClientTests
{
    [Fact]
    public void BuildDetailUrl_PercentEncodesReservedCharacters()
    {
        var url = SubtitlecatClient.BuildDetailUrl("subs/12345/movie name (2020): the sequel.html");

        Assert.Equal(
            "https://subtitlecat.com/subs/12345/movie%20name%20%282020%29%3A%20the%20sequel.html",
            url);
    }

    [Fact]
    public void BuildDetailUrl_AlreadyEncodedHref_IsNotDoubleEncoded()
    {
        // Live search-result href: subtitlecat already percent-encodes spaces and parens.
        var url = SubtitlecatClient.BuildDetailUrl(
            "subs/1462/The%20AI%20Doc%20Or%20How%20I%20Became%20an%20Apocaloptimist%20%282026%29.html");

        Assert.Equal(
            "https://subtitlecat.com/subs/1462/The%20AI%20Doc%20Or%20How%20I%20Became%20an%20Apocaloptimist%20%282026%29.html",
            url);
        Assert.DoesNotContain("%25", url, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDetailUrl_AlreadyEncodedBrackets_ArePreserved()
    {
        var url = SubtitlecatClient.BuildDetailUrl(
            "subs/1447/The.AI.Doc.2026.AAC-%5BYTS.BZ%5D.html");

        Assert.Equal(
            "https://subtitlecat.com/subs/1447/The.AI.Doc.2026.AAC-%5BYTS.BZ%5D.html",
            url);
        Assert.DoesNotContain("%25", url, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDetailUrl_RawBrackets_AreEncoded()
    {
        var url = SubtitlecatClient.BuildDetailUrl(
            "subs/1447/The.AI.Doc.2026.AAC-[YTS.BZ].html");

        Assert.Equal(
            "https://subtitlecat.com/subs/1447/The.AI.Doc.2026.AAC-%5BYTS.BZ%5D.html",
            url);
    }

    [Fact]
    public void BuildDetailUrl_LiteralPercent_IsEncoded()
    {
        var url = SubtitlecatClient.BuildDetailUrl("subs/1/100% real (2020).html");

        Assert.Equal(
            "https://subtitlecat.com/subs/1/100%25%20real%20%282020%29.html",
            url);
    }

    [Fact]
    public void BuildDetailUrl_HandlesFullUrlsAndKeepsPathStructure()
    {
        var url = SubtitlecatClient.BuildDetailUrl("https://subtitlecat.com/subs/987/the-movie.html");

        Assert.Equal("https://subtitlecat.com/subs/987/the-movie.html", url);
    }

    [Fact]
    public void BuildDetailUrl_FullUrlWithQuery_PreservesQueryAndEscapedPath()
    {
        var url = SubtitlecatClient.BuildDetailUrl(
            "https://subtitlecat.com/subs/987/the%20movie.html?lang=en&x=1");

        Assert.Equal("https://subtitlecat.com/subs/987/the%20movie.html?lang=en&x=1", url);
    }

    [Fact]
    public void LangMatches_AliasTable()
    {
        Assert.True(SubtitlecatClient.LangMatches("en", "english"));
        Assert.True(SubtitlecatClient.LangMatches("ENG", "english"));
        Assert.True(SubtitlecatClient.LangMatches("es-419", "spanish"));
        Assert.True(SubtitlecatClient.LangMatches("zho", "chi"));
        Assert.False(SubtitlecatClient.LangMatches("es", "english"));
    }

    [Fact]
    public void ParseSearchResults_ExtractsIdNameSourceLangAndCount_DedupesById()
    {
        var html = """
            <table>
            <tr><td><a href="subs/111/the-movie.html">The Movie (2019) - English</a></td>
            <td>(translated from English) SIZE91 KB 8 downloads 8 languages</td></tr>
            <tr><td><a href="/subs/111/the-movie.html">The Movie (2019) - English</a></td></tr>
            <tr><td><a href="subs/222/other.html">Other</a></td>
            <td>SIZE10 KB 3 languages</td></tr>
            <tr><td><a href="https://othersite.com/subs/333/x.html">ab</a></td></tr>
            </table>
            """;

        var results = SubtitlecatClient.ParseSearchResults(html);

        Assert.Equal(2, results.Count);
        Assert.Equal("111", results[0].Id);
        Assert.Equal("The Movie (2019) - English", results[0].Name);
        Assert.Equal("English", results[0].SourceLang);
        Assert.Equal(8, results[0].LangCount);
        Assert.Equal("https://subtitlecat.com/subs/111/the-movie.html", results[0].Url);
        Assert.Null(results[1].SourceLang);
        Assert.Equal(3, results[1].LangCount);
    }

    [Fact]
    public void ParseDetailLanguages_AnchorEntries_NoFakeSource_LangFromSpanOrFlagAndAnchorId()
    {
        var html = """
            <div class="sub-single">
              <span><img class="flag" alt="en" src="/flags/en.png"></span>
              <span>English</span>
              <span><a id="download_en" href="/subs/111/the-movie-en.srt">download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="bg" src="/flags/bg.png"></span>
              <span>Bulgarian</span>
              <span><a id="download_bg" href="/subs/111/the-movie-bg.srt">download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="es-419" src="/flags/es.png"></span>
              <a id="download_es-419" href="/subs/111/the-movie-es-419.srt">download</a>
            </div>
            """;

        var languages = SubtitlecatClient.ParseDetailLanguages(html);

        Assert.Equal(3, languages.Count);
        // No translate_from_server_folder reference on the page -> no entry is marked source
        // (the legacy "first .srt anchor is the original" rule was wrong: pages list languages
        // alphabetically, so the first anchor is arbitrary).
        Assert.All(languages, l => Assert.False(l.IsSource));
        Assert.Equal("English", languages[0].Lang);
        Assert.Equal("en", languages[0].LangCode);
        Assert.Equal("Bulgarian", languages[1].Lang);
        Assert.Equal("bg", languages[1].LangCode);
        // Falls back to the flag alt when there is no text span; region code comes from the
        // anchor id download_es-419 (the old URL regex could not capture digits/uppercase).
        Assert.Equal("es-419", languages[2].Lang);
        Assert.Equal("es-419", languages[2].LangCode);
        Assert.All(languages, l => Assert.Contains("/subs/111/the-movie-", l.Url));
    }

    [Fact]
    public void ParseDetailLanguages_LangCodeFallsBackToUrlSuffix_HandlesRegionCodes()
    {
        var html = """
            <div class="sub-single">
              <span>Portuguese</span>
              <a href="/subs/222/movie-pt-BR.srt">download</a>
            </div>
            <div class="sub-single">
              <span>Chinese</span>
              <a href="/subs/222/movie-zh-CN.srt">download</a>
            </div>
            <div class="sub-single">
              <span>Spanish</span>
              <a href="/subs/222/movie-es-419.srt">download</a>
            </div>
            """;

        var languages = SubtitlecatClient.ParseDetailLanguages(html);

        Assert.Equal(3, languages.Count);
        Assert.Equal("Portuguese", languages[0].Lang);
        Assert.Equal("pt-BR", languages[0].LangCode);
        Assert.Equal("Chinese", languages[1].Lang);
        Assert.Equal("zh-CN", languages[1].LangCode);
        Assert.Equal("Spanish", languages[2].Lang);
        Assert.Equal("es-419", languages[2].LangCode);
        Assert.All(languages, l => Assert.False(l.IsSource));
    }

    [Fact]
    public void ParseDetailLanguages_DiscoversOriginalFromTranslateHandler_FirstAndSource()
    {
        var html = """
            <div class="sub-single">
              <span><img src="/assets/flags/fi.png" alt="fi" class="flag"></span>
              <span>Finnish</span>
              <span><a id="download_fi" onclick="log_download(1); show_voting('fi');" href="/subs/1463/The AI Doc Or How I Became an Apocaloptimist (2026)-fi.srt" class="green-link">Download</a>
              <span id="voting_fi"><a href="javascript:void(0)">vote</a></span></span>
            </div>
            <div class="sub-single">
              <span><img src="/assets/flags/gr.png" alt="el" class="flag"></span>
              <span>Greek</span>
              <span><a id="download_el" href="/subs/1463/The AI Doc Or How I Became an Apocaloptimist (2026)-el.srt" class="green-link">Download</a></span>
            </div>
            <div class="sub-single">
              <span><img src="/assets/flags/pt.png" alt="pt" class="flag"></span>
              <span>Portuguese</span>
              <span><a id="download_pt-BR" href="/subs/1463/The AI Doc Or How I Became an Apocaloptimist (2026)-pt-BR.srt" class="green-link">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'The AI Doc Or How I Became an Apocaloptimist (2026)-orig.srt', '/subs/1462/')" class="yellow-link">Translate</button>
            """;

        var languages = SubtitlecatClient.ParseDetailLanguages(html);

        Assert.Equal(4, languages.Count);
        Assert.True(languages[0].IsSource);
        Assert.Equal("Original", languages[0].Lang);
        Assert.Equal(string.Empty, languages[0].LangCode);
        Assert.Equal(
            "https://subtitlecat.com/subs/1462/The%20AI%20Doc%20Or%20How%20I%20Became%20an%20Apocaloptimist%20%282026%29-orig.srt",
            languages[0].Url);

        Assert.All(languages.Skip(1), l => Assert.False(l.IsSource));
        Assert.Equal("Finnish", languages[1].Lang);
        Assert.Equal("fi", languages[1].LangCode);
        Assert.Equal(
            "https://subtitlecat.com/subs/1463/The%20AI%20Doc%20Or%20How%20I%20Became%20an%20Apocaloptimist%20%282026%29-fi.srt",
            languages[1].Url);
        Assert.Equal("Greek", languages[2].Lang);
        Assert.Equal("el", languages[2].LangCode);
        Assert.Equal("Portuguese", languages[3].Lang);
        Assert.Equal("pt-BR", languages[3].LangCode);
    }

    [Fact]
    public void ParseDetailLanguages_DottedOriginalFilename_IsEncodedCorrectly()
    {
        var html = """
            <div class="sub-single">
              <span>Finnish</span>
              <span><a id="download_fi" href="/subs/1538/movie-1538-fi.srt">Download</a></span>
            </div>
            <button id="fi" onclick="translate_from_server_folder('fi', 'The.AI.Doc.Or.How.I.Became.An.Apocaloptimist.2026.720p-orig.srt', '/subs/1538/')" class="yellow-link">Translate</button>
            """;

        var languages = SubtitlecatClient.ParseDetailLanguages(html);

        Assert.Equal(2, languages.Count);
        Assert.True(languages[0].IsSource);
        Assert.Equal(
            "https://subtitlecat.com/subs/1538/The.AI.Doc.Or.How.I.Became.An.Apocaloptimist.2026.720p-orig.srt",
            languages[0].Url);
        Assert.False(languages[1].IsSource);
        Assert.Equal(
            "https://subtitlecat.com/subs/1538/movie-1538-fi.srt",
            languages[1].Url);
    }

    [Fact]
    public async Task SearchAndDetailRequests_SendBrowserUserAgentAndHtmlAccept()
    {
        var handler = new FakeSubtitlecatHandler
        {
            Responder = url => url.Contains("index.php", StringComparison.Ordinal)
                ? "<table><tr><td><a href=\"subs/111/the-movie.html\">The Movie</a></td></tr></table>"
                : "<html></html>"
        };
        var client = new SubtitlecatClient(new HttpClient(handler));

        var results = await client.SearchAsync("The Movie");
        Assert.Single(results);
        await client.GetLanguagesAsync("https://subtitlecat.com/subs/111/the-movie.html");

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.Contains("Mozilla/5.0", r.UserAgent, StringComparison.Ordinal);
            Assert.Contains("text/html", r.Accept, StringComparison.Ordinal);
            Assert.Contains("application/xhtml+xml", r.Accept, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task DownloadSrt_RejectsNonSrtBodies()
    {
        var handler = new FakeSubtitlecatHandler
        {
            Responder = url => url.Contains("good")
                ? ("1\n00:00:01,000 --> 00:00:02,000\nHello there and you know it well beyond the point of no return for all of us here.\n\n" +
                   "2\n00:00:03,000 --> 00:00:04,000\nThat was the one thing they said when we were not there in the first place.\n\n")
                : "<html>not a subtitle</html>"
        };
        var client = new SubtitlecatClient(new HttpClient(handler));

        Assert.Null(await client.DownloadSrtAsync("https://subtitlecat.com/bad.srt"));
        Assert.NotNull(await client.DownloadSrtAsync("https://subtitlecat.com/good.srt"));
    }
}

/// <summary>Fake subtitlecat transport keyed on request URL.</summary>
internal sealed class FakeSubtitlecatHandler : HttpMessageHandler
{
    public List<string> RequestedUrls { get; } = [];

    public List<(string Url, string? UserAgent, string? Accept)> Requests { get; } = [];

    public Func<string, string> Responder { get; set; } = _ => string.Empty;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        RequestedUrls.Add(url);
        var userAgent = request.Headers.TryGetValues("User-Agent", out var ua) ? string.Join(" ", ua) : null;
        var accept = request.Headers.Accept.ToString();
        Requests.Add((url, userAgent, accept));
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(Responder(url))
        });
    }
}
