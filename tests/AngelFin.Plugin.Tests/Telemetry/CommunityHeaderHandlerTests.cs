using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Telemetry;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// Shared recording handler + request capture for telemetry tests (no real
/// network). Records headers and body of every request the handler chain emits.
/// </summary>
internal sealed class RecordingTelemetryHandler : HttpMessageHandler
{
    public sealed record CapturedRequest(
        HttpMethod Method,
        string Path,
        string? Body,
        IReadOnlyDictionary<string, string> Headers);

    public List<CapturedRequest> Requests { get; } = [];

    /// <summary>Response factory: request → (status, body). Throw to simulate a transport failure.</summary>
    public Func<HttpRequestMessage, (HttpStatusCode Status, string Body)>? Responder { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        Requests.Add(new CapturedRequest(
            request.Method,
            request.RequestUri?.PathAndQuery ?? string.Empty,
            body,
            headers));

        var (status, responseBody) = Responder is null
            ? (HttpStatusCode.OK, "{\"ok\":true}")
            : Responder(request);

        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        });
    }
}

/// <summary>
/// PLG-073 outbound headers: the DelegatingHandler adds
/// X-AngelFin-Installation (always, even with telemetry off),
/// X-AngelFin-Version and X-AngelFin-Activity (background default, user inside
/// a CommunityActivityScope.User() scope, flowing across awaits).
/// </summary>
public sealed class CommunityHeaderHandlerTests
{
    private const string InstallationId = "0123456789abcdef0123456789abcdef";

    private static (HttpClient Http, RecordingTelemetryHandler Handler) NewClient(
        string? installationId = InstallationId, string? version = "0.5.7.0")
    {
        var handler = new RecordingTelemetryHandler();
        var headerHandler = new CommunityHeaderHandler(() => installationId, version)
        {
            InnerHandler = handler
        };
        var http = new HttpClient(headerHandler) { BaseAddress = new Uri("http://registry.test/") };
        return (http, handler);
    }

    [Fact]
    public async Task SendAsync_AddsAllThreeHeaders_DefaultingActivityToBackground()
    {
        var (http, handler) = NewClient();

        using var response = await http.GetAsync("api/registry/v1/filters");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(InstallationId, request.Headers["X-AngelFin-Installation"]);
        Assert.Equal("0.5.7.0", request.Headers["X-AngelFin-Version"]);
        Assert.Equal("background", request.Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public async Task SendAsync_InsideUserScope_SendsUserActivity_ThenReverts()
    {
        var (http, handler) = NewClient();

        using (CommunityActivityScope.User())
        {
            Assert.Equal("user", CommunityActivityScope.CurrentActivity);
            await http.PostAsync("api/registry/v1/telemetry/playback", new StringContent("{}"));
        }

        Assert.Equal("background", CommunityActivityScope.CurrentActivity);
        await http.PostAsync("api/registry/v1/telemetry/playback", new StringContent("{}"));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("user", handler.Requests[0].Headers["X-AngelFin-Activity"]);
        Assert.Equal("background", handler.Requests[1].Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public async Task SendAsync_UserActivity_FlowsAcrossAwaits()
    {
        var (http, handler) = NewClient();
        using var scope = CommunityActivityScope.User();

        async Task FireAsync()
        {
            await Task.Yield();
            using var response = await http.GetAsync("api/registry/v1/filters");
        }

        await FireAsync();

        Assert.Equal("user", Assert.Single(handler.Requests).Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public async Task SendAsync_AsyncFlowDoesNotLeakUserScopeToUnrelatedContexts()
    {
        var (http, handler) = NewClient();

        using (CommunityActivityScope.User())
        {
            await Task.Run(async () =>
            {
                // Inherits the user scope in child async work.
                Assert.Equal("user", CommunityActivityScope.CurrentActivity);
                using var response = await http.GetAsync("api/registry/v1/filters");
            });
        }

        await Task.Run(() =>
        {
            // Parent context restored: background again.
            Assert.Equal("background", CommunityActivityScope.CurrentActivity);
        });

        Assert.Equal("user", Assert.Single(handler.Requests).Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public void ActivityScope_DefaultsToBackground()
    {
        Assert.Equal("background", CommunityActivityScope.CurrentActivity);
    }

    [Fact]
    public async Task SendAsync_MissingInstallationId_OmitsInstallationHeader_StillSendsVersionAndActivity()
    {
        var (http, handler) = NewClient(installationId: null, version: null);

        using var response = await http.GetAsync("api/registry/v1/filters");

        var request = Assert.Single(handler.Requests);
        Assert.False(request.Headers.ContainsKey("X-AngelFin-Installation"));
        Assert.Equal("unknown", request.Headers["X-AngelFin-Version"]);
        Assert.Equal("background", request.Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public async Task SendAsync_InvalidInstallationIdShape_OmitsHeader()
    {
        var (http, handler) = NewClient(installationId: "bad id!");

        using var response = await http.GetAsync("api/registry/v1/filters");

        Assert.False(Assert.Single(handler.Requests).Headers.ContainsKey("X-AngelFin-Installation"));
    }

    [Fact]
    public async Task SendAsync_ProviderThrows_StillSendsVersionAndActivity()
    {
        var handler = new RecordingTelemetryHandler();
        var headerHandler = new CommunityHeaderHandler(() => throw new InvalidOperationException("boom"), "1.2.3")
        {
            InnerHandler = handler
        };
        var http = new HttpClient(headerHandler) { BaseAddress = new Uri("http://registry.test/") };

        using var response = await http.GetAsync("api/registry/v1/filters");

        var request = Assert.Single(handler.Requests);
        Assert.False(request.Headers.ContainsKey("X-AngelFin-Installation"));
        Assert.Equal("1.2.3", request.Headers["X-AngelFin-Version"]);
    }

    [Fact]
    public void TelemetryVersion_Normalize_BlankIsUnknown()
    {
        Assert.Equal("unknown", TelemetryVersion.Normalize(null));
        Assert.Equal("unknown", TelemetryVersion.Normalize("   "));
        Assert.Equal("0.5.7.0", TelemetryVersion.Normalize(" 0.5.7.0 "));
        Assert.False(string.IsNullOrWhiteSpace(TelemetryVersion.GetPluginVersion()));
    }
}
