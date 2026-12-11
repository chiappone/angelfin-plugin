using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// PLG-055 one-click report client (CommunityDraftClientTests posture): the
/// stub HttpMessageHandler records every request so body shape (§7: exactly
/// revisionId/kind/occurredAt/note), bearer-token header, 401/403 fail-closed
/// token invalidation and single-attempt (no retry) behavior are verifiable
/// without a live registry.
/// </summary>
public sealed class CommunityReportClientTests
{
    private static (JellyfinCommunityReportClient Client, StubCommunityHandler Handler) NewClient(
        bool anonymous = false, DeviceToken? token = null)
    {
        var handler = new StubCommunityHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        var client = new JellyfinCommunityReportClient(
            http, anonymous ? null : token ?? new DeviceToken { Token = "secret-token" });
        return (client, handler);
    }

    private static CommunityReportRequest SampleRequest(
        string revisionId = "rev-9", string kind = CommunityReportKinds.WrongSkip, string? note = "skipped the whole first act") =>
        new("flt-1", revisionId, kind, new DateTimeOffset(2026, 12, 11, 10, 30, 0, TimeSpan.Zero), note);

    [Fact]
    public async Task ReportAsync_PostsMinimalBody_WithBearerToken_AndParsesReportId()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created,
            """{"reportId":"rpt-1","filterId":"flt-1","revisionId":"rev-9","kind":"wrong-skip","status":"open"}""");

        var result = await client.ReportAsync(SampleRequest());

        Assert.True(result.Ok, result.Detail);
        Assert.Equal("rpt-1", result.ReportId);
        Assert.Equal("flt-1", result.FilterId);
        Assert.Equal("rev-9", result.RevisionId);
        Assert.Equal("wrong-skip", result.Kind);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/filters/flt-1/report", request.Path);
        Assert.Equal("Bearer secret-token", request.Authorization);

        // §7: the body is exactly { revisionId, kind, occurredAt, note } — no
        // media, subtitle, frame or credential fields are ever sent.
        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal("rev-9", root.GetProperty("revisionId").GetString());
        Assert.Equal("wrong-skip", root.GetProperty("kind").GetString());
        Assert.Equal("2026-12-11T10:30:00.0000000+00:00", root.GetProperty("occurredAt").GetString());
        Assert.Equal("skipped the whole first act", root.GetProperty("note").GetString());
    }

    [Fact]
    public async Task ReportAsync_NoteOmitted_SendsThreeFieldBody()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created, """{"reportId":"rpt-2"}""");

        await client.ReportAsync(SampleRequest(note: null));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.False(body.RootElement.TryGetProperty("note", out _));
    }

    [Fact]
    public async Task ReportAsync_InvalidKind_Throws_NoRequest()
    {
        var (client, handler) = NewClient();
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.ReportAsync(SampleRequest(kind: "other")));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_MissingToken_FailsClosed_BeforeAnyRequest()
    {
        var (client, handler) = NewClient(anonymous: true);

        var ex = await Assert.ThrowsAsync<DeviceTokenUnauthorizedException>(
            () => client.ReportAsync(SampleRequest()));

        Assert.Contains("fail closed", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_InvalidTokenState_FailsClosed_BeforeAnyRequest()
    {
        var (client, handler) = NewClient(
            token: new DeviceToken { Token = "secret-token", State = DeviceTokenState.Invalid });

        await Assert.ThrowsAsync<DeviceTokenUnauthorizedException>(
            () => client.ReportAsync(SampleRequest()));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_Forbidden_MarksTokenInvalid_NoRetry()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Forbidden,
            """{"error":{"code":"forbidden","message":"token lacks required scope \"report\""}}""");

        var result = await client.ReportAsync(SampleRequest());

        Assert.False(result.Ok);
        Assert.Contains("403", result.Detail);
        Assert.Contains("not retried", result.Detail);
        Assert.NotNull(result.InvalidatedToken);
        Assert.Equal(DeviceTokenState.Invalid, result.InvalidatedToken!.State);
        Assert.Equal(DeviceTokenState.Invalid, client.Token!.State);

        // Exactly ONE request — fail closed, no retry loop.
        Assert.Single(handler.Requests);

        // A follow-up report on the same client is refused before the network.
        var followUp = await Assert.ThrowsAsync<DeviceTokenUnauthorizedException>(
            () => client.ReportAsync(SampleRequest(revisionId: "rev-10")));
        Assert.Contains("fail closed", followUp.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_Unauthorized_MarksTokenInvalid()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Unauthorized,
            """{"error":{"code":"unauthorized","message":"invalid or revoked token"}}""");

        var result = await client.ReportAsync(SampleRequest());

        Assert.False(result.Ok);
        Assert.Equal(DeviceTokenState.Invalid, client.Token!.State);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_ServerError_ReturnsFailedResult_WithRegistryMessage()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.InternalServerError,
            """{"error":{"code":"internal","message":"boom"}}""");

        var result = await client.ReportAsync(SampleRequest());

        Assert.False(result.Ok);
        Assert.Contains("500", result.Detail);
        Assert.Contains("boom", result.Detail);
        Assert.Null(result.InvalidatedToken);
        Assert.Equal(DeviceTokenState.Valid, client.Token!.State);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReportAsync_MissedContentKind_PostsVerbatim()
    {
        var (client, handler) = NewClient();
        handler.Responder = _ => (HttpStatusCode.Created, """{"reportId":"rpt-3"}""");

        var result = await client.ReportAsync(
            SampleRequest(revisionId: "rev-4", kind: CommunityReportKinds.MissedContent, note: null));

        Assert.True(result.Ok, result.Detail);
        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.Equal("missed-content", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal("rev-4", body.RootElement.GetProperty("revisionId").GetString());
    }
}
