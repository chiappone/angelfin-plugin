using System.Net;
using System.Text;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Generation.Config;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Tests.Generation.Config;

public sealed class AngelFinGenerationConfigControllerTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "angelfin-genconfig-ctrl-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AngelFinGenerationConfigRuntime.ConfigStore = null;
        AngelFinGenerationConfigRuntime.ProbeFactory =
            () => new LlmModelProbe(new HttpClient());
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private AngelFinGenerationConfigController NewController(GenerationConfigStore? store = null)
    {
        AngelFinGenerationConfigRuntime.ConfigStore = store ?? new GenerationConfigStore(_directory);
        return new AngelFinGenerationConfigController();
    }

    [Fact]
    public async Task SaveAndRead_JsonBody_PersistsAndReportsConcurrencyFixed()
    {
        var controller = NewController();
        var body = """
            {"llmEndpointUrl":"http://localhost:11434/v1","llmModel":"qwen3:8b",
             "visionConfirmEnabled":false,"visionSweepEnabled":false,
             "subtitleFallbackEnabled":false,
             "categoryScope":{"language":true,"violence":false},
             "generationEnabled":true}
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        var save = await controller.SaveConfig();
        var ok = Assert.IsType<OkObjectResult>(save);
        var saved = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"generationEnabled\":true", saved);
        Assert.Contains("\"generationConcurrency\":1", saved);

        var get = Assert.IsType<OkObjectResult>(controller.GetConfig());
        var read = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(get.Value));
        Assert.Equal("http://localhost:11434/v1", read.GetProperty("llmEndpointUrl").GetString());
        Assert.Equal("qwen3:8b", read.GetProperty("llmModel").GetString());
        Assert.False(read.GetProperty("visionConfirmEnabled").GetBoolean());
        Assert.False(read.GetProperty("visionSweepEnabled").GetBoolean());
        Assert.False(read.GetProperty("subtitleFallbackEnabled").GetBoolean());
        Assert.False(read.GetProperty("categoryScope").GetProperty("violence").GetBoolean());
        Assert.True(read.GetProperty("persisted").GetBoolean());
    }

    [Fact]
    public async Task Save_ToggleAlone_Succeeds()
    {
        var controller = NewController();
        using var content = new StringContent(
            """{"generationEnabled":true,"llmEndpointUrl":"http://llm/v1"}""",
            Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        var result = await controller.SaveConfig();

        Assert.IsType<OkObjectResult>(result);
        var config = AngelFinGenerationConfigRuntime.ConfigStore!.Get();
        Assert.True(config.GenerationEnabled);
        Assert.True(config.LlmGenerationReady);
    }

    [Fact]
    public async Task Save_ApiKey_IsPersistedButNeverEchoed()
    {
        var controller = NewController();
        using var content = new StringContent(
            """{"llmApiKey":"sk-secret","llmProvider":"anthropic","llmEndpointUrl":"https://api.anthropic.com"}""",
            Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        var ok = Assert.IsType<OkObjectResult>(await controller.SaveConfig());
        var read = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(ok.Value));
        Assert.Equal("anthropic", read.GetProperty("llmProvider").GetString());
        Assert.True(read.GetProperty("llmApiKeySet").GetBoolean());
        Assert.False(read.TryGetProperty("llmApiKey", out _));
        Assert.Equal("sk-secret", AngelFinGenerationConfigRuntime.ConfigStore!.Get().LlmApiKey);

        // A blank key field keeps the saved key; an explicit clear drops it.
        using var keep = new StringContent("""{"llmApiKey":""}""", Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(keep);
        await controller.SaveConfig();
        Assert.Equal("sk-secret", AngelFinGenerationConfigRuntime.ConfigStore.Get().LlmApiKey);

        using var clear = new StringContent("""{"llmApiKey":"","llmApiKeyClear":"true"}""", Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(clear);
        await controller.SaveConfig();
        Assert.Equal(string.Empty, AngelFinGenerationConfigRuntime.ConfigStore.Get().LlmApiKey);
    }

    [Fact]
    public async Task Save_InvalidEndpoint_Rejects()
    {
        var controller = NewController();
        using var content = new StringContent("""{"llmEndpointUrl":"ftp://bad"}""", Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        Assert.IsType<BadRequestObjectResult>(await controller.SaveConfig());
    }

    [Fact]
    public async Task Save_EmptyEndpoint_IsAllowed_WordlistOnlyPath()
    {
        var controller = NewController();
        using var content = new StringContent("""{"llmEndpointUrl":""}""", Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        Assert.IsType<OkObjectResult>(await controller.SaveConfig());
        Assert.False(AngelFinGenerationConfigRuntime.ConfigStore!.Get().HasLlmEndpoint);
    }

    [Fact]
    public async Task Save_ConcurrencyField_IsIgnored_DisplayOnlyFixedAt1()
    {
        var controller = NewController();
        using var content = new StringContent("""{"generationConcurrency":8}""", Encoding.UTF8, "application/json");
        controller.ControllerContext.HttpContext = HttpTestContext.WithBody(content);

        var ok = Assert.IsType<OkObjectResult>(await controller.SaveConfig());
        var read = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(1, read.GetProperty("generationConcurrency").GetInt32());
    }

    [Fact]
    public async Task Save_FormBody_IsAccepted()
    {
        var controller = NewController();
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["llmModel"] = "m1",
            ["llmProvider"] = "anthropic"
        });

        Assert.IsType<OkObjectResult>(await controller.SaveConfig());
        Assert.Equal("m1", AngelFinGenerationConfigRuntime.ConfigStore!.Get().LlmModel);
    }

    [Fact]
    public async Task Save_UninitializedStore_Returns503()
    {
        AngelFinGenerationConfigRuntime.ConfigStore = null;
        var controller = new AngelFinGenerationConfigController();
        controller.ControllerContext.HttpContext =
            HttpTestContext.WithBody(new StringContent("{}", Encoding.UTF8, "application/json"));

        var result = await controller.SaveConfig();
        Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, ((ObjectResult)result).StatusCode);
    }

    [Fact]
    public void Get_UninitializedStore_ReturnsDefaultsNotPersisted()
    {
        AngelFinGenerationConfigRuntime.ConfigStore = null;
        var controller = new AngelFinGenerationConfigController();
        controller.ControllerContext.HttpContext = HttpTestContext.WithoutBody();

        var ok = Assert.IsType<OkObjectResult>(controller.GetConfig());
        var read = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(ok.Value));
        Assert.False(read.GetProperty("persisted").GetBoolean());
        Assert.False(read.GetProperty("generationEnabled").GetBoolean());
    }

    [Fact]
    public async Task ProbeModels_UsesFormBaseUrl_AndNeverStoresApiKey()
    {
        var handler = new RecordingHandler();
        AngelFinGenerationConfigRuntime.ProbeFactory = () => new LlmModelProbe(new HttpClient(handler));
        var controller = NewController();
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["baseUrl"] = "http://llm.local/v1/",
            ["apiKey"] = "sk-super-secret"
        });

        var result = Assert.IsType<OkObjectResult>(await controller.ProbeModels());
        var read = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(result.Value));
        Assert.True(read.GetProperty("ok").GetBoolean());
        Assert.Equal("m1", read.GetProperty("selectedModel").GetString());
        Assert.Equal("http://llm.local/v1/models", handler.LastUri);
        Assert.Equal("Bearer sk-super-secret", handler.LastAuth);
        // The API key is used for the request only: never persisted, never echoed.
        Assert.DoesNotContain("sk-super-secret", JsonSerializer.Serialize(AngelFinGenerationConfigRuntime.ConfigStore!.Get()));
        Assert.DoesNotContain("sk-super-secret", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public void TryApply_RejectsBadCategoryScopeJson()
    {
        var controller = new AngelFinGenerationConfigController();

        var ok = controller.TryApply(
            new GenerationConfig(),
            new Dictionary<string, string> { ["categoryScope"] = "[not an object]" },
            out var error);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task ProbeModels_SavedKey_OnlySentToSavedEndpointSameOrigin()
    {
        var probe = new CapturingProbe();
        AngelFinGenerationConfigRuntime.ProbeFactory = () => probe;
        var store = new GenerationConfigStore(_directory);
        store.Save(new GenerationConfig
        {
            LlmEndpointUrl = "https://saved.example/v1",
            LlmApiKey = "test-saved-key",
            LlmProvider = "openai"
        });
        var controller = NewController(store);
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["baseUrl"] = "https://saved.example/other-path"
        });

        await controller.ProbeModels();

        Assert.Equal("https://saved.example/other-path", probe.LastBaseUrl);
        Assert.Equal("test-saved-key", probe.LastApiKey); // same origin (scheme+host+port) may use saved key
    }

    [Theory]
    [InlineData("https://evil.example/v1")]
    [InlineData("http://saved.example/v1")]          // scheme differs
    [InlineData("https://saved.example:8443/v1")]    // port differs
    [InlineData("https://saved.example.evil.test/v1")] // host suffix attack
    public async Task ProbeModels_SavedKey_NeverSentToDifferentOrigin(string baseUrl)
    {
        var probe = new CapturingProbe();
        AngelFinGenerationConfigRuntime.ProbeFactory = () => probe;
        var store = new GenerationConfigStore(_directory);
        store.Save(new GenerationConfig { LlmEndpointUrl = "https://saved.example/v1", LlmApiKey = "test-saved-key" });
        var controller = NewController(store);
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["baseUrl"] = baseUrl
        });

        var result = Assert.IsType<OkObjectResult>(await controller.ProbeModels());

        Assert.Null(probe.LastApiKey);
        var json = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain("test-saved-key", json);
    }

    [Fact]
    public async Task ProbeModels_ExplicitKey_IsUsedForCallerSuppliedOrigin()
    {
        var probe = new CapturingProbe();
        AngelFinGenerationConfigRuntime.ProbeFactory = () => probe;
        var store = new GenerationConfigStore(_directory);
        store.Save(new GenerationConfig { LlmEndpointUrl = "https://saved.example/v1", LlmApiKey = "test-saved-key" });
        var controller = NewController(store);
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["baseUrl"] = "https://other.example/v1",
            ["apiKey"] = "test-explicit"
        });

        await controller.ProbeModels();

        Assert.Equal("https://other.example/v1", probe.LastBaseUrl);
        Assert.Equal("test-explicit", probe.LastApiKey);
    }

    [Theory]
    [InlineData("ftp://saved.example/v1")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript%3Aalert(1)")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task ProbeModels_RejectsNonHttpOrMissingUrl_BeforeProbeAndWithoutSavedKey(string baseUrl)
    {
        var probe = new CapturingProbe();
        AngelFinGenerationConfigRuntime.ProbeFactory = () => probe;
        var store = new GenerationConfigStore(_directory);
        store.Save(new GenerationConfig { LlmEndpointUrl = "https://saved.example/v1", LlmApiKey = "test-saved-key" });
        var controller = NewController(store);
        controller.ControllerContext.HttpContext = HttpTestContext.WithForm(new Dictionary<string, string>
        {
            ["baseUrl"] = baseUrl
        });

        var result = Assert.IsType<OkObjectResult>(await controller.ProbeModels());
        var json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("http(s)", json);
        Assert.Null(probe.LastBaseUrl);
        Assert.Null(probe.LastApiKey);
    }

    private sealed class CapturingProbe : ILlmModelProbe
    {
        public string? LastBaseUrl;
        public string? LastApiKey;

        public Task<LlmModelProbeResult> ProbeAsync(
            string baseUrl, string? apiKey = null, CancellationToken ct = default, string? provider = null)
        {
            LastBaseUrl = baseUrl;
            LastApiKey = apiKey;
            return Task.FromResult(new LlmModelProbeResult
            {
                Ok = true,
                StatusCode = 200,
                Models = new[] { "m1" },
                SelectedModel = "m1",
                Detail = "ok"
            });
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? LastUri;
        public string? LastAuth;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri!.ToString();
            LastAuth = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"m1"}]}""", Encoding.UTF8, "application/json")
            });
        }
    }
}

/// <summary>Builds a minimal ControllerContext with a prepared HttpRequest.</summary>
internal static class HttpTestContext
{
    public static DefaultHttpContext WithBody(HttpContent content)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = content.Headers.ContentType?.ToString() ?? "application/json";
        context.Request.Body = content.ReadAsStreamAsync().GetAwaiter().GetResult();
        return context;
    }

    public static DefaultHttpContext WithForm(Dictionary<string, string> fields)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new Microsoft.AspNetCore.Http.FormCollection(
            fields.ToDictionary(kv => kv.Key, kv => new Microsoft.Extensions.Primitives.StringValues(kv.Value)));
        return context;
    }

    public static DefaultHttpContext WithoutBody()
    {
        var context = new DefaultHttpContext();
        return context;
    }
}
