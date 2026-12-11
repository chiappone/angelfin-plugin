using System.Linq;
using AngelFin.Plugin.Generation.Analysis;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis;

/// <summary>
/// Parser fixtures hand-derived from the legacy TS
/// (AngelFinApp/src/lib/subtitle-parser.ts), including its timestamp quirks.
/// </summary>
public sealed class SubtitleParserTests
{
    [Fact]
    public void Srt_BasicCues_ParsedWithJoinedText()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:03,500
            Hello world

            2
            00:00:04,000 --> 00:00:06,000
            Second cue
            second line

            3
            00:00:07,000 --> 00:00:09,000
            Last one

            """;

        var cues = SubtitleParser.Parse(srt);

        Assert.Equal(3, cues.Count);
        Assert.Equal(1, cues[0].Index);
        Assert.Equal(1000, cues[0].StartMs);
        Assert.Equal(3500, cues[0].EndMs);
        Assert.Equal("Hello world", cues[0].Text);
        // Multi-line cue text is joined with a single space (TS behavior).
        Assert.Equal(2, cues[1].Index);
        Assert.Equal(4000, cues[1].StartMs);
        Assert.Equal(6000, cues[1].EndMs);
        Assert.Equal("Second cue second line", cues[1].Text);
        Assert.Equal(3, cues[2].Index);
    }

    [Fact]
    public void Vtt_LongFormTimestamps_Parsed()
    {
        const string vtt = """
            WEBVTT

            01:02:03.456 --> 01:02:05.000
            Long form cue

            """;

        var cues = SubtitleParser.Parse(vtt);

        var cue = Assert.Single(cues);
        // ((1*60+2)*60+3)*1000 + 456
        Assert.Equal(3_723_456, cue.StartMs);
        Assert.Equal(((1 * 60 + 2) * 60 + 5) * 1000L, cue.EndMs);
        Assert.Equal("Long form cue", cue.Text);
    }

    [Fact]
    public void Vtt_ShortFormTimestamps_Parsed()
    {
        const string vtt = """
            WEBVTT

            01:02.500 --> 02:03.000
            Short form cue

            """;

        var cues = SubtitleParser.Parse(vtt);

        var cue = Assert.Single(cues);
        Assert.Equal((1 * 60 + 2) * 1000L + 500, cue.StartMs);
        Assert.Equal((2 * 60 + 3) * 1000L, cue.EndMs);
    }

    [Fact]
    public void Vtt_BomPrefix_StillDetectedAsVtt()
    {
        // JS trim() strips U+FEFF, so a BOM-prefixed file is detected as VTT.
        var vtt = '\uFEFF' + "WEBVTT\n\n00:01.000 --> 00:02.000\nHi\n";
        var cues = SubtitleParser.Parse(vtt);

        var cue = Assert.Single(cues);
        Assert.Equal(1000, cue.StartMs);
        Assert.Equal(2000, cue.EndMs);
    }

    [Fact]
    public void Srt_FractionalMs_Quirk_PaddedRight()
    {
        // TS: ms group "5" → padEnd(3,'0') → "500". ".5" therefore means 500ms.
        const string srt = """
            1
            00:00:01.5 --> 00:00:02.50
            Quirk cue

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal(1500, cue.StartMs);
        // "50" → "500" → 500ms as well.
        Assert.Equal(2500, cue.EndMs);
    }

    [Fact]
    public void Srt_FourDigitMilliseconds_TruncatedToThree()
    {
        // TS: m[4].padEnd(3,'0').slice(0,3) — "1234" → "123" → 123ms.
        const string srt = """
            1
            00:00:01,1234 --> 00:00:02,9999
            Truncated ms

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal(1123, cue.StartMs);
        Assert.Equal(2999, cue.EndMs);
    }

    [Fact]
    public void Srt_TimestampsMatchUnanchored_AroundGarbage()
    {
        // The TS regex is unanchored: a timestamp embedded in surrounding junk
        // still parses; junk without a timestamp yields null and drops the cue.
        const string srt = """
            1
            junk (00:00:02,000) --> junk 00:00:03,000 end
            Matched anywhere

            2
            no timestamps on this line at all
            Dropped

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal(2000, cue.StartMs);
        Assert.Equal(3000, cue.EndMs);
        Assert.Equal("Matched anywhere", cue.Text);
    }

    [Fact]
    public void HtmlTags_Stripped_AndEmptyTextDropped()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:02,000
            <b>Bold</b> and <i>italic</i>

            2
            00:00:03,000 --> 00:00:04,000
            <i></i>

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal("Bold and italic", cue.Text);
    }

    [Fact]
    public void DigitOnlyLines_SkippedFromCueBody()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:02,000
            42
            real text
            7

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal("real text", cue.Text);
    }

    [Fact]
    public void Crlf_AndWhitespaceSeparatedBlocks_Handled()
    {
        var srt = "1\r\n00:00:01,000 --> 00:00:02,000\r\nFirst\r\n\r\n\r\n2\r\n00:00:03,000 --> 00:00:04,000\r\nSecond\r\n";
        var cues = SubtitleParser.Parse(srt);

        Assert.Equal(2, cues.Count);
        Assert.Equal("First", cues[0].Text);
        Assert.Equal(3000, cues[1].StartMs);
    }

    [Fact]
    public void BlocksWithoutTimingLine_AreSkipped()
    {
        const string srt = """
            Just some stray text

            1
            00:00:01,000 --> 00:00:02,000
            Real cue

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal("Real cue", cue.Text);
    }

    [Fact]
    public void MalformedTimestamps_DropTheCue()
    {
        const string srt = """
            1
            00:00:aa,000 --> 00:00:02,000
            Bad start

            2
            00:00:01,000 --> 01:02
            Bad end (VTT short form is not valid SRT)

            3
            00:00:01,000 --> 00:00:02,000
            Good cue

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal("Good cue", cue.Text);
        // Indices are assigned in emission order — dropped cues don't consume one.
        Assert.Equal(1, cue.Index);
    }

    [Fact]
    public void TimingLineEndingWithArrow_DropsCue()
    {
        // TS: split('-->') on "00:00:01,000 -->" gives endStr undefined → skip.
        const string srt = """
            1
            00:00:01,000 -->
            Orphan arrow

            """;

        Assert.Empty(SubtitleParser.Parse(srt));
    }

    [Fact]
    public void EmptyAndNullFreeInput_ProducesNoCues()
    {
        Assert.Empty(SubtitleParser.Parse(string.Empty));
        Assert.Empty(SubtitleParser.Parse("   \n\n  \n"));
    }

    [Fact]
    public void TextContainingArrow_InTextLine_DoesNotBreakParsing()
    {
        // The '-->' inside a text line after the timing line is ignored.
        const string srt = """
            1
            00:00:01,000 --> 00:00:02,000
            He said a --> b to me

            """;

        var cues = SubtitleParser.Parse(srt);

        var cue = Assert.Single(cues);
        Assert.Equal("He said a --> b to me", cue.Text);
    }

    [Fact]
    public void Indices_AreSequentialFromOne()
    {
        var srt = string.Concat(
            Enumerable.Range(1, 5).Select(i =>
                $"{i}\n00:00:{i:D2},000 --> 00:00:{i:D2},500\nCue {i}\n\n"));

        var cues = SubtitleParser.Parse(srt);

        Assert.Equal(5, cues.Count);
        Assert.Equal(Enumerable.Range(1, 5), cues.Select(c => c.Index));
        Assert.Equal("Cue 3", cues[2].Text);
    }
}
