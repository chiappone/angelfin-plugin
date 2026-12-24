using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Pipeline;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Llm;

/// <summary>
/// Review 3 item 1: bounded per-chunk retries for failed/unparseable LLM
/// replies, immediate cancellation propagation and stable final counts.
/// </summary>
public sealed class LlmRetryTests
{
    private const string Endpoint = "http://llm.local/v1";
    private const string Model = "test-model";
    private static readonly IReadOnlyList<string> Categories = ["violence"];

    private static SubtitleCue Cue(int i) => new(i, i * 1000L, i * 1000L + 500, $"line {i}");

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, CancellationToken, HttpResponseMessage> _responder;
        public int Calls;
        public ScriptedHandler(Func<int, CancellationToken, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Calls);
            return Task.FromResult(_responder(n, cancellationToken));
        }
    }

    private static HttpResponseMessage Reply(string content)
    {
        var envelope = "{\"choices\":[{\"message\":{\"content\":"
            + JsonSerializer.Serialize(content) + "}}]}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Failure() => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent("down", Encoding.UTF8, "text/plain")
    };

    private static LlmChatClient Client(ScriptedHandler handler) => new(new HttpClient(handler));

    [Fact]
    public async Task FailedChunk_IsRetriedThenSucceeds()
    {
        var handler = new ScriptedHandler((n, _) => n == 1 ? Failure() : Reply("[]"));
        using var client = Client(handler);

        var result = await LlmClassifier.ClassifyWithStatsAsync(
            client, Endpoint, Model, [Cue(0)], Categories, CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.Equal(1, result.TotalChunks);
        Assert.Equal(1, result.SucceededChunks);
        Assert.Equal(0, result.FailedChunks);
        Assert.Equal(0, result.UnparseableChunks);
        Assert.Equal(2, result.TotalAttempts);
    }

    [Fact]
    public async Task UnparseableChunk_IsRetriedThenSucceeds()
    {
        var handler = new ScriptedHandler((n, _) => n == 1 ? Reply("not json at all") : Reply("[]"));
        using var client = Client(handler);

        var result = await LlmClassifier.ClassifyWithStatsAsync(
            client, Endpoint, Model, [Cue(0)], Categories, CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.Equal(1, result.SucceededChunks);
        Assert.Equal(0, result.UnparseableChunks);
        Assert.Equal(2, result.TotalAttempts);
    }

    [Fact]
    public async Task PersistentFailure_IsBoundedAndReportsFailedChunk()
    {
        var handler = new ScriptedHandler((_, _) => Failure());
        using var client = Client(handler);

        var result = await LlmClassifier.ClassifyWithStatsAsync(
            client, Endpoint, Model, [Cue(0)], Categories, CancellationToken.None);

        Assert.Equal(LlmClassifier.MaxChunkAttempts, handler.Calls);
        Assert.Equal(0, result.SucceededChunks);
        Assert.Equal(1, result.FailedChunks);
        Assert.Equal(0, result.UnparseableChunks);
        Assert.Equal(LlmClassifier.MaxChunkAttempts, result.TotalAttempts);
    }

    [Fact]
    public async Task PersistentUnparseable_IsBoundedAndReportsUnparseableChunk()
    {
        var handler = new ScriptedHandler((_, _) => Reply("gibberish"));
        using var client = Client(handler);

        var result = await LlmClassifier.ClassifyWithStatsAsync(
            client, Endpoint, Model, [Cue(0)], Categories, CancellationToken.None);

        Assert.Equal(LlmClassifier.MaxChunkAttempts, handler.Calls);
        Assert.Equal(0, result.SucceededChunks);
        Assert.Equal(0, result.FailedChunks);
        Assert.Equal(1, result.UnparseableChunks);
        Assert.Equal(LlmClassifier.MaxChunkAttempts, result.TotalAttempts);
    }

    [Fact]
    public async Task Cancellation_PropagatesImmediatelyWithoutRetry()
    {
        using var cts = new CancellationTokenSource();
        var handler = new ScriptedHandler((_, _) =>
        {
            cts.Cancel();
            return Failure();
        });
        using var client = Client(handler);
        var started = DateTime.UtcNow;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LlmClassifier.ClassifyWithStatsAsync(
                client, Endpoint, Model, [Cue(0)], Categories, cts.Token));

        Assert.Equal(1, handler.Calls);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task MultipleChunks_RecordAttemptsAndSuccessPerChunk()
    {
        // 1300 cues → 2 chunks. Chunk 1 fails once then succeeds; chunk 2 succeeds.
        var cues = Enumerable.Range(0, LlmClassifier.MaxCuesPerRequest + 50).Select(Cue).ToArray();
        var handler = new ScriptedHandler((n, _) => n == 1 ? Failure() : Reply("[]"));
        using var client = Client(handler);

        var result = await LlmClassifier.ClassifyWithStatsAsync(
            client, Endpoint, Model, cues, Categories, CancellationToken.None);

        Assert.Equal(2, result.TotalChunks);
        Assert.Equal(2, result.SucceededChunks);
        Assert.Equal(0, result.FailedChunks);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, result.TotalAttempts);
    }
}
