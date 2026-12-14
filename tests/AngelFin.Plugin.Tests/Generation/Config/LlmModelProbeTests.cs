using System.Net;
using System.Net.Http;
using System.Linq;
using System.Text;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Config;

namespace AngelFin.Plugin.Tests.Generation.Config;

/// <summary>Fake remote LLM host: records requests, returns canned responses.</summary>
internal sealed class FakeLlmHandler : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest;
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        return Task.FromResult(Responder(request));
    }

    public static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
}

public sealed class LlmModelProbeTests
{
    private const string OpenAiPayload =
        """{"data":[{"id":"text-embed-3"},{"id":"qwen3:8b"},{"id":"whisper-1"},{"id":"rerank-2"}]}""";

    private static LlmModelProbe ProbeWith(FakeLlmHandler handler) => new(new HttpClient(handler));

    [Fact]
    public async Task Probe_AppendsModels_TrimsTrailingSlash()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json(OpenAiPayload) };
        var probe = ProbeWith(handler);

        var result = await probe.ProbeAsync("http://localhost:11434/v1/", "tok123");

        Assert.True(result.Ok);
        Assert.Equal("http://localhost:11434/v1/models", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer tok123", handler.LastRequest.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Probe_NoApiKey_SendsNoAuthHeader()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json(OpenAiPayload) };

        await ProbeWith(handler).ProbeAsync("http://localhost:11434/v1");

        Assert.Null(handler.LastRequest!.Headers.Authorization);
    }

    [Fact]
    public async Task Probe_Anthropic_UsesV1ModelsAndXApiKeyAuth()
    {
        var handler = new FakeLlmHandler
        {
            Responder = _ => FakeLlmHandler.Json("""{"data":[{"id":"claude-sond"}]}""")
        };

        var result = await ProbeWith(handler).ProbeAsync(
            "https://api.anthropic.com", "sk-a", provider: "anthropic");

        Assert.True(result.Ok);
        Assert.Equal(["claude-sond"], result.Models);
        Assert.Equal("claude-sond", result.SelectedModel);
        var request = handler.LastRequest!;
        Assert.Equal("https://api.anthropic.com/v1/models", request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
        Assert.Equal("sk-a", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(LlmChatClient.AnthropicVersion, request.Headers.GetValues("anthropic-version").Single());
    }

    [Fact]
    public async Task Probe_Anthropic_BaseEndingInV1_IsHonored()
    {
        var handler = new FakeLlmHandler
        {
            Responder = _ => FakeLlmHandler.Json("""{"data":[{"id":"claude-x"}]}""")
        };

        await ProbeWith(handler).ProbeAsync("https://proxy.local/v1/", "sk-a", provider: "anthropic");

        Assert.Equal("https://proxy.local/v1/models", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Probe_SortsModels_AndSkipsEmbedAudioNames()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json(OpenAiPayload) };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1");

        Assert.Equal(["qwen3:8b", "rerank-2", "text-embed-3", "whisper-1"], result.Models);
        // qwen3:8b is the first non-embed/audio model in sorted order.
        Assert.Equal("qwen3:8b", result.SelectedModel);
    }

    [Fact]
    public async Task Probe_AllModelsSkipped_FallsBackToFirst()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json("""{"data":[{"id":"nomic-embed"}]}""") };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1");

        Assert.True(result.Ok);
        Assert.Equal("nomic-embed", result.SelectedModel);
    }

    [Fact]
    public async Task Probe_ParsesName_WhenIdMissing()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json("""{"data":[{"name":"ollama-model"}]}""") };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1");

        Assert.Equal(["ollama-model"], result.Models);
    }

    [Fact]
    public async Task Probe_NoModels_ReportsReachableButEmpty()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json("""{"data":[]}""") };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1");

        Assert.True(result.Ok);
        Assert.Empty(result.Models);
        Assert.Empty(result.SelectedModel);
        Assert.Contains("no models", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Probe_HttpError_ReportsStatusCode()
    {
        var handler = new FakeLlmHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1", "secret-token");

        Assert.False(result.Ok);
        Assert.Equal(403, result.StatusCode);
        // Credential material never leaks into the detail.
        Assert.DoesNotContain("secret-token", result.Detail);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://x/y")]
    public async Task Probe_InvalidBaseUrl_FailsWithoutNetworkCall(string baseUrl)
    {
        var handler = new FakeLlmHandler
        {
            Responder = _ => throw new InvalidOperationException("no network call expected")
        };

        var result = await ProbeWith(handler).ProbeAsync(baseUrl);

        Assert.False(result.Ok);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task Probe_ConnectionRefused_ReportsFailure()
    {
        var handler = new FakeLlmHandler
        {
            Responder = _ => throw new HttpRequestException("Connection refused")
        };

        var result = await ProbeWith(handler).ProbeAsync("http://127.0.0.1:1/v1");

        Assert.False(result.Ok);
        Assert.Contains("Connection failed", result.Detail);
    }

    [Fact]
    public async Task Probe_MalformedJson_ReturnsEmptyModelList()
    {
        var handler = new FakeLlmHandler { Responder = _ => FakeLlmHandler.Json("<html>oops</html>") };

        var result = await ProbeWith(handler).ProbeAsync("http://llm/v1");

        Assert.True(result.Ok);
        Assert.Empty(result.Models);
    }

    [Fact]
    public void ParseModelIds_Deduplicates()
    {
        var ids = LlmModelProbe.ParseModelIds("""{"data":[{"id":"a"},{"id":"a"},{"id":"b"}]}""");

        Assert.Equal(["a", "b"], ids);
    }
}
