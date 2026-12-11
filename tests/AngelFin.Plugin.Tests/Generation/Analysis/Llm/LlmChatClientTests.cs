using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis.Llm;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Llm;

public sealed class LlmChatClientTests
{
    private const string ChatReply = """
        {"choices":[{"message":{"content":"hello from the model"}}]}
        """;

    /// <summary>
    /// Records the request body inside the handler (the client disposes the
    /// request before the test could read it afterwards).
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string LastBody { get; private set; } = string.Empty;
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string ResponseBody { get; set; } = ChatReply;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task CompleteAsync_TrimsTrailingSlashesAndAppendsChatCompletions()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync("http://llm.local/v1///", "m1", "key", "sys", "user", default);

        Assert.Equal("http://llm.local/v1/chat/completions", handler.LastRequest?.RequestUri?.ToString());
    }

    [Fact]
    public async Task CompleteAsync_SendsSystemAndUserMessagesWithBearerAuth()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync("http://llm.local/v1", "m1", "secret-key", "sys prompt", "user prompt", default);

        var request = handler.LastRequest!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("Bearer secret-key", request.Headers.Authorization?.ToString());
        Assert.Contains("\"model\":\"m1\"", handler.LastBody);
        Assert.Contains("\"max_tokens\":4096", handler.LastBody);
        Assert.Contains("\"sys prompt\"", handler.LastBody);
        Assert.Contains("\"user prompt\"", handler.LastBody);
    }

    [Fact]
    public async Task CompleteAsync_OmitsAuthorizationHeaderWhenKeyEmpty()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync("http://llm.local/v1", "m1", "", "sys", "user", default);

        Assert.Null(handler.LastRequest!.Headers.Authorization);
    }

    [Fact]
    public async Task CompleteAsync_ReturnsChoices0MessageContent()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default);

        Assert.Equal("hello from the model", content);
    }

    [Fact]
    public async Task CompleteAsync_MissingContentYieldsEmptyString()
    {
        // Lenient: legacy TS used data.choices?.[0]?.message?.content ?? ''.
        using var handler = new RecordingHandler { ResponseBody = """{"choices":[]}""" };
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default);

        Assert.Equal(string.Empty, content);
    }

    [Fact]
    public async Task CompleteAsync_NonSuccessThrowsClearException()
    {
        using var handler = new RecordingHandler
        {
            StatusCode = HttpStatusCode.InternalServerError,
            ResponseBody = "{\"error\":\"boom\"}",
        };
        using var client = new LlmChatClient(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default));

        Assert.Contains("LLM API error 500", ex.Message);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task CompleteVisionAsync_SendsImageUrlPartsThenTextWithVisionMaxTokens()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteVisionAsync(
            "http://llm.local/v1/",
            "vision-m",
            "vk",
            ["data:image/jpeg;base64,AAAA", "data:image/jpeg;base64,BBBB"],
            "Describe objectionable content.",
            default);

        Assert.Equal("hello from the model", content);

        var request = handler.LastRequest!;
        Assert.Equal("http://llm.local/v1/chat/completions", request.RequestUri?.ToString());
        Assert.Equal("Bearer vk", request.Headers.Authorization?.ToString());
        Assert.Contains("\"max_tokens\":2000", handler.LastBody);
        Assert.Contains("\"type\":\"image_url\"", handler.LastBody);
        Assert.Contains("\"url\":\"data:image/jpeg;base64,AAAA\"", handler.LastBody);
        Assert.Contains("\"url\":\"data:image/jpeg;base64,BBBB\"", handler.LastBody);
        Assert.Contains("\"type\":\"text\"", handler.LastBody);
        Assert.Contains("\"text\":\"Describe objectionable content.\"", handler.LastBody);
        // Vision payload has a single user message (no system message).
        Assert.DoesNotContain("\"system\"", handler.LastBody);
    }

    [Fact]
    public async Task CompleteVisionAsync_NonSuccessThrowsClearException()
    {
        using var handler = new RecordingHandler
        {
            StatusCode = HttpStatusCode.Unauthorized,
            ResponseBody = "bad key",
        };
        using var client = new LlmChatClient(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CompleteVisionAsync("http://llm.local/v1", "v", "k", ["data:image/png;base64,x"], "p", default));

        Assert.Contains("LLM API error 401", ex.Message);
    }
}
