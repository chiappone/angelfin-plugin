using AngelFin.Plugin.Generation.Analysis.Vision;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

public sealed class VisionParserTests
{
    [Theory]
    [InlineData("```json\n[]\n```")]
    [InlineData("```\n[]\n```")]
    [InlineData("[]")]
    [InlineData("{\"hits\": []}")]
    [InlineData("{\"segments\": []}")]
    [InlineData("<think>Looking closely at every tile... nothing found.</think>\n```json\n[]\n```")]
    [InlineData("<THINK>No intimate scenes</THINK>\n{\"segments\": []}")]
    public void ParseSweepReply_EmptyVariants_AreValidZeroHitResponses(string raw)
    {
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);
        Assert.NotNull(parsed);
        Assert.Empty(parsed);
        Assert.True(VisionSweepService.HasRecognizableSweepResult(raw));
    }

    [Fact]
    public void ParseSweepReply_MarkdownFencedTupleArray_ParsesAndClampsZeroIndexed()
    {
        const string raw = "```json\n[\n  [9, 1],\n  [-2, 15],\n  [9, 1]\n]\n```";
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.Count);
        Assert.Equal((9, 1), (parsed[0].Row, parsed[0].Col));
        Assert.Equal((0, 9), (parsed[1].Row, parsed[1].Col));
    }

    [Fact]
    public void ParseSweepReply_ObjectListAndSegments_ParsesAndClamps()
    {
        const string raw = """
            <think>Found two frames</think>
            ```json
            {"segments": [{"row": 1, "col": 8, "type": "nudity", "confidence": 0.9, "desc": "bedroom"}, {"row": 99, "col": -5}]}
            ```
            """;
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.Count);
        Assert.Equal((1, 8, "nudity", 0.9, "bedroom"),
            (parsed[0].Row, parsed[0].Col, parsed[0].Type, parsed[0].Confidence, parsed[0].Desc));
        Assert.Equal((9, 0, "sexual"), (parsed[1].Row, parsed[1].Col, parsed[1].Type));
    }

    [Fact]
    public void ParseConfirmTileResponse_HandlesFencesAndThinkBlocks()
    {
        const string raw = "<think>Looks like armor</think>\n```json\n{\"confirmed\": false, \"reason\": \"soldier in armor\"}\n```";
        var (confirmed, reason) = VisionSweepService.ParseConfirmTileResponse(raw);
        Assert.False(confirmed);
        Assert.Equal("soldier in armor", reason);

        var (ok, okReason) = VisionSweepService.ParseConfirmTileResponse("{\"confirmed\": true, \"reason\": \"kissing scene\"}");
        Assert.True(ok);
        Assert.Equal("kissing scene", okReason);
    }
}
