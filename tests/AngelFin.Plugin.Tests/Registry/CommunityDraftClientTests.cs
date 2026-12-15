using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// Stub HttpMessageHandler for the Community draft endpoints (PLG-105):
/// records every request (method, path, headers, body) and answers with a
/// configurable status + body, so envelope parsing, ETag handling and error
/// surfacing are testable without a live registry.
/// </summary>
internal sealed class StubCommunityHandler : HttpMessageHandler
{
    public sealed record SentRequest(
        HttpMethod Method,
        string Path,
        string? Body,
        string? Authorization,
        string? IfNoneMatch);

    public List<SentRequest> Requests { get; } = [];

    /// <summary>Response factory: (request path, request) → (status, body). Throw to simulate transport failure.</summary>
    public Func<HttpRequestMessage, (HttpStatusCode Status, string Body)>? Responder { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        Requests.Add(new SentRequest(
            request.Method,
            request.RequestUri!.PathAndQuery,
            body,
            request.Headers.Authorization?.ToString(),
            request.Headers.IfNoneMatch.FirstOrDefault()?.ToString()));

        if (Responder is null)
        {
            throw new InvalidOperationException("test did not configure a responder");
        }

        var (status, responseBody) = Responder(request);
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        };
        return Task.FromResult(response);
    }
}

public sealed class CommunityDraftClientTests
{
    private const string DraftJson = """{"schemaVersion":1,"work":{"title":"T","year":2020},"entries":[]}""";

    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewClient()
    {
        var handler = new StubCommunityHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    [Fact]
    public async Task IngestDraftAsync_PostsDocumentEnvelope_WithBearerToken_AndParsesResult()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.OK,
            """{"draftId":"d-1","filterId":"flt-1","status":"DRAFT","etag":"W/\"a1\""}""");

        var result = await client.IngestDraftAsync(DraftJson);

        Assert.Equal("d-1", result.DraftId);
        Assert.Equal("flt-1", result.FilterId);
        Assert.Equal("DRAFT", result.Status);
        Assert.Equal("W/\"a1\"", result.ETag);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/ingest", request.Path);
        Assert.Equal("Bearer secret-token", request.Authorization);

        using var body = JsonDocument.Parse(request.Body!);
        Assert.True(body.RootElement.TryGetProperty("document", out var document));
        Assert.Equal(1, document.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("T", document.GetProperty("work").GetProperty("title").GetString());
    }

    [Fact]
    public async Task IngestDraftAsync_ServerError_ThrowsRegistryClientException_WithStatusAndMessage()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.InternalServerError,
            """{"error":{"code":"internal","message":"boom"}}""");

        var ex = await Assert.ThrowsAsync<RegistryClientException>(
            () => client.IngestDraftAsync(DraftJson));

        Assert.Contains("500", ex.Message);
        Assert.Contains("boom", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FetchLatestAsync_ParsesEnvelopeAndETag()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.OK,
            """{"revisionId":"rev-9","revision":9,"etag":"W/\"r9\"","status":"APPROVED","filterId":"flt-1","document":{"schemaVersion":1,"entries":[]}}""");

        var result = await client.FetchLatestAsync("flt-1");

        Assert.False(result.NotModified);
        Assert.Equal("flt-1", result.FilterId);
        Assert.Equal("rev-9", result.RevisionId);
        Assert.Equal(9, result.Revision);
        Assert.Equal("APPROVED", result.Status);
        Assert.Equal("W/\"r9\"", result.ETag);
        Assert.NotNull(result.DocumentJson);
        Assert.Equal(1, JsonDocument.Parse(result.DocumentJson!).RootElement.GetProperty("schemaVersion").GetInt32());

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/registry/v1/filters/flt-1/latest", request.Path);
    }

    [Fact]
    public async Task FetchLatestAsync_CachedEtag_SendsIfNoneMatch_And304ReportsNotModified()
    {
        var (client, handler) = NewClient();

        // First fetch establishes the etag, second gets a 304.
        var calls = 0;
        handler.Responder = _ => ++calls == 1
            ? (HttpStatusCode.OK,
                """{"revisionId":"rev-9","revision":9,"etag":"W/\"r9\"","status":"APPROVED","document":{}}""")
            : (HttpStatusCode.NotModified, string.Empty);

        var first = await client.FetchLatestAsync("flt-1");
        var second = await client.FetchLatestAsync("flt-1", cachedEtag: first.ETag);

        Assert.True(second.NotModified);
        Assert.Equal("W/\"r9\"", second.ETag);
        Assert.Null(second.DocumentJson);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("W/\"r9\"", handler.Requests[1].IfNoneMatch);
    }

    [Fact]
    public async Task FetchLatestAsync_EnvelopeWithoutDocument_ResolvesRevisionDocument()
    {
        var (client, handler) = NewClient();
        handler.Responder = request => request.RequestUri!.PathAndQuery.EndsWith("/latest")
            ? (HttpStatusCode.OK, """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED"}""")
            : (HttpStatusCode.OK,
                """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED","document":{"schemaVersion":1,"entries":[{"startMs":0,"endMs":1}]}}""");

        var result = await client.FetchLatestAsync("flt-1");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/registry/v1/filters/flt-1/revisions/rev-3", handler.Requests[1].Path);
        Assert.NotNull(result.DocumentJson);
        Assert.Contains("entries", result.DocumentJson);
    }

    [Fact]
    public async Task FetchLatestAsync_PointerEtag_RevisionGetIsUnconditional()
    {
        // Live-verified bug: the /latest pointer's etag was reused as If-None-Match
        // on the revision-document GET. The registry's revisions route honors
        // conditional GETs, matched on the SAME revision, and answered 304 —
        // the plugin could never download a document it had never cached.
        var (client, handler) = NewClient();
        handler.Responder = request => request.RequestUri!.PathAndQuery.EndsWith("/latest")
            ? (HttpStatusCode.OK, """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED"}""")
            : (HttpStatusCode.OK,
                """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED","document":{"schemaVersion":1,"entries":[]}}""");

        var result = await client.FetchLatestAsync("flt-1");

        Assert.False(result.NotModified);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(handler.Requests[1].IfNoneMatch);
        Assert.NotNull(result.DocumentJson);
    }

    [Fact]
    public async Task FetchLatestAsync_PointerEtag_CachedCallerEtagStillConditionedOnLatest()
    {
        // The CALLER's cached etag (from the plugin's own store) still conditions
        // the /latest pointer request — only the derived revision GET is unconditional.
        var (client, handler) = NewClient();
        var calls = 0;
        handler.Responder = request =>
        {
            calls++;
            if (request.RequestUri!.PathAndQuery.EndsWith("/latest"))
            {
                return calls == 1
                    ? (HttpStatusCode.OK, """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED"}""")
                    : (HttpStatusCode.NotModified, string.Empty);
            }

            return (HttpStatusCode.OK,
                """{"revisionId":"rev-3","revision":3,"etag":"W/\"r3\"","status":"APPROVED","document":{"schemaVersion":1,"entries":[]}}""");
        };

        await client.FetchLatestAsync("flt-1");
        var second = await client.FetchLatestAsync("flt-1", cachedEtag: @"W/""r3""");

        Assert.True(second.NotModified);
        // Requests: [0] latest (OK pointer), [1] revision document (unconditional),
        // [2] latest re-fetch conditioned with the CALLER's cached etag → 304.
        Assert.Null(handler.Requests[1].IfNoneMatch);
        Assert.Equal(@"W/""r3""", handler.Requests[2].IfNoneMatch);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task PublishFilterAsync_SendsViaPlugin_AndParsesPendingReviewStatus()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created,
            """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"etag":"W/\"p1\"","status":"PENDING_REVIEW"}""");

        var result = await client.PublishFilterAsync(DraftJson);

        Assert.Equal("flt-new", result.FilterId);
        Assert.Equal("rev-1", result.RevisionId);
        Assert.Equal(1, result.Revision);
        Assert.Equal("W/\"p1\"", result.ETag);
        Assert.Equal("PENDING_REVIEW", result.Status);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/filters", request.Path);

        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("plugin", body.RootElement.GetProperty("via").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("document").GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task PublishRevisionAsync_PostsToFilterRevisions_WithViaPlugin()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.OK,
            """{"filterId":"flt-1","revisionId":"rev-5","revision":5,"etag":"W/\"r5\"","status":"PENDING_REVIEW"}""");

        var result = await client.PublishRevisionAsync("flt-1", DraftJson);

        Assert.Equal("flt-1", result.FilterId);
        Assert.Equal("rev-5", result.RevisionId);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/filters/flt-1/revisions", request.Path);

        using var body = JsonDocument.Parse(request.Body!);
        Assert.True(body.RootElement.TryGetProperty("document", out _));
        // §8.1: machine-generated revisions must land PENDING_REVIEW — via:"plugin" required.
        Assert.True(body.RootElement.TryGetProperty("via", out var via));
        Assert.Equal("plugin", via.GetString());
    }

    [Fact]
    public async Task PublishAsync_InvalidDocumentJson_Throws()
    {
        var (client, handler) = NewClient();
        await Assert.ThrowsAnyAsync<JsonException>(() => client.PublishFilterAsync("not-json"));
        await Assert.ThrowsAnyAsync<JsonException>(() => client.IngestDraftAsync("not-json"));
        Assert.Empty(handler.Requests);
    }
}
