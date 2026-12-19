using System;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Text;
using System.Threading;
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
        /// <summary>Optional one-shot replies consumed before StatusCode/ResponseBody.</summary>
        public Queue<(HttpStatusCode Status, string Body)> Responses { get; } = new();
        /// <summary>Every request body sent, in order.</summary>
        public List<string> Bodies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Bodies.Add(LastBody);
            var (status, body) = Responses.Count > 0
                ? Responses.Dequeue()
                : (StatusCode, ResponseBody);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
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
    public async Task CompleteAsync_OpenAi_SendsReasoningEffortNone()
    {
        // A reasoning model left on its default effort spends the whole
        // max_tokens budget on hidden reasoning and returns EMPTY content —
        // every classifier/sweep call parses as "nothing found".
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync("http://llm.local/v1", "m1", "k", "sys", "user", default);

        Assert.Contains("\"reasoning_effort\":\"none\"", handler.LastBody);
    }

    [Fact]
    public async Task CompleteVisionAsync_OpenAi_SendsReasoningEffortNone()
    {
        using var handler = new RecordingHandler();
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteVisionAsync(
            "http://llm.local/v1", "m1", "k", ["data:image/jpeg;base64,AAAA"], "p", default);

        Assert.Contains("\"reasoning_effort\":\"none\"", handler.LastBody);
    }

    [Fact]
    public async Task CompleteAsync_ReasoningEffortRejected_RetriesWithoutItAndRemembers()
    {
        using var handler = new RecordingHandler();
        handler.Responses.Enqueue((HttpStatusCode.BadRequest, "{\"error\":\"Unknown parameter: reasoning_effort\"}"));
        handler.Responses.Enqueue((HttpStatusCode.OK, ChatReply));
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default);

        Assert.Equal("hello from the model", content);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("\"reasoning_effort\":\"none\"", handler.Bodies[0]);
        Assert.DoesNotContain("reasoning_effort", handler.Bodies[1]);

        // Remembered for this endpoint+model: the next call omits the field outright.
        await client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default);
        Assert.Equal(3, handler.Bodies.Count);
        Assert.DoesNotContain("reasoning_effort", handler.Bodies[2]);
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

    // ---- Anthropic provider ----

    private const string AnthropicReply = """
        {"content":[{"type":"text","text":"hello "},{"type":"text","text":"claude"}]}
        """;

    [Fact]
    public async Task CompleteAsync_Anthropic_UsesV1MessagesAndXApiKeyAuth()
    {
        using var handler = new RecordingHandler { ResponseBody = AnthropicReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteAsync(
            "https://api.anthropic.com", "claude-x", "sk-a", "sys prompt", "user prompt",
            default, provider: "anthropic");

        Assert.Equal("hello claude", content); // all text blocks concatenated

        var request = handler.LastRequest!;
        Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri?.ToString());
        Assert.Null(request.Headers.Authorization); // no Bearer header
        Assert.Equal("sk-a", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(LlmChatClient.AnthropicVersion, request.Headers.GetValues("anthropic-version").Single());
        // Anthropic shape: system is top-level, only a user message follows.
        Assert.Contains("\"system\":\"sys prompt\"", handler.LastBody);
        Assert.DoesNotContain("\"role\":\"system\"", handler.LastBody);
        Assert.Contains("\"role\":\"user\"", handler.LastBody);
        Assert.Contains("\"max_tokens\":4096", handler.LastBody);
    }

    [Fact]
    public async Task CompleteAsync_Anthropic_DoesNotSendReasoningEffort()
    {
        using var handler = new RecordingHandler { ResponseBody = AnthropicReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync(
            "https://api.anthropic.com", "claude-x", "sk-a", "s", "u", default, provider: "anthropic");

        Assert.DoesNotContain("reasoning_effort", handler.LastBody);
    }

    [Fact]
    public async Task CompleteAsync_Anthropic_BaseEndingInV1_IsHonored()
    {
        using var handler = new RecordingHandler { ResponseBody = AnthropicReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync(
            "https://proxy.local/v1/", "claude-x", "sk-a", "s", "u", default, provider: "anthropic");

        Assert.Equal("https://proxy.local/v1/messages", handler.LastRequest?.RequestUri?.ToString());
    }

    [Fact]
    public async Task CompleteAsync_Anthropic_NoKey_SendsNoAuthHeaders()
    {
        using var handler = new RecordingHandler { ResponseBody = AnthropicReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync(
            "https://api.anthropic.com", "claude-x", "", "s", "u", default, provider: "anthropic");

        var request = handler.LastRequest!;
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("x-api-key"));
    }

    [Fact]
    public async Task CompleteVisionAsync_Anthropic_SendsBase64ImageBlocksAndTextBlock()
    {
        using var handler = new RecordingHandler { ResponseBody = AnthropicReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        var content = await client.CompleteVisionAsync(
            "https://api.anthropic.com",
            "claude-x",
            "sk-a",
            ["data:image/jpeg;base64,AAAA", "data:image/webp;base64,BBBB"],
            "Describe objectionable content.",
            default,
            provider: "anthropic");

        Assert.Equal("hello claude", content);

        var request = handler.LastRequest!;
        Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri?.ToString());
        Assert.Contains("\"max_tokens\":2000", handler.LastBody);
        Assert.Contains("\"type\":\"image\"", handler.LastBody);
        Assert.Contains("\"type\":\"base64\"", handler.LastBody);
        Assert.Contains("\"media_type\":\"image/jpeg\"", handler.LastBody);
        Assert.Contains("\"data\":\"AAAA\"", handler.LastBody);
        Assert.Contains("\"media_type\":\"image/webp\"", handler.LastBody);
        Assert.Contains("\"data\":\"BBBB\"", handler.LastBody);
        Assert.Contains("\"type\":\"text\"", handler.LastBody);
        Assert.DoesNotContain("\"image_url\"", handler.LastBody);
    }

    [Fact]
    public async Task CompleteAsync_OpenAiProviderIsDefault_EvenForUnknownProviderStrings()
    {
        using var handler = new RecordingHandler { ResponseBody = ChatReply };
        using var client = new LlmChatClient(new HttpClient(handler));

        await client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default, provider: "ollama");

        Assert.Equal("http://llm.local/v1/chat/completions", handler.LastRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer k", handler.LastRequest?.Headers.Authorization?.ToString());
    }

    // ---- timeout vs caller cancellation ----

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task CompleteAsync_PerRequestTimeout_ThrowsTimeoutExceptionNotCancellation()
    {
        using var handler = new HangingHandler();
        using var client = new LlmChatClient(new HttpClient(handler), TimeSpan.FromMilliseconds(50));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", default));

        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var handler = new HangingHandler();
        using var client = new LlmChatClient(new HttpClient(handler), TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CompleteAsync("http://llm.local/v1", "m1", "k", "s", "u", cts.Token));
    }

    [Fact]
    public void OwnedHttpClient_DoesNotCarryThe100SecondDefaultTimeout()
    {
        using var client = new LlmChatClient();
        var httpField = typeof(LlmChatClient).GetField(
            "_httpClient",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var http = Assert.IsType<HttpClient>(httpField!.GetValue(client));
        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
    }
}
