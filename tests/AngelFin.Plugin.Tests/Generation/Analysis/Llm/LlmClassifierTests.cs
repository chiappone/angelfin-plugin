using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Tests.Generation.Config;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Llm;

public sealed class LlmClassifierTests
{
    private const string Endpoint = "http://llm.local/v1";
    private const string Model = "test-model";

    private static readonly IReadOnlyList<string> RequestedCategories = ["violence", "sexNudity"];

    private static LlmChatClient ClientReturning(string reply)
    {
        var envelope = "{\"choices\":[{\"message\":{\"content\":"
                       + JsonSerializer.Serialize(reply) + "}}]}";
        return new(new HttpClient(new FakeLlmHandler
        {
            Responder = _ => FakeLlmHandler.Json(envelope),
        }));
    }

    private static SubtitleCue Cue(int index, long startMs, long endMs, string text) =>
        new(index, startMs, endMs, text);

    [Fact]
    public async Task ClassifyAsync_ResolvesExplicitActionOverCategoryDefault()
    {
        using var client = ClientReturning("""
            <think>reasoning</think>
            [{"startMs":1000,"endMs":2000,"category":"violence","severity":4,
              "label":"punching","action":"mute"},
             {"startMs":3000,"endMs":4000,"category":"sexNudity","severity":3,
              "label":"moaning","action":"skip"}]
            """);
        var cues = new[] { Cue(0, 1000, 2000, "a"), Cue(1, 3000, 4000, "b") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        Assert.Equal(2, entries.Count);

        // Explicit "mute" overrides violence's "skip" default.
        Assert.Equal("mute", entries[0].RecommendedAction);
        Assert.Equal("violence", entries[0].Category);
        Assert.Equal(1000, entries[0].StartMs);
        Assert.Equal(2000, entries[0].EndMs);
        Assert.Equal(4, entries[0].Severity);
        Assert.Equal("[REVIEW] punching", entries[0].Label);

        // Explicit "skip" matches sexNudity's default.
        Assert.Equal("skip", entries[1].RecommendedAction);
    }

    [Fact]
    public async Task ClassifyAsync_UnknownActionFallsBackToCategoryDefault()
    {
        using var client = ClientReturning("""
            [{"startMs":0,"endMs":500,"category":"violence","severity":2,
              "label":"scuffle","action":"destroy"},
             {"startMs":1000,"endMs":1500,"category":"sexNudity","severity":5,
              "label":"explicit scene","action":""}]
            """);
        var cues = new[] { Cue(0, 0, 500, "a"), Cue(1, 1000, 1500, "b") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        Assert.Equal(2, entries.Count);
        Assert.Equal("skip", entries[0].RecommendedAction); // violence default
        Assert.Equal("skip", entries[1].RecommendedAction); // sexNudity default
    }

    [Fact]
    public async Task ClassifyAsync_DropsNonRequestedCategoriesButKeepsLanguage()
    {
        using var client = ClientReturning("""
            [{"startMs":0,"endMs":500,"category":"violence","severity":3},
             {"startMs":1000,"endMs":1500,"category":"substances","severity":3},
             {"startMs":2000,"endMs":2500,"category":"language","severity":3},
             {"startMs":3000,"endMs":3500,"category":"misc","severity":3}]
            """);
        var cues = new[] { Cue(0, 0, 500, "a"), Cue(1, 1000, 1500, "b") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        // violence requested (kept), substances/misc not requested (dropped),
        // language kept even though it was not requested (legacy TS behavior).
        Assert.Equal(2, entries.Count);
        Assert.Equal(["violence", "language"], entries.Select(e => e.Category).ToArray());
    }

    [Fact]
    public async Task ClassifyAsync_SetsProvenanceAndClampsSeverity()
    {
        using var client = ClientReturning("""
            [{"startMs":0,"endMs":500,"category":"violence","severity":99}]
            """);
        var cues = new[] { Cue(0, 0, 500, "a") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        var entry = Assert.Single(entries);
        Assert.Equal(5, entry.Severity);
        Assert.NotNull(entry.Provenance);
        Assert.Equal("llm", entry.Provenance!.Source);
        Assert.False(entry.Provenance.Reviewed);
    }

    [Fact]
    public async Task ClassifyAsync_StripsThinkBlocksBeforeExtraction()
    {
        using var client = ClientReturning("""
            <think>{"startMs":99999,"endMs":99999,"category":"violence","severity":1}</think>
            [{"startMs":100,"endMs":200,"category":"violence","severity":2}]
            """);
        var cues = new[] { Cue(0, 100, 200, "a") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        var entry = Assert.Single(entries);
        Assert.Equal(100, entry.StartMs);
    }

    [Fact]
    public async Task ClassifyAsync_EmptyReplyYieldsNoEntries()
    {
        using var client = ClientReturning("I found nothing objectionable.");
        var cues = new[] { Cue(0, 0, 500, "a") };

        var entries = await LlmClassifier.ClassifyAsync(
            client, Endpoint, Model, cues, RequestedCategories, default);

        Assert.Empty(entries);
    }
}
