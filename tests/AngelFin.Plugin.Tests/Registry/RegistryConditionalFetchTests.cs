using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// Fake clock for cache-age/freshness tests (PLG-054) — same ITimeProvider pattern as the
/// Playback/Execution fake-clock tests.
/// </summary>
internal sealed class FreshnessFakeTimeProvider : ITimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
}

/// <summary>
/// HttpContent whose body throws if it is ever read — proves the 304 path performs no
/// body download.
/// </summary>
internal sealed class ThrowingHttpContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        throw new InvalidOperationException("304 response body must never be read");

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return true;
    }
}

/// <summary>
/// Stub registry handler for conditional revision fetches (PLG-054): answers 200 with an
/// ETag unless the request's If-None-Match matches the stored etag, in which case it
/// answers 304 with a body that throws if read. Records every request's If-None-Match.
/// </summary>
internal sealed class ConditionalRevisionHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string?> SentIfNoneMatch { get; } = new();

    /// <summary>Quoted etag the server knows for the revision (null = no etag ever served).</summary>
    public string? StoredEtag { get; set; } = "\"etag-v1\"";

    /// <summary>Revision status served in the 200 envelope.</summary>
    public string RevisionStatus { get; set; } = "APPROVED";

    public int NotModifiedResponses { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var inbound = request.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
        SentIfNoneMatch.Add(inbound);

        if (StoredEtag is not null && inbound == StoredEtag)
        {
            NotModifiedResponses++;
            var notModified = new HttpResponseMessage(HttpStatusCode.NotModified)
            {
                Content = new ThrowingHttpContent()
            };
            notModified.Headers.ETag = new EntityTagHeaderValue(StoredEtag);
            return Task.FromResult(notModified);
        }

        var document = $$"""{"schemaVersion":1,"filterId":"flt_01","revisionId":"rev_01","edition":{"runtimeMs":7200000},"entries":[]}""";
        var etagProperty = StoredEtag is null ? string.Empty : $",\"etag\":{JsonSerializer.Serialize(StoredEtag)}";
        var body = $$"""{"status":"{{RevisionStatus}}","revisionId":"rev_01","revision":1{{etagProperty}},"document":{{document}}}""";
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (StoredEtag is not null)
        {
            response.Headers.ETag = new EntityTagHeaderValue(StoredEtag);
        }

        return Task.FromResult(response);
    }
}

public sealed class RegistryConditionalFetchTests : IDisposable
{
    private readonly string _cacheDir;
    private readonly FreshnessFakeTimeProvider _time = new();

    public RegistryConditionalFetchTests()
    {
        _cacheDir = Path.Combine(Path.GetTempPath(), "angelfin-registry-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_cacheDir))
        {
            Directory.Delete(_cacheDir, recursive: true);
        }
    }

    private FilterCache CreateCache(TimeSpan? ttl = null) =>
        new(_cacheDir, ttl, NullLogger.Instance);

    private static string MatchesPayload(
        params (string tmdb, string filterId, string revisionId, long runtimeMs, string label, string? status)[] results)
    {
        var entries = string.Join(",", results.Select(r =>
            $$"""
            {"tmdbId":"{{r.tmdb}}","filterId":"{{r.filterId}}","revisionId":"{{r.revisionId}}","runtimeMs":{{r.runtimeMs}},"editionLabel":"{{r.label}}","status":{{(r.status is null ? "null" : $"\"{r.status}\"")}}}
            """));
        return $$"""{"results":[{{entries}}]}""";
    }

    private static RegistryMatchService CreateMatchService(
        HttpMessageHandler handler, FilterCache? cache = null) =>
        new(
            new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") }),
            cache: cache,
            time: new FreshnessFakeTimeProvider());

    // ---- Deliverable 1: conditional fetch (If-None-Match / 304) ----

    [Fact]
    public async Task FetchRevision_CachedEtag_SendsIfNoneMatch_Maps304WithoutBodyDownload()
    {
        var handler = new ConditionalRevisionHandler();
        var client = new JellyfinCommunityRegistryClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });

        var result = await client.FetchRevisionAsync("flt_01", "rev_01", "\"etag-v1\"");

        var request = handler.Requests.Single();
        Assert.Contains("/api/registry/v1/filters/flt_01/revisions/rev_01", request.RequestUri!.ToString());
        Assert.Equal("\"etag-v1\"", request.Headers.IfNoneMatch.Single().Tag);
        Assert.True(result.NotModified);
        Assert.Null(result.DocumentJson); // no body downloaded
        Assert.Equal("\"etag-v1\"", result.ETag);
        Assert.False(RegistryRevisionStatus.IsRevoked(result.Status));
    }

    [Fact]
    public async Task FetchRevision_NoCachedEtag_SendsNoIfNoneMatch_ReadsBody()
    {
        var handler = new ConditionalRevisionHandler();
        var client = new JellyfinCommunityRegistryClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });

        var result = await client.FetchRevisionAsync("flt_01", "rev_01");

        var request = handler.Requests.Single();
        Assert.Empty(request.Headers.IfNoneMatch);
        Assert.False(result.NotModified);
        Assert.Equal("APPROVED", result.Status);
        Assert.Equal("\"etag-v1\"", result.ETag);
        Assert.Contains("schemaVersion", result.DocumentJson);
    }

    // ---- Deliverable 3: freshness from cache age ----

    [Fact]
    public async Task ResolveRevision_304_UsesCachedDocument_ReportsStaleFreshness()
    {
        var handler = new ConditionalRevisionHandler();
        var cache = CreateCache(ttl: TimeSpan.FromHours(1));
        var doc = JsonSerializer.Deserialize<FilterDocument>("""
            {"schemaVersion":1,"filterId":"flt_01","revisionId":"rev_01","edition":{"runtimeMs":7200000},"entries":[]}
            """)!;
        cache.Put(doc, "flt_01", "rev_01", etag: "\"etag-v1\"", cachedAtUtc: _time.UtcNow.AddHours(-2));
        var service = CreateMatchService(handler, cache);

        var resolution = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.True(resolution.NotModified);
        Assert.True(handler.NotModifiedResponses == 1);
        Assert.Null(resolution.DocumentJson);
        Assert.Equal(RegistryFreshness.Stale, resolution.Freshness); // cache age 2h > 1h TTL
        Assert.Equal(TimeSpan.FromHours(2), resolution.CacheAge);
        Assert.False(resolution.Revoked);
    }

    [Fact]
    public async Task ResolveRevision_304_WithinTtl_ReportsFresh()
    {
        var handler = new ConditionalRevisionHandler();
        var cache = CreateCache(ttl: TimeSpan.FromHours(1));
        var doc = JsonSerializer.Deserialize<FilterDocument>("""
            {"schemaVersion":1,"filterId":"flt_01","revisionId":"rev_01","edition":{"runtimeMs":7200000},"entries":[]}
            """)!;
        cache.Put(doc, "flt_01", "rev_01", etag: "\"etag-v1\"", cachedAtUtc: _time.UtcNow.AddMinutes(-10));
        var service = CreateMatchService(handler, cache);

        var resolution = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.True(resolution.NotModified);
        Assert.Equal(RegistryFreshness.Fresh, resolution.Freshness);
        Assert.Equal(TimeSpan.FromMinutes(10), resolution.CacheAge);
    }

    [Fact]
    public async Task ResolveRevision_NoCacheEntry_FetchesAndCachesFresh()
    {
        var handler = new ConditionalRevisionHandler();
        var service = CreateMatchService(handler, CreateCache());

        var resolution = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.False(resolution.NotModified);
        Assert.Equal(RegistryFreshness.Fresh, resolution.Freshness); // just fetched and cached
        Assert.Null(resolution.Error);
    }

    // ---- Deliverable 1 (loop): fetched etag is stored by the cache and reused ----

    [Fact]
    public async Task ResolveRevision_StoresEtag_SecondResolveIsConditional()
    {
        var handler = new ConditionalRevisionHandler();
        var cache = CreateCache(ttl: TimeSpan.FromHours(1));
        var service = CreateMatchService(handler, cache);

        var first = await service.ResolveRevisionAsync("flt_01", "rev_01");
        Assert.False(first.NotModified);
        Assert.Equal("\"etag-v1\"", first.ETag);

        var entry = cache.Get("flt_01", "rev_01", _time.UtcNow);
        Assert.NotNull(entry);
        Assert.Equal("\"etag-v1\"", entry!.ETag); // the cache stored the served etag

        _time.UtcNow = _time.UtcNow.AddHours(2); // past the TTL → re-resolve
        var second = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.Equal(2, handler.Requests.Count);
        Assert.True(second.NotModified);
        Assert.Null(second.DocumentJson);
        Assert.Equal(1, handler.NotModifiedResponses);
        Assert.Equal("\"etag-v1\"", handler.SentIfNoneMatch.Last()); // stored etag was passed as If-None-Match
    }

    // ---- Deliverable 2: REVOKED revisions are never selected ----

    [Fact]
    public async Task ResolveRevision_RevokedStatus_DeselectedAndNeverCached()
    {
        var handler = new ConditionalRevisionHandler { RevisionStatus = "REVOKED" };
        var cache = CreateCache();
        var service = CreateMatchService(handler, cache);

        var resolution = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.True(resolution.Revoked);
        Assert.True(resolution.RevokedDeselected);
        Assert.Equal("REVOKED", resolution.Status);
        Assert.Null(resolution.DocumentJson); // never bound for playback
        Assert.Null(cache.Get("flt_01", "rev_01", _time.UtcNow)); // revoked revision is not cached
        Assert.Equal(RegistryFreshness.Unknown, resolution.Freshness);
    }

    [Fact]
    public async Task FindMatches_RevokedCandidate_Deselected_FallsBackToNextBest()
    {
        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload(
                ("tmdb-1", "flt-revoked", "rev-revoked", 7_200_000, "theatrical", "REVOKED"),
                ("tmdb-1", "flt-good", "rev-good", 7_200_000 + 61_000, "theatrical", "APPROVED"))
        };
        var service = CreateMatchService(handler);

        var results = await service.FindMatchesAsync(new[]
        {
            new MatchQueryItem { ItemGuid = "guid-1", TmdbId = "tmdb-1", LocalRuntimeMs = 7_200_000 }
        });

        var result = results.Single();
        Assert.True(result.RevokedDeselected);
        Assert.Equal("flt-good", result.FilterId); // fell back to the non-revoked candidate
        Assert.Equal("rev-good", result.RevisionId);
        Assert.Equal(MatchOutcome.Unconfirmed, result.Outcome);
    }

    [Fact]
    public async Task FindMatches_AllCandidatesRevoked_Incompatible_NoCrash()
    {
        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload(
                ("tmdb-1", "flt-revoked", "rev-revoked", 7_200_000, "theatrical", "REVOKED"))
        };
        var service = CreateMatchService(handler);

        var results = await service.FindMatchesAsync(new[]
        {
            new MatchQueryItem { ItemGuid = "guid-1", TmdbId = "tmdb-1", LocalRuntimeMs = 7_200_000 }
        });

        var result = results.Single();
        Assert.True(result.RevokedDeselected);
        Assert.Equal(MatchOutcome.Incompatible, result.Outcome);
        Assert.Null(result.RevisionId); // no revoked revision is ever bound
        Assert.Null(result.Error);
    }

    // ---- Deliverable 3: freshness flag on the match result model ----

    [Fact]
    public async Task FindMatches_ReportsFreshnessFromCacheAge()
    {
        var cache = CreateCache(ttl: TimeSpan.FromHours(1));
        var doc = JsonSerializer.Deserialize<FilterDocument>("""
            {"schemaVersion":1,"filterId":"flt-1","revisionId":"rev-1","edition":{"runtimeMs":7200000},"entries":[]}
            """)!;
        cache.Put(doc, "flt-1", "rev-1", etag: "\"etag-1\"", cachedAtUtc: _time.UtcNow.AddMinutes(-90));

        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload(
                ("tmdb-1", "flt-1", "rev-1", 7_200_000, "theatrical", "APPROVED"),
                ("tmdb-2", "flt-2", "rev-2", 7_200_000, "theatrical", "APPROVED"))
        };
        var service = CreateMatchService(handler, cache);

        var results = await service.FindMatchesAsync(new[]
        {
            new MatchQueryItem { ItemGuid = "guid-1", TmdbId = "tmdb-1", LocalRuntimeMs = 7_200_000 },
            new MatchQueryItem { ItemGuid = "guid-2", TmdbId = "tmdb-2", LocalRuntimeMs = 7_200_000 }
        });

        var stale = results.Single(r => r.ItemGuid == "guid-1");
        Assert.Equal(RegistryFreshness.Stale, stale.Freshness); // cache age 90m > 1h TTL
        Assert.Equal(TimeSpan.FromMinutes(90), stale.CacheAge);

        var unknown = results.Single(r => r.ItemGuid == "guid-2");
        Assert.Equal(RegistryFreshness.Unknown, unknown.Freshness); // no cache entry for flt-2/rev-2
        Assert.Null(unknown.CacheAge);
    }

    [Fact]
    public async Task ResolveRevision_LocalOnly_PerformsZeroRequests()
    {
        var handler = new ConditionalRevisionHandler();
        var cache = CreateCache();
        var doc = JsonSerializer.Deserialize<FilterDocument>("""
            {"schemaVersion":1,"filterId":"flt_01","revisionId":"rev_01","edition":{"runtimeMs":7200000},"entries":[]}
            """)!;
        cache.Put(doc, "flt_01", "rev_01", etag: "\"etag-v1\"");
        var service = new RegistryMatchService(
            new JellyfinCommunityRegistryClient(new HttpClient(handler)),
            PrivacyMode.LocalOnly,
            cache: cache,
            time: _time);

        var resolution = await service.ResolveRevisionAsync("flt_01", "rev_01");

        Assert.Empty(handler.Requests); // disclosed opt-out: zero network
        Assert.False(resolution.NotModified);
        Assert.Equal(RegistryFreshness.Fresh, resolution.Freshness);
    }
}
