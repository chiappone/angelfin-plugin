using System.Net;
using System.Net.Http;
using System.Text.Json;
using AngelFin.Plugin.Telemetry;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// PLG-073 filtered-playback reporter: opt-in gate (telemetry off = ZERO HTTP
/// calls), exact JSON body keys, batching max 50, sessionKey dedupe, and
/// failure tolerance (never throws, events retained).
/// </summary>
public sealed class FilteredPlaybackReporterTests
{
    private const string InstallationId = "0123456789abcdef0123456789abcdef";

    private static (FilteredPlaybackReporter Reporter, RecordingTelemetryHandler Handler, HttpClient Http) NewReporter(
        bool enabled = true, string? installationId = InstallationId, string? version = "0.5.7.0")
    {
        var handler = new RecordingTelemetryHandler();
        var header = new CommunityHeaderHandler(() => installationId, version) { InnerHandler = handler };
        var http = new HttpClient(header) { BaseAddress = new Uri("http://registry.test/") };
        var reporter = new FilteredPlaybackReporter(
            http,
            () => enabled,
            () => installationId,
            version,
            flushInterval: null);
        return (reporter, handler, http);
    }

    private static FilteredPlaybackEvent SampleEvent(
        string sessionKey = "pb_session1", string sessionId = "sess-1", Guid? itemId = null) =>
        new()
        {
            SessionKey = sessionKey,
            WorkTmdbId = 603,
            FilterId = "flt_test_2020",
            RevisionId = "rev_1",
            MediaType = "movie",
            ReportOnly = false,
            MuteIntervals = 3,
            SkipIntervals = 2,
            PlanEntries = 5,
            StartedAtUtc = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero)
        };

    [Fact]
    public async Task DisabledTelemetry_RecordAndFlush_MakesZeroHttpCalls()
    {
        var (reporter, handler, _) = NewReporter(enabled: false);

        reporter.Record(SampleEvent());
        await reporter.FlushAsync();

        Assert.Empty(handler.Requests);
        Assert.Equal(0, reporter.PendingCount);
    }

    [Fact]
    public async Task MissingInstallationId_MakesZeroHttpCalls()
    {
        var (reporter, handler, _) = NewReporter(installationId: null);

        reporter.Record(SampleEvent());
        await reporter.FlushAsync();

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RecordThenFlush_PostsExactEnvelopeAndEventKeys()
    {
        var (reporter, handler, _) = NewReporter();

        reporter.Record(SampleEvent());
        await reporter.FlushAsync();

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/registry/v1/telemetry/playback", request.Path);
        Assert.Equal(InstallationId, request.Headers["X-AngelFin-Installation"]);
        Assert.Equal("0.5.7.0", request.Headers["X-AngelFin-Version"]);
        Assert.Equal("background", request.Headers["X-AngelFin-Activity"]);

        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal(InstallationId, root.GetProperty("installationId").GetString());
        Assert.Equal("0.5.7.0", root.GetProperty("pluginVersion").GetString());
        Assert.Equal(3, root.EnumerateObject().Count());

        var events = root.GetProperty("events");
        Assert.Equal(1, events.GetArrayLength());
        var evt = events[0];
        Assert.Equal("pb_session1", evt.GetProperty("sessionKey").GetString());
        Assert.Equal(603, evt.GetProperty("workTmdbId").GetInt32());
        Assert.Equal("flt_test_2020", evt.GetProperty("filterId").GetString());
        Assert.Equal("rev_1", evt.GetProperty("revisionId").GetString());
        Assert.Equal("movie", evt.GetProperty("mediaType").GetString());
        Assert.False(evt.GetProperty("reportOnly").GetBoolean());
        Assert.Equal(3, evt.GetProperty("muteIntervals").GetInt32());
        Assert.Equal(2, evt.GetProperty("skipIntervals").GetInt32());
        Assert.Equal(5, evt.GetProperty("planEntries").GetInt32());
        Assert.Equal("2026-12-31T10:00:00.000Z", evt.GetProperty("startedAt").GetString());
    }

    [Fact]
    public async Task Record_NullFilterAndRevision_OmitsOptionalKeys()
    {
        var (reporter, handler, _) = NewReporter();

        reporter.Record(new FilteredPlaybackEvent
        {
            SessionKey = "pb_optional",
            WorkTmdbId = 99,
            ReportOnly = true,
            MuteIntervals = 0,
            SkipIntervals = 1,
            PlanEntries = 1,
            StartedAtUtc = new DateTimeOffset(2026, 12, 31, 11, 0, 0, TimeSpan.Zero)
        });
        await reporter.FlushAsync();

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var evt = body.RootElement.GetProperty("events")[0];
        Assert.False(evt.TryGetProperty("filterId", out _));
        Assert.False(evt.TryGetProperty("revisionId", out _));
        Assert.Equal(8, evt.EnumerateObject().Count());
        Assert.True(evt.GetProperty("reportOnly").GetBoolean());
    }

    [Fact]
    public async Task DuplicateSessionKey_IsDeduped()
    {
        var (reporter, handler, _) = NewReporter();

        reporter.Record(SampleEvent(sessionKey: "pb_dup"));
        reporter.Record(SampleEvent(sessionKey: "pb_dup"));
        await reporter.FlushAsync();
        reporter.Record(SampleEvent(sessionKey: "pb_dup"));
        await reporter.FlushAsync();

        var request = Assert.Single(handler.Requests);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(1, body.RootElement.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task Record_BatchesAtMostFiftyPerRequest()
    {
        var (reporter, handler, _) = NewReporter();

        for (var i = 0; i < 55; i++)
        {
            reporter.Record(SampleEvent(sessionKey: $"pb_batch_{i}"));
        }

        await reporter.FlushAsync();

        Assert.Equal(2, handler.Requests.Count);
        using (var first = JsonDocument.Parse(handler.Requests[0].Body!))
        {
            Assert.Equal(50, first.RootElement.GetProperty("events").GetArrayLength());
        }

        using (var second = JsonDocument.Parse(handler.Requests[1].Body!))
        {
            Assert.Equal(5, second.RootElement.GetProperty("events").GetArrayLength());
        }
    }

    [Fact]
    public async Task FailedRequest_DoesNotThrow_AndRetainsEventsForRetry()
    {
        var (reporter, handler, _) = NewReporter();
        handler.Responder = _ => (HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}");

        reporter.Record(SampleEvent(sessionKey: "pb_retry"));
        await reporter.FlushAsync();

        Assert.Single(handler.Requests);
        Assert.Equal(1, reporter.PendingCount);

        handler.Responder = _ => (HttpStatusCode.OK, "{\"ok\":true}");
        await reporter.FlushAsync();

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(0, reporter.PendingCount);
    }

    [Fact]
    public async Task TransportFailure_DoesNotThrow_AndRetainsEvents()
    {
        var (reporter, handler, _) = NewReporter();
        handler.Responder = _ => throw new HttpRequestException("connection refused");

        reporter.Record(SampleEvent(sessionKey: "pb_transport"));
        await reporter.FlushAsync();

        Assert.Single(handler.Requests);
        Assert.Equal(1, reporter.PendingCount);
    }

    [Fact]
    public void Record_NeverThrows_OnNullEvent()
    {
        var (reporter, _, _) = NewReporter();

        var ex = Record.Exception(() => reporter.Record(null!));
        Assert.Null(ex);
    }

    [Fact]
    public void BuildSessionKey_IsStablePerSessionItemAndStart()
    {
        var itemId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var start = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        var key = FilteredPlaybackEvent.BuildSessionKey("sess-1", itemId, start);
        Assert.Equal(key, FilteredPlaybackEvent.BuildSessionKey("sess-1", itemId, start));
        Assert.NotEqual(key, FilteredPlaybackEvent.BuildSessionKey("sess-2", itemId, start));
        Assert.NotEqual(key, FilteredPlaybackEvent.BuildSessionKey("sess-1", itemId, start.AddSeconds(1)));
        Assert.True(key.Length <= 128);
        Assert.StartsWith("pb_", key);
    }

    [Fact]
    public async Task FlushPinsBackgroundActivity_EvenInsideUserScope()
    {
        var (reporter, handler, _) = NewReporter();
        reporter.Record(SampleEvent(sessionKey: "pb_activity"));

        using (CommunityActivityScope.User())
        {
            await reporter.FlushAsync();
        }

        Assert.Equal("background", Assert.Single(handler.Requests).Headers["X-AngelFin-Activity"]);
    }

    [Fact]
    public async Task BoundedQueue_DropsOverflow_ButKeepsDedupe()
    {
        var (reporter, handler, _) = NewReporter();

        for (var i = 0; i < FilteredPlaybackReporter.MaxQueuedEvents + 10; i++)
        {
            reporter.Record(SampleEvent(sessionKey: $"pb_q_{i}"));
        }

        Assert.Equal(FilteredPlaybackReporter.MaxQueuedEvents, reporter.PendingCount);

        await reporter.FlushAsync();
        Assert.Equal(FilteredPlaybackReporter.MaxQueuedEvents / FilteredPlaybackReporter.MaxBatchEvents,
            handler.Requests.Count);
    }
}
