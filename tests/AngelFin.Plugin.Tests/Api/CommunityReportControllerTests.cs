using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Registry;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// PLG-055 dashboard report action end-to-end against a stub registry
/// (HttpMessageHandler): the report reaches the stub with the correct
/// revisionId, and private/local-only mode issues ZERO requests.
/// </summary>
public sealed class CommunityReportControllerTests : IDisposable
{
    private readonly StubCommunityHandler _handler;

    public CommunityReportControllerTests()
    {
        _handler = new StubCommunityHandler();
    }

    public void Dispose()
    {
        AngelFinRuntime.CommunityReportClientFactory = null;
    }

    private void UseStubFactory(HttpStatusCode status, string body, Action<StubCommunityHandler>? configure = null)
    {
        _handler.Responder = _ => (status, body);
        configure?.Invoke(_handler);
        var http = new HttpClient(_handler) { BaseAddress = new Uri("http://registry.test/") };
        AngelFinRuntime.CommunityReportClientFactory = () =>
            new JellyfinCommunityReportClient(http, new DeviceToken { Token = "secret-token" });
    }

    [Fact]
    public async Task ReportCore_ReportReachesStub_WithCorrectRevisionId()
    {
        UseStubFactory(HttpStatusCode.Created,
            """{"reportId":"rpt-9","filterId":"flt-1","revisionId":"rev-9","kind":"wrong-skip","status":"open"}""");

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "wrong-skip",
            occurredAt: "2026-12-11T10:30:00+00:00", note: "skipped the whole first act");

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("rpt-9", outcome.ReportId);
        Assert.Equal("flt-1", outcome.FilterId);
        Assert.Equal("rev-9", outcome.RevisionId);
        Assert.Equal("wrong-skip", outcome.Kind);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/filters/flt-1/report", request.Path);
        Assert.Equal("Bearer secret-token", request.Authorization);

        using var sent = JsonDocument.Parse(request.Body!);
        Assert.Equal("rev-9", sent.RootElement.GetProperty("revisionId").GetString());
        Assert.Equal("wrong-skip", sent.RootElement.GetProperty("kind").GetString());
        Assert.Equal("2026-12-11T10:30:00.0000000+00:00", sent.RootElement.GetProperty("occurredAt").GetString());
    }

    [Fact]
    public async Task ReportCore_PrivateModeIssuesZeroRequests_AndDisclosesInline()
    {
        // Configured factory that returns null = local-only mode (no URL/token).
        AngelFinRuntime.CommunityReportClientFactory = () => null;

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "wrong-skip", occurredAt: "2026-12-11T10:30:00+00:00", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("not configured", outcome.Detail);
        Assert.Contains("local-only", outcome.Detail);
        Assert.Null(outcome.ReportId);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReportCore_NoFactoryAtAll_ZeroRequests()
    {
        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "missed-content", occurredAt: "2026-12-11T10:30:00+00:00", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("not configured", outcome.Detail);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReportCore_InvalidKind_FailsValidation_NoNetwork()
    {
        UseStubFactory(HttpStatusCode.Created, """{"reportId":"rpt-1"}""");

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "other", occurredAt: "2026-12-11T10:30:00+00:00", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("wrong-skip", outcome.Detail);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReportCore_MissingRevisionId_FailsValidation_NoNetwork()
    {
        UseStubFactory(HttpStatusCode.Created, """{"reportId":"rpt-1"}""");

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", revisionId: null, "wrong-skip", occurredAt: "2026-12-11T10:30:00+00:00", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("revisionId", outcome.Detail);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReportCore_BadOccurredAt_FailsValidation_NoNetwork()
    {
        UseStubFactory(HttpStatusCode.Created, """{"reportId":"rpt-1"}""");

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "wrong-skip", occurredAt: "not-a-timestamp", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("occurredAt", outcome.Detail);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ReportCore_RejectedToken_FailsClosed_SingleRequest()
    {
        UseStubFactory(HttpStatusCode.Forbidden,
            """{"error":{"code":"forbidden","message":"token lacks required scope \"report\""}}""");
        JellyfinCommunityReportClient? liveClient = null;
        AngelFinRuntime.CommunityReportClientFactory = () =>
        {
            liveClient ??= new JellyfinCommunityReportClient(
                new HttpClient(_handler) { BaseAddress = new Uri("http://registry.test/") },
                new DeviceToken { Token = "secret-token" });
            return liveClient;
        };

        var outcome = await new AngelFinCommunityController().ReportCore(
            "flt-1", "rev-9", "wrong-skip", occurredAt: "2026-12-11T10:30:00+00:00", note: null);

        Assert.False(outcome.Ok);
        Assert.Contains("403", outcome.Detail);
        Assert.Equal(DeviceTokenState.Invalid, liveClient!.Token!.State);
        Assert.Single(_handler.Requests); // one attempt, no retry loop
    }
}
