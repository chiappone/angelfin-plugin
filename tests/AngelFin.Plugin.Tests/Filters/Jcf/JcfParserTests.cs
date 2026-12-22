using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters.Jcf;

namespace AngelFin.Plugin.Tests.Filters.Jcf;

public sealed class JcfParserTests
{
    [Fact]
    public void GladiatorFixture_Parses140CuesAndNoteMetadata()
    {
        var text = File.ReadAllText(JcfFixturePaths.Resolve("gladiator.jcf"));

        var doc = JcfParser.Parse(text);

        Assert.Equal(140, doc.Cues.Count);
        Assert.Equal("Gladiator", doc.Title);
        Assert.Equal(2000, doc.Year);
        Assert.Equal("tt0172495", doc.ImdbId);
        Assert.Contains("vidangel.com", doc.Source);
        Assert.Equal(0, doc.SkippedMalformed);

        var first = doc.Cues[0];
        Assert.Equal(0, first.StartMs);
        Assert.Equal(60_000, first.EndMs);
        Assert.Equal("Structural.Credits", first.Category);
        Assert.Equal("both", first.Channel);
        Assert.Equal("skip", first.Action);
        Assert.Equal("Opening Credits", first.Description);

        Assert.Contains(doc.Cues, c => c.Category == "Violence.Gore");
        Assert.Contains(doc.Cues, c => c.Category == "Language.RacialAndBigotedSlurs");
    }

    [Fact]
    public void S01E01Fixture_Parses52CuesAndNoteMetadata()
    {
        var text = File.ReadAllText(JcfFixturePaths.Resolve("s01e01.jcf"));

        var doc = JcfParser.Parse(text);

        Assert.Equal(52, doc.Cues.Count);
        Assert.Equal("Stranger Things - S01E01 - Chapter One: The Vanishing Of Will Byers", doc.Title);
        Assert.Equal(2016, doc.Year);
        Assert.Equal("tt4574334", doc.ImdbId);
        Assert.Contains("vidangel.com", doc.Source);
        Assert.Equal(0, doc.SkippedMalformed);
        Assert.Contains(doc.Cues, c => c.Category == "Language.Blasphemy" && c.Channel == "audio");
        Assert.Contains(doc.Cues, c => c.Category == "Substances.Tobacco");
    }

    [Fact]
    public void LegacyMovieContentFilterHeader_ParsesCategoryIntensityChannelLines()
    {
        const string text = """
            WEBVTT MovieContentFilter

            NOTE
            TITLE Legacy Film
            YEAR 1999
            IMDB tt0000001

            00:01:02.000 --> 00:01:05.000
            VIOLENCE=3=video
            SEX=2=audio
            LANGUAGE=1=both
            DRUGS=1=
            """;

        var doc = JcfParser.Parse(text);

        Assert.Equal("Legacy Film", doc.Title);
        Assert.Equal(1999, doc.Year);
        Assert.Equal("tt0000001", doc.ImdbId);
        Assert.Equal(4, doc.Cues.Count);
        Assert.All(doc.Cues, c =>
        {
            Assert.Equal(62_000, c.StartMs);
            Assert.Equal(65_000, c.EndMs);
            Assert.Equal("skip", c.Action);
            Assert.Null(c.Description);
        });
        Assert.Equal(("VIOLENCE", "video"), (doc.Cues[0].Category, doc.Cues[0].Channel));
        Assert.Equal(("SEX", "audio"), (doc.Cues[1].Category, doc.Cues[1].Channel));
        Assert.Equal(("LANGUAGE", "both"), (doc.Cues[2].Category, doc.Cues[2].Channel));
        Assert.Equal(("DRUGS", ""), (doc.Cues[3].Category, doc.Cues[3].Channel));
        Assert.Equal(0, doc.SkippedMalformed);
    }

    [Fact]
    public void BomCrlfAndLeadingBlankLines_AreTolerated()
    {
        var text = "\uFEFF\r\n\r\nWEBVTT JCF\r\n\r\nNOTE\r\nTITLE Bom Test\r\nYEAR 2021\r\nIMDB tt9999999\r\nSOURCE local\r\n\r\n" +
                   "00:00:01.000 --> 00:00:02.500\r\ncategory: Violence.Mild\r\nchannel: video\r\naction: skip\r\ndescription: spaced   out\r\n";

        var doc = JcfParser.Parse(text);

        Assert.Equal("Bom Test", doc.Title);
        Assert.Equal(2021, doc.Year);
        Assert.Equal("tt9999999", doc.ImdbId);
        Assert.Equal("local", doc.Source);
        var cue = Assert.Single(doc.Cues);
        Assert.Equal(1000, cue.StartMs);
        Assert.Equal(2500, cue.EndMs);
        Assert.Equal("Violence.Mild", cue.Category);
        Assert.Equal("video", cue.Channel);
        Assert.Equal("skip", cue.Action);
        Assert.Equal("spaced   out", cue.Description);
    }

    [Fact]
    public void ShortMinuteSecondTimestamps_AreParsed()
    {
        const string text = """
            WEBVTT JCF

            00:10.000 --> 00:12.500
            category: Language.GeneralProfanity
            channel: audio
            action: mute
            """;

        var cue = Assert.Single(JcfParser.Parse(text).Cues);

        Assert.Equal(10_000, cue.StartMs);
        Assert.Equal(12_500, cue.EndMs);
    }

    [Fact]
    public void MalformedCueBlocksAndUnknownLines_AreSkippedAndCounted()
    {
        const string text = """
            WEBVTT JCF

            00:00:01.000 --> 00:00:02.000
            category: Language.GeneralProfanity
            channel: audio
            action: mute
            description: d*mn

            00:00:03.000 --> 00:00:04.000
            channel: video
            action: skip
            description: missing category

            00:00:bad --> 00:00:05.000
            category: Violence.Mild
            channel: video
            action: skip

            stray unknown line

            00:00:06.000 --> 00:00:07.000
            category: Violence.Mild
            channel: video
            action: skip
            description: ok
            """;

        var doc = JcfParser.Parse(text);

        Assert.Equal(2, doc.Cues.Count);
        Assert.Equal("Language.GeneralProfanity", doc.Cues[0].Category);
        Assert.Equal("Violence.Mild", doc.Cues[1].Category);
        Assert.Equal(3, doc.SkippedMalformed);
    }

    [Fact]
    public void NonWebVttInput_IsRejectedWithFormatException()
    {
        Assert.Throws<FormatException>(() => JcfParser.Parse("1\n00:00:01,000 --> 00:00:02,000\nHello\n"));
        Assert.Throws<FormatException>(() => JcfParser.Parse("WEBVTT\n\n00:00:01.000 --> 00:00:02.000\n"));
        Assert.Throws<FormatException>(() => JcfParser.Parse("WEBVTT SomethingElse\n"));
        Assert.Throws<FormatException>(() => JcfParser.Parse("   \n\r\n "));
    }
}
