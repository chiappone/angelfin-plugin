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
    public void BuildDetailUrl_HandlesFullUrlsAndKeepsPathStructure()
    {
        var url = SubtitlecatClient.BuildDetailUrl("https://subtitlecat.com/subs/987/the-movie.html");

        Assert.Equal("https://subtitlecat.com/subs/987/the-movie.html", url);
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
    public void ParseDetailLanguages_FirstSrtIsSource_LangFromSpanOrFlag()
    {
        var html = """
            <div class="sub-single">
              <span><img class="flag" alt="en" src="/flags/en.png"></span>
              <span>English</span>
              <span><a href="/subs/111/the-movie-en.srt">download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="bg" src="/flags/bg.png"></span>
              <span>Bulgarian</span>
              <span><a href="/subs/111/the-movie-bg.srt">download</a></span>
            </div>
            <div class="sub-single">
              <span><img class="flag" alt="es-419" src="/flags/es.png"></span>
              <a href="/subs/111/the-movie-es-419.srt">download</a>
            </div>
            """;

        var languages = SubtitlecatClient.ParseDetailLanguages(html);

        Assert.Equal(3, languages.Count);
        Assert.True(languages[0].IsSource);
        Assert.False(languages[1].IsSource);
        Assert.Equal("English", languages[0].Lang);
        Assert.Equal("en", languages[0].LangCode);
        Assert.Equal("Bulgarian", languages[1].Lang);
        Assert.Equal("bg", languages[1].LangCode);
        // Falls back to the flag alt when there is no text span. LangCode stays empty for
        // "-es-419.srt": the legacy URL regex `-([a-z]{2,3}(?:-[a-z]+)?)\.srt$` cannot
        // capture digits — behavior preserved exactly from the TypeScript reference.
        Assert.Equal("es-419", languages[2].Lang);
        Assert.Equal("", languages[2].LangCode);
        Assert.All(languages, l => Assert.Contains("/subs/111/the-movie-", l.Url));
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

    public Func<string, string> Responder { get; set; } = _ => string.Empty;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestedUrls.Add(request.RequestUri!.ToString());
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(Responder(request.RequestUri.ToString()))
        });
    }
}
