using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using Xunit;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// UploadEvidenceAsync contract tests: posts <c>{ items: [{ hitStartMs, type?,
/// confidence?, imageBase64 }] }</c> to the registry's evidence endpoint with
/// the bearer token, chunks at the registry's 64-item request cap, sums the
/// returned <c>saved</c>, and surfaces registry errors.
/// </summary>
public sealed class CommunityEvidenceClientTests
{
    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewClient()
    {
        var handler = new StubCommunityHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    private static CommunityEvidenceUploadItem Item(long hitMs, string? type = "sexNudity", double? conf = 0.8) =>
        new(hitMs, type, conf, Convert.ToBase64String([0xFF, 0xD8, 0xFF, (byte)(hitMs % 251)]));

    [Fact]
    public async Task UploadEvidenceAsync_PostsItemsEnvelope_WithBearerToken_AndParsesSaved()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created, """{"revisionId":"rev-1","saved":2}""");

        var result = await client.UploadEvidenceAsync("flt-1", "rev-1",
        [
            Item(60_000, "sexNudity", 0.82),
            Item(325_000, null, null),
        ]);

        Assert.Equal(2, result.Saved);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/filters/flt-1/revisions/rev-1/evidence", request.Path);
        Assert.Equal("Bearer secret-token", request.Authorization);

        using var body = JsonDocument.Parse(request.Body!);
        var items = body.RootElement.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var first = items[0];
        Assert.Equal(60_000, first.GetProperty("hitStartMs").GetInt64());
        Assert.Equal("sexNudity", first.GetProperty("type").GetString());
        Assert.Equal(0.82, first.GetProperty("confidence").GetDouble());
        Assert.Equal(Item(60_000).ImageBase64, first.GetProperty("imageBase64").GetString());

        // Null type/confidence are omitted, not sent as JSON null.
        var second = items[1];
        Assert.False(second.TryGetProperty("type", out _));
        Assert.False(second.TryGetProperty("confidence", out _));
        Assert.Equal(325_000, second.GetProperty("hitStartMs").GetInt64());
    }

    [Fact]
    public async Task UploadEvidenceAsync_MoreThan64Items_ChunksAtRegistryCap_AndSumsSaved()
    {
        var (client, handler) = NewClient();
        handler.Responder = request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            var count = doc.RootElement.GetProperty("items").GetArrayLength();
            return (HttpStatusCode.Created, $$"""{"revisionId":"rev-1","saved":{{count}}}""");
        };
        var items = Enumerable.Range(0, 130).Select(i => Item(i * 4000L)).ToList();

        var result = await client.UploadEvidenceAsync("flt-1", "rev-1", items);

        Assert.Equal(130, result.Saved);
        Assert.Equal(3, handler.Requests.Count);
        var chunkSizes = handler.Requests.Select(r =>
        {
            using var doc = JsonDocument.Parse(r.Body!);
            return doc.RootElement.GetProperty("items").GetArrayLength();
        }).ToArray();
        Assert.Equal([64, 64, 2], chunkSizes);
        Assert.All(handler.Requests, r =>
            Assert.Equal("/api/registry/v1/filters/flt-1/revisions/rev-1/evidence", r.Path));
        Assert.Contains("\"items\"", JellyfinCommunityDraftClient.BuildEvidenceEnvelope([Item(0)]));
    }

    [Fact]
    public async Task UploadEvidenceAsync_ServerError_ThrowsRegistryClientException()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.BadRequest,
            """{"error":{"code":"invalid-state","message":"revision is APPROVED; evidence is only accepted while PENDING_REVIEW"}}""");

        var ex = await Assert.ThrowsAsync<RegistryClientException>(() =>
            client.UploadEvidenceAsync("flt-1", "rev-1", [Item(60_000)]));

        Assert.Contains("400", ex.Message);
        Assert.Contains("PENDING_REVIEW", ex.Message);
    }

    [Fact]
    public async Task UploadEvidenceAsync_RequiresFilterAndRevisionIds()
    {
        var (client, _) = NewClient();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UploadEvidenceAsync("", "rev-1", [Item(0)]));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UploadEvidenceAsync("flt-1", " ", [Item(0)]));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.UploadEvidenceAsync("flt-1", "rev-1", null!));
    }

    [Fact]
    public void BuildEvidenceEnvelope_MovieItem_IsByteIdenticalToPreSeriesEnvelope()
    {
        var item = new CommunityEvidenceUploadItem(
            60_000, "sexNudity", 0.82, Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0x01]));

        var json = JellyfinCommunityDraftClient.BuildEvidenceEnvelope([item]);

        var expected = $$"""{"items":[{"hitStartMs":60000,"type":"sexNudity","confidence":0.82,"imageBase64":"{{item.ImageBase64}}"}]}""";
        Assert.Equal(expected, json);
        Assert.DoesNotContain("seasonNumber", json);
        Assert.DoesNotContain("episodeNumber", json);
    }

    [Fact]
    public void BuildEvidenceEnvelope_EpisodeTaggedItem_CarriesSeasonAndEpisodeNumbers()
    {
        var item = new CommunityEvidenceUploadItem(
            120_000, "violence", 0.74, Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0x02]),
            SeasonNumber: 2, EpisodeNumber: 5);

        var json = JellyfinCommunityDraftClient.BuildEvidenceEnvelope([item]);

        using var body = JsonDocument.Parse(json);
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(120_000, row.GetProperty("hitStartMs").GetInt64());
        Assert.Equal("violence", row.GetProperty("type").GetString());
        Assert.Equal(2, row.GetProperty("seasonNumber").GetInt32());
        Assert.Equal(5, row.GetProperty("episodeNumber").GetInt32());
        Assert.Equal(item.ImageBase64, row.GetProperty("imageBase64").GetString());
    }

    [Fact]
    public void BuildEvidenceEnvelope_PartialCoordinates_OnlyNonNullSideIsWritten()
    {
        var item = new CommunityEvidenceUploadItem(
            0, null, null, Convert.ToBase64String([0xFF, 0xD8]), SeasonNumber: 1);

        using var body = JsonDocument.Parse(JellyfinCommunityDraftClient.BuildEvidenceEnvelope([item]));
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(1, row.GetProperty("seasonNumber").GetInt32());
        Assert.False(row.TryGetProperty("episodeNumber", out _));
        Assert.False(row.TryGetProperty("type", out _));
        Assert.False(row.TryGetProperty("confidence", out _));
    }

    [Fact]
    public async Task UploadEvidenceAsync_EpisodeTaggedItems_PostsCoordinatesOverHttp()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created, """{"revisionId":"rev-2","saved":1}""");

        var item = new CommunityEvidenceUploadItem(
            120_000, "violence", null, Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0x09]),
            SeasonNumber: 1, EpisodeNumber: 2);
        var result = await client.UploadEvidenceAsync("flt-series", "rev-2", [item]);

        Assert.Equal(1, result.Saved);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/filters/flt-series/revisions/rev-2/evidence", request.Path);
        using var body = JsonDocument.Parse(request.Body!);
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(1, row.GetProperty("seasonNumber").GetInt32());
        Assert.Equal(2, row.GetProperty("episodeNumber").GetInt32());
        Assert.Equal(120_000, row.GetProperty("hitStartMs").GetInt64());
    }
}
