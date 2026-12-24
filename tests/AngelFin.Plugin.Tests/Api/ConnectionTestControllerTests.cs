using System.Net;
using System.Net.Http;
using System.Text;
using AngelFin.Plugin.Api;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>Fake remote host: records requests, returns canned responses.</summary>
internal sealed class FakeProbeHandler : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest;
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        return Task.FromResult(Responder(request));
    }
}

public sealed class ConnectionProbeTests
{
    private static HttpConnectionProbe ProbeWith(FakeProbeHandler handler) => new(new HttpClient(handler));

    [Fact]
    public async Task Registry_SendsBearerToken_ToAuthRequiredTokensEndpoint()
    {
        var handler = new FakeProbeHandler();
        var probe = ProbeWith(handler);

        var result = await probe.ProbeAsync(ConnectionTarget.Registry, "https://registry.example.com", "tok123");

        Assert.True(result.Ok);
        // The public filters GET answers 200 to any caller — a valid token is
        // proven against the auth-required /api/auth/tokens endpoint instead.
        Assert.Equal("https://registry.example.com/api/auth/tokens", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer tok123", handler.LastRequest.Headers.Authorization!.ToString());
        Assert.Contains("validated", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_NoToken_ProbesPublicFiltersReachability()
    {
        var handler = new FakeProbeHandler();
        var probe = ProbeWith(handler);

        await probe.ProbeAsync(ConnectionTarget.Registry, "https://registry.example.com", "");

        Assert.Equal("https://registry.example.com/api/registry/v1/filters", handler.LastRequest!.RequestUri!.ToString());
        Assert.Null(handler.LastRequest.Headers.Authorization);
    }

    [Fact]
    public async Task Registry_NoToken_SendsNoAuthHeader()
    {
        var handler = new FakeProbeHandler();
        var probe = ProbeWith(handler);

        await probe.ProbeAsync(ConnectionTarget.Registry, "https://registry.example.com", "");

        Assert.Null(handler.LastRequest!.Headers.Authorization);
    }

    [Fact]
    public async Task Registry_RejectedToken_Reports401_NotOk()
    {
        var probe = ProbeWith(new FakeProbeHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        });

        var result = await probe.ProbeAsync(ConnectionTarget.Registry, "https://registry.example.com", "bad");

        Assert.False(result.Ok);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("401", result.Detail);
    }

    [Fact]
    public async Task JellyfinApi_SendsMediaBrowserTokenHeader()
    {
        var handler = new FakeProbeHandler();
        var probe = ProbeWith(handler);

        var result = await probe.ProbeAsync(ConnectionTarget.JellyfinApi, "http://localhost:8096", "abc");

        Assert.True(result.Ok);
        Assert.Equal("http://localhost:8096/System/Info", handler.LastRequest!.RequestUri!.ToString());
        // Live-verified convention: bare X-Emby-Token 401s on 12.4 — the MediaBrowser form is required.
        Assert.Equal("MediaBrowser Token=\"abc\"", handler.LastRequest.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task JellyfinApi_BadKey_Reports401()
    {
        var probe = ProbeWith(new FakeProbeHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        });

        var result = await probe.ProbeAsync(ConnectionTarget.JellyfinApi, "http://localhost:8096", "nope");

        Assert.False(result.Ok);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("API key", result.Detail);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://x.example.com")]
    public async Task InvalidBaseUrl_FailsWithoutNetworkCall(string baseUrl)
    {
        var handler = new FakeProbeHandler
        {
            Responder = _ => throw new InvalidOperationException("no network call expected")
        };
        var probe = new HttpConnectionProbe(new HttpClient(handler));

        var result = await probe.ProbeAsync(ConnectionTarget.Registry, baseUrl, "");

        Assert.False(result.Ok);
        Assert.Null(result.StatusCode);
        Assert.Contains("absolute http(s)", result.Detail);
    }

    [Fact]
    public async Task UnreachableHost_ReportsConnectionFailed()
    {
        var handler = new FakeProbeHandler
        {
            Responder = _ => throw new HttpRequestException("Connection refused")
        };
        var probe = ProbeWith(handler);

        var result = await probe.ProbeAsync(ConnectionTarget.Registry, "http://127.0.0.1:1", "");

        Assert.False(result.Ok);
        Assert.Contains("Connection failed", result.Detail);
        // Credential material must never leak into the response detail.
        Assert.DoesNotContain("secret", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Result_NeverEchoesCredential()
    {
        var probe = ProbeWith(new FakeProbeHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        });

        var result = await probe.ProbeAsync(ConnectionTarget.Registry, "https://registry.example.com", "sekret-token-value");

        Assert.DoesNotContain("sekret-token-value", result.Detail);
    }
}

public sealed class ConnectionTestControllerTests
{
    private sealed class StubProbe : IConnectionProbe
    {
        public ConnectionTarget? SeenTarget;
        public string? SeenBaseUrl;
        public string? SeenCredential;
        public ConnectionTestResult Result { get; set; } = new() { Target = "Registry", Ok = true, StatusCode = 200, Detail = "HTTP 200 OK." };

        public Task<ConnectionTestResult> ProbeAsync(ConnectionTarget target, string baseUrl, string credential, CancellationToken ct = default)
        {
            SeenTarget = target;
            SeenBaseUrl = baseUrl;
            SeenCredential = credential;
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public async Task TestCore_ParsesTargets_AndDispatchesProbe()
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        var result = await controller.TestCore(new ConnectionTestRequest { Target = "jellyfin", BaseUrl = "http://jf:8096", Credential = "k" }, probe);

        Assert.Equal(ConnectionTarget.JellyfinApi, probe.SeenTarget);
        Assert.Equal("http://jf:8096", probe.SeenBaseUrl);
        Assert.Equal("k", probe.SeenCredential);
        Assert.True(result.Ok);
    }

    [Theory]
    [InlineData("registry")]
    [InlineData("jellyfinApi")]
    public async Task TestCore_AcceptsAllTargets(string target)
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        await controller.TestCore(new ConnectionTestRequest { Target = target, BaseUrl = "http://x" }, probe);

        Assert.NotNull(probe.SeenTarget);
    }

    [Theory]
    [InlineData("ftp://x.example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    public async Task TestCore_NonHttpSchemes_AreRejectedBeforeProbe(string baseUrl)
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        var result = await controller.TestCore(
            new ConnectionTestRequest { Target = "jellyfinApi", BaseUrl = baseUrl, Credential = "k" }, probe);

        Assert.False(result.Ok);
        Assert.Contains("absolute http(s)", result.Detail);
        Assert.Null(probe.SeenBaseUrl); // probe never called
    }

    [Fact]
    public async Task TestCore_UnknownTarget_ReturnsFailureResult()
    {
        var controller = new AngelFinConnectionTestController();

        var result = await controller.TestCore(new ConnectionTestRequest { Target = "wat", BaseUrl = "http://x" });

        Assert.False(result.Ok);
        Assert.Contains("Unknown target", result.Detail);
    }

    [Fact]
    public async Task TestCore_EmptyBaseUrl_FailsWithoutProbe()
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        var result = await controller.TestCore(new ConnectionTestRequest { Target = "jellyfinApi", BaseUrl = "" }, probe);

        Assert.False(result.Ok);
        Assert.Null(probe.SeenTarget);
        Assert.Contains("empty", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestCore_RegistryTarget_UsesHardcodedCommunityUrl_AndDeviceToken()
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        await controller.TestCore(new ConnectionTestRequest
        {
            Target = "registry",
            BaseUrl = "https://request-supplied.example.com",
            Credential = "device-token"
        }, probe);

        Assert.Equal(ConnectionTarget.Registry, probe.SeenTarget);
        Assert.Equal("https://angelfin.media", probe.SeenBaseUrl);
        Assert.Equal(AngelFinPlugin.CommunityRegistryBaseUrl, probe.SeenBaseUrl);
        Assert.Equal("device-token", probe.SeenCredential);
    }

    [Fact]
    public async Task TestCore_RegistryTarget_EmptyBaseUrl_UsesHardcodedCommunityUrl()
    {
        var probe = new StubProbe();
        var controller = new AngelFinConnectionTestController();

        var result = await controller.TestCore(new ConnectionTestRequest
        {
            Target = "registry",
            BaseUrl = "",
            Credential = "device-token"
        }, probe);

        Assert.True(result.Ok);
        Assert.Equal(AngelFinPlugin.CommunityRegistryBaseUrl, probe.SeenBaseUrl);
    }
}
