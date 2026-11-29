using System.Net;
using System.Text;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// Fake HttpMessageHandler that records every request so tests can assert batching
/// boundaries, request bodies and (for LocalOnly) that ZERO requests were sent.
/// </summary>
internal sealed class FakeRegistryHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> RequestBodies { get; } = new();

    /// <summary>Response factory; defaults to an empty /matches result. Throws here = transport error.</summary>
    public Func<HttpRequestMessage, string>? Responder { get; set; }

    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var body = request.Content is null
            ? null
            : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        RequestBodies.Add(body);

        if (Responder is not null)
        {
            var payload = Responder(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }

        return Task.FromResult(new HttpResponseMessage(StatusCode)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
    }
}

public sealed class RegistryClientAndMatchTests : IDisposable
{
    private readonly string _dataDir;

    public RegistryClientAndMatchTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "angelfin-registry-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private static List<MatchQueryItem> Items(int count)
    {
        var items = new List<MatchQueryItem>();
        for (var i = 0; i < count; i++)
        {
            items.Add(new MatchQueryItem
            {
                ItemGuid = $"guid-{i}",
                TmdbId = $"tmdb-{i}",
                LocalRuntimeMs = 7_200_000
            });
        }

        return items;
    }

    private static string MatchesPayload(params (string tmdb, string filterId, string revisionId, long runtimeMs, string label)[] results)
    {
        var entries = string.Join(",", results.Select(r =>
            $$"""{"tmdbId":"{{r.tmdb}}","filterId":"{{r.filterId}}","revisionId":"{{r.revisionId}}","runtimeMs":{{r.runtimeMs}},"editionLabel":"{{r.label}}"}"""));
        return $$"""{"results":[{{entries}}]}""";
    }

    [Fact]
    public async Task PrivacyMode_LocalOnly_SendsZeroRequests()
    {
        var handler = new FakeRegistryHandler();
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler));
        var service = new RegistryMatchService(client, PrivacyMode.LocalOnly);

        var results = await service.FindMatchesAsync(Items(120));

        Assert.Empty(handler.Requests); // disclosed opt-out: nothing leaves the server
        Assert.Equal(120, results.Count);
        Assert.All(results, r =>
        {
            Assert.Equal(MatchOutcome.Incompatible, r.Outcome);
            Assert.True(r.NoNetworkLookup);
            Assert.Null(r.Error);
        });
    }

    [Fact]
    public void PrivacyMode_CommunityQueries_IsDefault()
    {
        var service = new RegistryMatchService(new JellyfinCommunityRegistryClient(new HttpClient(new FakeRegistryHandler())));
        Assert.Equal(PrivacyMode.CommunityQueries, service.Privacy);
    }

    [Fact]
    public async Task Batching_BoundsWorkIdsPerRequest()
    {
        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload()
        };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries, maxBatchSize: 50);

        var results = await service.FindMatchesAsync(Items(120));

        Assert.Equal(3, handler.Requests.Count); // 50 + 50 + 20
        Assert.All(handler.RequestBodies, body =>
        {
            Assert.NotNull(body);
            using var doc = System.Text.Json.JsonDocument.Parse(body!);
            var worksProp = doc.RootElement.EnumerateObject()
                .First(p => p.Name.Equals("works", StringComparison.OrdinalIgnoreCase));
            var count = worksProp.Value.GetArrayLength();
            Assert.True(count <= 50);
        });
        Assert.Equal(120, results.Count);
    }

    [Fact]
    public async Task Batching_ExactMultipleOfBatchSize_ProducesNoEmptyExtraRequest()
    {
        var handler = new FakeRegistryHandler { Responder = _ => MatchesPayload() };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries, maxBatchSize: 50);

        await service.FindMatchesAsync(Items(100));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task MatchOutcomeMapping_UsesEditionMatchPredicate()
    {
        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload(
                ("tmdb-1", "flt-confirmed", "rev-1", 7_200_000, "theatrical"),  // ±0s → confirmed
                ("tmdb-2", "flt-unconfirmed", "rev-2", 7_200_000 + 61_000, "theatrical"), // 61s → unconfirmed
                ("tmdb-3", "flt-confirmed-label", "rev-3", 7_200_000, "director's cut"))  // label mismatch → unconfirmed
        };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries);

        var items = Items(4);
        items[3] = items[3] with { LocalEditionLabel = "theatrical" }; // label gate active for guid-3

        var results = await service.FindMatchesAsync(items);

        var confirmed = results.Single(r => r.ItemGuid == "guid-1");
        Assert.Equal(MatchOutcome.Confirmed, confirmed.Outcome);
        Assert.Equal("flt-confirmed", confirmed.FilterId);
        Assert.Equal("rev-1", confirmed.RevisionId);

        var unconfirmed = results.Single(r => r.ItemGuid == "guid-2");
        Assert.Equal(MatchOutcome.Unconfirmed, unconfirmed.Outcome);

        var labelMismatch = results.Single(r => r.ItemGuid == "guid-3");
        Assert.Equal(MatchOutcome.Unconfirmed, labelMismatch.Outcome);

        // No candidate for tmdb-0 → incompatible
        var noMatch = results.Single(r => r.ItemGuid == "guid-0");
        Assert.Equal(MatchOutcome.Incompatible, noMatch.Outcome);
        Assert.Null(noMatch.Error);
    }

    [Fact]
    public async Task BestCandidateWins_WhenMultipleCandidatesReturned()
    {
        var handler = new FakeRegistryHandler
        {
            Responder = _ => MatchesPayload(
                ("tmdb-1", "flt-worse", "rev-a", 7_200_000 + 61_000, "extended"),
                ("tmdb-1", "flt-better", "rev-b", 7_200_000, "theatrical"))
        };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries);

        var results = await service.FindMatchesAsync(new[]
        {
            new MatchQueryItem { ItemGuid = "guid-1", TmdbId = "tmdb-1", LocalRuntimeMs = 7_200_000 }
        });

        var result = results.Single();
        Assert.Equal(MatchOutcome.Confirmed, result.Outcome);
        Assert.Equal("flt-better", result.FilterId);
    }

    [Fact]
    public async Task HttpFailure_YieldsPerItemError_NotCrash()
    {
        var handler = new FakeRegistryHandler { StatusCode = HttpStatusCode.InternalServerError };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });
        var service = new RegistryMatchService(client, PrivacyMode.CommunityQueries);

        var results = await service.FindMatchesAsync(Items(10));

        Assert.Equal(10, results.Count);
        Assert.All(results, r =>
        {
            Assert.NotNull(r.Error);
            Assert.Equal(MatchOutcome.Incompatible, r.Outcome);
        });
    }

    [Fact]
    public async Task RegistryClient_PostsToConfiguredMatchesEndpoint()
    {
        var handler = new FakeRegistryHandler { Responder = _ => MatchesPayload(("tmdb-9", "f", "r", 1, "x")) };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });

        var response = await client.MatchesAsync(new RegistryMatchRequest(
            new[] { new RegistryMatchQueryWork("tmdb-9", "tt0009") }));

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Contains("/api/registry/v1/matches", request.RequestUri!.ToString());
        Assert.Contains("tmdb-9", handler.RequestBodies.Single());
        Assert.Single(response.Results);
    }

    [Fact]
    public async Task RegistryClient_AppliesOptionalTokenHeader_NeverLogsIt()
    {
        const string secret = "super-secret-token-value";
        string? logged = null;
        var handler = new FakeRegistryHandler { Responder = _ => "[]" };
        var safeLog = TokenRedactor.Wrap(message => logged = message, secret);
        safeLog($"sending authorized request with token {secret}");

        var store = new DeviceTokenStore(_dataDir);
        store.Save(new DeviceToken { Token = secret, Scope = TokenScope.Read });
        var token = store.Load();

        Assert.NotNull(token);
        var authedClient = new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(authedClient, token);
        await new JellyfinCommunityRegistryClient(authedClient).SearchAsync(new RegistrySearchQuery(TmdbId: "tmdb-1"));

        var request = handler.Requests.Last();
        Assert.Equal($"Bearer {secret}", request.Headers.Authorization!.ToString());

        // Even if a log message accidentally embeds the token, the redaction wrapper strips it.
        Assert.NotNull(logged);
        Assert.DoesNotContain(secret, logged);
        Assert.DoesNotContain(secret, TokenRedactor.Redact("request failed for token " + secret, secret));
        Assert.Contains(TokenRedactor.Placeholder, TokenRedactor.Redact($"token={secret}", secret));
    }

    [Fact]
    public async Task RegistryClient_FetchRevision_ReturnsDocumentJson()
    {
        var handler = new FakeRegistryHandler { Responder = _ => """{"schemaVersion":1}""" };
        var client = new JellyfinCommunityRegistryClient(new HttpClient(handler) { BaseAddress = new Uri("https://registry.example") });

        var result = await client.FetchRevisionAsync("flt_01", "rev_01");

        var request = handler.Requests.Single();
        Assert.Contains("/api/registry/v1/filters/flt_01/revisions/rev_01", request.RequestUri!.ToString());
        Assert.Contains("schemaVersion", result.DocumentJson);
    }
}
