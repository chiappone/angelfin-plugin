using System.Net;
using System.Net.Http;
using System.Text.Json;
using AngelFin.Plugin.Telemetry;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// PLG-073 heartbeat reporter: opt-in gate (disabled = ZERO calls), exact body
/// keys, optional jellyfinVersion, and no-op when the installation identity is
/// unavailable.
/// </summary>
public sealed class TelemetryHeartbeatReporterTests
{
    private const string InstallationId = "0123456789abcdef0123456789abcdef";

    private static (TelemetryHeartbeatReporter Reporter, RecordingTelemetryHandler Handler) NewReporter(
        bool enabled = true,
        string? installationId = InstallationId,
        string? version = "0.5.7.0",
        string? jellyfinVersion = null)
    {
        var handler = new RecordingTelemetryHandler();
        var header = new CommunityHeaderHandler(() => installationId, version) { InnerHandler = handler };
        var http = new HttpClient(header) { BaseAddress = new Uri("http://registry.test/") };
        var reporter = new TelemetryHeartbeatReporter(
            http,
            () => enabled,
            () => installationId,
            version,
            jellyfinVersion);
        return (reporter, handler);
    }

    [Fact]
    public async Task DisabledTelemetry_MakesZeroHttpCalls()
    {
        var (reporter, handler) = NewReporter(enabled: false);

        var sent = await reporter.SendAsync();

        Assert.False(sent);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DisabledTelemetry_StartWithImmediateTick_MakesZeroHttpCalls()
    {
        var (reporter, handler) = NewReporter(enabled: false);
        using (reporter)
        {
            reporter.Start(TimeSpan.FromHours(1));
            await Task.Delay(150);
        }

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingInstallationId_MakesZeroHttpCalls()
    {
        var (reporter, handler) = NewReporter(installationId: null);

        var sent = await reporter.SendAsync();

        Assert.False(sent);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EnabledTelemetry_PostsHeartbeatWithExactKeys_AndHeaders()
    {
        var (reporter, handler) = NewReporter();

        var sent = await reporter.SendAsync();

        Assert.True(sent);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/telemetry/heartbeat", request.Path);
        Assert.Equal("background", request.Headers["X-AngelFin-Activity"]);
        Assert.Equal(InstallationId, request.Headers["X-AngelFin-Installation"]);

        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal(InstallationId, root.GetProperty("installationId").GetString());
        Assert.Equal("0.5.7.0", root.GetProperty("pluginVersion").GetString());
        Assert.True(root.GetProperty("telemetryEnabled").GetBoolean());
        Assert.False(root.TryGetProperty("jellyfinVersion", out _));
        Assert.Equal(3, root.EnumerateObject().Count());
    }

    [Fact]
    public async Task EnabledTelemetry_WithJellyfinVersion_IncludesIt()
    {
        var (reporter, handler) = NewReporter(jellyfinVersion: "12.4.0");

        await reporter.SendAsync();

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.Equal("12.4.0", body.RootElement.GetProperty("jellyfinVersion").GetString());
    }

    [Fact]
    public async Task FailedHeartbeat_ReturnsFalse_DoesNotThrow()
    {
        var (reporter, handler) = NewReporter();
        handler.Responder = _ => (HttpStatusCode.ServiceUnavailable, "{}");

        var sent = await reporter.SendAsync();

        Assert.False(sent);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TransportFailure_ReturnsFalse_DoesNotThrow()
    {
        var (reporter, handler) = NewReporter();
        handler.Responder = _ => throw new HttpRequestException("unreachable");

        var sent = await reporter.SendAsync();

        Assert.False(sent);
    }
}
