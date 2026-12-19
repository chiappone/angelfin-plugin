using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Subtitles;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Subtitles;

/// <summary>
/// Series filters wave 2a: JellyfinEmbeddedSubtitleProvider queries
/// /Items?Ids={itemId}&amp;Fields=Path,MediaStreams when an item id is given
/// (episodes and movies), returns null on an empty id lookup with NO title
/// fallback, and keeps the legacy searchTerm+IncludeItemTypes=Movie path
/// byte-identical when itemId is blank.
/// </summary>
public sealed class JellyfinEmbeddedSubtitleProviderTests
{
    private const string SubtitleText =
        "1\n00:00:01,000 --> 00:00:02,000\nThis is a long enough subtitle line for the test.\n\n";

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _responder;

        public RecordingHandler(Func<string, HttpResponseMessage> responder) => _responder = responder;

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            return Task.FromResult(_responder(url));
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage Srt(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };

    private static readonly string ItemsWithSidecarSubtitle =
        """
        {"Items":[{"Id":"ep-123","MediaStreams":[
          {"Type":"Subtitle","Index":2,"Language":"eng","Title":"English","IsTextSubtitleStream":true,"DeliveryUrl":"/Videos/ep-123/sub.srt"}
        ]}]}
        """;

    [Fact]
    public async Task ItemIdProvided_QueriesItemsById_AndFetchesSubtitle()
    {
        var handler = new RecordingHandler(url =>
            url.Contains("Ids=", StringComparison.Ordinal) ? Json(ItemsWithSidecarSubtitle) : Srt(SubtitleText));
        var http = new HttpClient(handler);
        var provider = new JellyfinEmbeddedSubtitleProvider(http, "http://jf.local:8096/", "api-key");

        var result = await provider.ExtractAsync("Breaking Bad S01E02", itemId: "ep-123");

        Assert.NotNull(result);
        Assert.Equal(2, result!.TrackIndex);
        Assert.Equal(
            "http://jf.local:8096/Items?Ids=ep-123&Fields=Path,MediaStreams",
            handler.Requests[0]);
        Assert.Equal("http://jf.local:8096/Videos/ep-123/sub.srt", handler.Requests[1]);
    }

    [Fact]
    public async Task ItemIdProvided_GuidIsUrlEscaped()
    {
        var handler = new RecordingHandler(_ => Json("{\"Items\":[]}"));
        var http = new HttpClient(handler);
        var provider = new JellyfinEmbeddedSubtitleProvider(http, "http://jf.local:8096", "api-key");

        var result = await provider.ExtractAsync("Show S01E01", itemId: "abc/def ghi");

        Assert.Null(result);
        Assert.Equal(
            "http://jf.local:8096/Items?Ids=abc%2Fdef%20ghi&Fields=Path,MediaStreams",
            Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task ItemIdProvided_EmptyResult_ReturnsNull_WithNoTitleSearchFallback()
    {
        var handler = new RecordingHandler(_ => Json("{\"Items\":[]}"));
        var http = new HttpClient(handler);
        var provider = new JellyfinEmbeddedSubtitleProvider(http, "http://jf.local:8096", "api-key");

        var result = await provider.ExtractAsync("Breaking Bad S01E02", itemId: "missing-ep");

        Assert.Null(result);
        Assert.Single(handler.Requests); // no second, title-search request
        Assert.Contains("Ids=missing-ep", handler.Requests[0], StringComparison.Ordinal);
        Assert.DoesNotContain("searchTerm=", handler.Requests[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlankItemId_KeepsLegacyMovieTitleSearchUrl()
    {
        var handler = new RecordingHandler(_ => Json("{\"Items\":[]}"));
        var http = new HttpClient(handler);
        var provider = new JellyfinEmbeddedSubtitleProvider(http, "http://jf.local:8096", "api-key");

        var result = await provider.ExtractAsync("Fight Club");

        Assert.Null(result);
        Assert.Equal(
            "http://jf.local:8096/Items?searchTerm=Fight%20Club&Recursive=true&IncludeItemTypes=Movie&Limit=5&Fields=Path,MediaStreams",
            Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task WhitespaceItemId_KeepsLegacyMovieTitleSearchUrl()
    {
        var handler = new RecordingHandler(_ => Json("{\"Items\":[]}"));
        var http = new HttpClient(handler);
        var provider = new JellyfinEmbeddedSubtitleProvider(http, "http://jf.local:8096", "api-key");

        var result = await provider.ExtractAsync("Fight Club", itemId: "   ");

        Assert.Null(result);
        Assert.Contains("searchTerm=Fight%20Club", Assert.Single(handler.Requests), StringComparison.Ordinal);
    }
}
