using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Filters.Jcf;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Filters.Jcf;

public sealed class JcfToFilterDocumentConverterTests
{
    private static FilterLoader CreateLoader() =>
        new(NullLogger.Instance, new FilterLoadOptions());

    private static JcfTargetContext MovieTarget(long runtimeMs, string filterId = "jcf_movie_test") => new()
    {
        TmdbId = 98,
        ImdbId = "tt0172495",
        Title = "Gladiator",
        Year = 2000,
        RuntimeMs = runtimeMs,
        FilterId = filterId,
        SourceFileName = "gladiator.jcf"
    };

    [Fact]
    public void GladiatorFixture_ConvertsToSchemaV1_WithMappingAndCounts()
    {
        var parsed = JcfParser.Parse(File.ReadAllText(JcfFixturePaths.Resolve("gladiator.jcf")));

        var result = JcfToFilterDocumentConverter.Convert(parsed, MovieTarget(8_924_000));

        var doc = result.Document;
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal("movie", doc.Work.MediaType);
        Assert.Equal(98, doc.Work.TmdbId);
        Assert.Equal("tt0172495", doc.Work.ImdbId);
        Assert.Equal("Gladiator", doc.Work.Title);
        Assert.Equal(2000, doc.Work.Year);
        Assert.Equal("jcf_movie_test", doc.FilterId);
        Assert.Equal(1, doc.Revision);
        Assert.Null(doc.RevisionId);
        Assert.Equal("jcf", doc.Edition.Name);
        Assert.Equal(8_924_000, doc.Edition.RuntimeMs);
        Assert.Null(doc.Episodes);

        Assert.Equal(2, result.DroppedStructural);
        Assert.Equal(0, result.DroppedCapped);
        Assert.Equal(0, result.SkippedMalformed);
        Assert.Equal(138, result.EntryCount);
        Assert.Equal(doc.Entries.Count, result.EntryCount);

        Assert.Equal("JCF import", doc.Meta!.Label);
        Assert.Contains("vidangel.com", doc.Meta.Description);
        Assert.Equal(
            doc.Entries.Count(e => e.RecommendedAction == "mute"),
            doc.Meta.Counts!.Mute);
        Assert.Equal(
            doc.Entries.Count(e => e.RecommendedAction == "skip"),
            doc.Meta.Counts.Skip);

        Assert.Equal("partial", doc.Coverage!.Language);
        Assert.Equal("partial", doc.Coverage.SexNudity);
        Assert.Equal("partial", doc.Coverage.Violence);
        Assert.Equal("partial", doc.Coverage.Substances);
        Assert.Equal("partial", doc.Coverage.Misc);

        Assert.All(doc.Entries, entry =>
        {
            Assert.DoesNotContain("structural", entry.Category, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(entry.RecommendedAction, new[] { "mute", "skip" });
            Assert.Contains(entry.Category, new[] { "language", "sexNudity", "violence", "substances", "misc" });
            Assert.NotNull(entry.Subcategory);
            Assert.InRange(entry.Severity, 1, 5);
            Assert.NotNull(entry.Provenance);
            Assert.Equal("imported", entry.Provenance!.Source);
            Assert.False(entry.Provenance.Reviewed);
            Assert.Null(entry.Provenance.Confidence);
        });

        // Spot-check normative mappings from the real fixture.
        var profanity = Assert.Single(doc.Entries, e => e.Label == "h*ll");
        Assert.Equal("language", profanity.Category);
        Assert.Equal("general-profanity", profanity.Subcategory);
        Assert.Equal(2, profanity.Severity);
        Assert.Equal("mute", profanity.RecommendedAction);
        Assert.Equal(336_000, profanity.StartMs);
        Assert.Equal(337_000, profanity.EndMs);

        var graphicViolence = Assert.Single(
            doc.Entries,
            e => e.Label == "Fire and flaming arrows rain down on a group of men.");
        Assert.Equal("violence", graphicViolence.Category);
        Assert.Equal("graphic", graphicViolence.Subcategory);
        Assert.Equal(4, graphicViolence.Severity);
        Assert.Equal("skip", graphicViolence.RecommendedAction);

        Assert.Contains(doc.Entries, e => e.Subcategory == "gore" && e.Severity == 5);
        Assert.Contains(doc.Entries, e => e.Subcategory == "partial-nudity" && e.Severity == 3);
        Assert.Contains(doc.Entries, e => e.Subcategory == "physical-intimacy" && e.Severity == 3);
        Assert.Contains(doc.Entries, e => e.Subcategory == "sexual-assault" && e.Severity == 5);
        Assert.Contains(doc.Entries, e => e.Subcategory == "explicit-words"
            && e.Category == "sexNudity" && e.Severity == 4);
        Assert.Contains(doc.Entries, e => e.Subcategory == "racial-and-bigoted-slurs" && e.Severity == 4);
        Assert.Contains(doc.Entries, e => e.Subcategory == "events"
            && e.Category == "misc" && e.Severity == 2);
        Assert.Contains(doc.Entries, e => e.Subcategory == "mild" && e.Category == "violence" && e.Severity == 2);
    }

    [Theory]
    [InlineData(8_924_000)]
    [InlineData(9_300_000)]
    public void GladiatorConversion_PassesFilterLoaderValidation(long runtimeMs)
    {
        var parsed = JcfParser.Parse(File.ReadAllText(JcfFixturePaths.Resolve("gladiator.jcf")));

        var result = JcfToFilterDocumentConverter.Convert(parsed, MovieTarget(runtimeMs));

        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void LegacyAndSyntheticCategories_ActionsAndSeverities_MapNormatively()
    {
        var cues = new[]
        {
            new JcfCue { StartMs = 0, EndMs = 1_000, Category = "VIOLENCE", Channel = "audio", Action = "skip" },
            new JcfCue { StartMs = 1_000, EndMs = 2_000, Category = "SEX", Channel = "video", Action = "mute" },
            new JcfCue { StartMs = 2_000, EndMs = 3_000, Category = "LANGUAGE", Channel = "both", Action = "skip" },
            new JcfCue { StartMs = 3_000, EndMs = 4_000, Category = "DRUGS", Channel = "", Action = "mute" },
            new JcfCue { StartMs = 4_000, EndMs = 5_000, Category = "SUBSTANCES", Channel = "", Action = "skip" },
            new JcfCue { StartMs = 5_000, EndMs = 6_000, Category = "FEAR", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 6_000, EndMs = 7_000, Category = "MYSTERY", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 7_000, EndMs = 8_000, Category = "SexualReferences.ExplicitWords", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 8_000, EndMs = 9_000, Category = "SexualReferences.ContextualDialogue", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 9_000, EndMs = 10_000, Category = "SexAndNudity.Mild", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 10_000, EndMs = 11_000, Category = "Medical.BodilyFunctions", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 11_000, EndMs = 12_000, Category = "Violence.Disturbing", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 12_000, EndMs = 13_000, Category = "Violence.Gore", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 13_000, EndMs = 14_000, Category = "Substances.IllegalDrugs", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 14_000, EndMs = 15_000, Category = "Language.Blasphemy", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 15_000, EndMs = 16_000, Category = "Violence.JumpScares", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 16_000, EndMs = 17_000, Category = "Substances.Alcohol", Channel = "audio", Action = "mute" },
            new JcfCue { StartMs = 17_000, EndMs = 18_000, Category = "SexAndNudity.FullNudity", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 18_000, EndMs = 19_000, Category = "SexAndNudity.ImpliedSex", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 19_000, EndMs = 20_000, Category = "SexAndNudity.Graphic", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 20_000, EndMs = 21_000, Category = "SexualReferences.Visuals", Channel = "video", Action = "skip" },
            new JcfCue { StartMs = 21_000, EndMs = 22_000, Category = "Language.RacialAndBigotedSlurs", Channel = "audio", Action = "mute" }
        };
        var document = new JcfDocument { Cues = cues };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 123,
            Title = "Mapping Test",
            RuntimeMs = 1_000_000,
            FilterId = "jcf_mapping"
        });

        var entries = result.Document.Entries.ToDictionary(e => e.StartMs);
        Assert.Equal(22, entries.Count);

        AssertEntry(entries[0], "violence", null, "mute", 3, "Violence");
        AssertEntry(entries[1_000], "sexNudity", null, "skip", 3, "Sex nudity");
        AssertEntry(entries[2_000], "language", null, "skip", 3, "Language");
        AssertEntry(entries[3_000], "substances", null, "mute", 3, "Substances");
        AssertEntry(entries[4_000], "substances", null, "skip", 3, "Substances");
        AssertEntry(entries[5_000], "misc", null, "skip", 3, "Misc");
        AssertEntry(entries[6_000], "misc", null, "mute", 3, "Misc");
        AssertEntry(entries[7_000], "sexNudity", "explicit-words", "mute", 4, "Explicit words");
        AssertEntry(entries[8_000], "sexNudity", "contextual-dialogue", "mute", 2, "Contextual dialogue");
        AssertEntry(entries[9_000], "sexNudity", "mild", "skip", 1, "Mild");
        AssertEntry(entries[10_000], "misc", "bodily-functions", "skip", 1, "Bodily functions");
        AssertEntry(entries[11_000], "violence", "disturbing", "skip", 5, "Disturbing");
        AssertEntry(entries[12_000], "violence", "gore", "skip", 5, "Gore");
        AssertEntry(entries[13_000], "substances", "illegal-drugs", "mute", 3, "Illegal drugs");
        AssertEntry(entries[14_000], "language", "blasphemy", "mute", 3, "Blasphemy");
        AssertEntry(entries[15_000], "violence", "jump-scares", "skip", 2, "Jump scares");
        AssertEntry(entries[16_000], "substances", "alcohol", "mute", 2, "Alcohol");
        AssertEntry(entries[17_000], "sexNudity", "full-nudity", "skip", 4, "Full nudity");
        AssertEntry(entries[18_000], "sexNudity", "implied-sex", "skip", 3, "Implied sex");
        AssertEntry(entries[19_000], "sexNudity", "graphic", "skip", 5, "Graphic");
        AssertEntry(entries[20_000], "sexNudity", "visuals", "skip", 2, "Visuals");
        AssertEntry(entries[21_000], "language", "racial-and-bigoted-slurs", "mute", 4, "Racial and bigoted slurs");

        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void Labels_CollapseWhitespace_TruncateAt240_AndFallBackToHumanizedTaxonomy()
    {
        var longDescription = new string('x', 300);
        var document = new JcfDocument
        {
            Cues = new[]
            {
                new JcfCue { StartMs = 0, EndMs = 1_000, Category = "Violence.Gore", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 2_000, EndMs = 3_000, Category = "Language.GeneralProfanity", Channel = "audio", Action = "mute", Description = "   " },
                new JcfCue { StartMs = 4_000, EndMs = 5_000, Category = "Violence.Mild", Channel = "video", Action = "skip", Description = longDescription },
                new JcfCue { StartMs = 6_000, EndMs = 7_000, Category = "Language.GeneralProfanity", Channel = "audio", Action = "mute", Description = "  hello \n\t world   again " }
            }
        };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 321,
            Title = "Label Test",
            RuntimeMs = 1_000_000,
            FilterId = "jcf_label"
        });

        var labels = result.Document.Entries.OrderBy(e => e.StartMs).Select(e => e.Label).ToList();
        Assert.Equal("Gore", labels[0]);
        Assert.Equal("General profanity", labels[1]);
        Assert.Equal(240, labels[2]!.Length);
        Assert.Equal(new string('x', 240), labels[2]);
        Assert.Equal("hello world again", labels[3]);
        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void IntervalLongerThan600Seconds_IsSplitIntoSubIntervals()
    {
        var document = new JcfDocument
        {
            Cues = new[]
            {
                new JcfCue
                {
                    StartMs = 100_000,
                    EndMs = 1_600_000,
                    Category = "Violence.Moderate",
                    Channel = "video",
                    Action = "skip",
                    Description = "long interval"
                }
            }
        };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 456,
            Title = "Split Test",
            RuntimeMs = 10_000_000,
            FilterId = "jcf_split"
        });

        var entries = result.Document.Entries.OrderBy(e => e.StartMs).ToList();
        Assert.Equal(3, entries.Count);
        Assert.Equal((100_000L, 700_000L), (entries[0].StartMs, entries[0].EndMs));
        Assert.Equal((700_000L, 1_300_000L), (entries[1].StartMs, entries[1].EndMs));
        Assert.Equal((1_300_000L, 1_600_000L), (entries[2].StartMs, entries[2].EndMs));
        Assert.All(entries, entry =>
        {
            Assert.True(entry.EndMs - entry.StartMs <= JcfToFilterDocumentConverter.MaxSingleIntervalMs);
            Assert.Equal("violence", entry.Category);
            Assert.Equal("moderate", entry.Subcategory);
            Assert.Equal(3, entry.Severity);
            Assert.Equal("long interval", entry.Label);
        });
        Assert.Equal(0, result.DroppedCapped);
        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void OverCapClamp_DropsChronologicalSuffixUntilBothActionsFit()
    {
        var document = new JcfDocument
        {
            Cues = new[]
            {
                new JcfCue { StartMs = 0, EndMs = 200_000, Category = "Violence.Moderate", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 300_000, EndMs = 700_000, Category = "Violence.Moderate", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 800_000, EndMs = 1_000_000, Category = "Language.GeneralProfanity", Channel = "audio", Action = "mute" }
            }
        };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 789,
            Title = "Cap Test",
            RuntimeMs = 1_000_000,
            FilterId = "jcf_cap"
        });

        // Skip total 600k > 500k cap: drop the last skip (400k) and the mute
        // (200k mute still under 30% cap but suffix trimming removes it first
        // while skip is over cap), leaving only the first (200k ≤ 50%).
        Assert.Equal(2, result.DroppedCapped);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(200_000, entry.EndMs);
        Assert.Equal(1, result.Document.Meta!.Counts!.Skip);
        Assert.Equal(0, result.Document.Meta.Counts.Mute);
        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void Caps_AtExactlyFiftyPercentSkip_AndThirtyPercentMute_AreKept()
    {
        var document = new JcfDocument
        {
            Cues = new[]
            {
                new JcfCue { StartMs = 0, EndMs = 200_000, Category = "Violence.Moderate", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 300_000, EndMs = 600_000, Category = "Violence.Moderate", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 700_000, EndMs = 1_000_000, Category = "Language.GeneralProfanity", Channel = "audio", Action = "mute" }
            }
        };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 790,
            Title = "Cap Boundary",
            RuntimeMs = 1_000_000,
            FilterId = "jcf_cap_boundary"
        });

        // Skip total = 500k = exactly 50%; mute total = 300k = exactly 30%.
        Assert.Equal(0, result.DroppedCapped);
        Assert.Equal(3, result.EntryCount);
        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void EndNotAfterStart_IsNormalized_AndOutOfRangeEntriesAreDropped()
    {
        var document = new JcfDocument
        {
            Cues = new[]
            {
                new JcfCue { StartMs = 5_000, EndMs = 4_000, Category = "Violence.Mild", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 4_000, EndMs = 4_000, Category = "Violence.Mild", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 2_000_000, EndMs = 2_001_000, Category = "Violence.Mild", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 1_000_000, EndMs = 1_000_500, Category = "Violence.Mild", Channel = "video", Action = "skip" },
                new JcfCue { StartMs = 999_000, EndMs = 1_100_000, Category = "Violence.Mild", Channel = "video", Action = "skip" }
            }
        };

        var result = JcfToFilterDocumentConverter.Convert(document, new JcfTargetContext
        {
            TmdbId = 800,
            Title = "Range Test",
            RuntimeMs = 1_000_000,
            FilterId = "jcf_range"
        });

        var entries = result.Document.Entries.OrderBy(e => e.StartMs).ToList();
        Assert.Equal(3, entries.Count);
        Assert.Equal((4_000L, 5_000L), (entries[0].StartMs, entries[0].EndMs));
        Assert.Equal((5_000L, 6_000L), (entries[1].StartMs, entries[1].EndMs));
        Assert.Equal((999_000L, 1_000_000L), (entries[2].StartMs, entries[2].EndMs));
        Assert.Equal(0, result.DroppedCapped);
        Assert.Empty(CreateLoader().Validate(result.Document));
    }

    [Fact]
    public void EpisodeTarget_EmitsSchemaV3SeriesDocument_ThatValidatesAndConfirms()
    {
        var parsed = JcfParser.Parse(File.ReadAllText(JcfFixturePaths.Resolve("s01e01.jcf")));
        var target = new JcfTargetContext
        {
            TmdbId = 66732,
            ImdbId = "tt4574334",
            Title = "Stranger Things",
            Year = 2016,
            RuntimeMs = 2_880_000,
            FilterId = "jcf_episode_test",
            SeasonNumber = 1,
            EpisodeNumber = 1,
            EpisodeTitle = "Chapter One",
            SourceFileName = "s01e01.jcf"
        };

        var result = JcfToFilterDocumentConverter.Convert(parsed, target);

        var doc = result.Document;
        Assert.Equal(3, doc.SchemaVersion);
        Assert.Equal("series", doc.Work.MediaType);
        Assert.Equal(66732, doc.Work.TmdbId);
        Assert.Equal("Stranger Things", doc.Work.Title);
        Assert.Equal(2016, doc.Work.Year);
        Assert.Empty(doc.Entries);
        Assert.Null(doc.Coverage);
        Assert.Equal(3, result.DroppedStructural);

        var episode = Assert.Single(doc.Episodes!);
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(1, episode.EpisodeNumber);
        Assert.Equal("Chapter One", episode.EpisodeTitle);
        Assert.Equal("jcf", episode.Edition.Name);
        Assert.Equal(2_880_000, episode.Edition.RuntimeMs);
        Assert.Equal("partial", episode.Coverage!.Language);
        Assert.Equal("partial", episode.Coverage.Misc);
        Assert.Equal(
            episode.Entries.Count(e => e.RecommendedAction == "mute"),
            doc.Meta!.Counts!.Mute);
        Assert.Equal(
            episode.Entries.Count(e => e.RecommendedAction == "skip"),
            doc.Meta.Counts.Skip);
        Assert.Equal(result.EntryCount, episode.Entries.Count);
        Assert.Empty(CreateLoader().Validate(doc));

        var snapshot = new SessionSnapshot
        {
            EventType = SessionEventType.PlaybackStart,
            SessionId = "series-sess-1",
            ItemId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            TmdbId = "62085",
            ImdbId = "tt4574334",
            SeriesTmdbId = "66732",
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Title = "Chapter One",
            ProductionYear = 2016,
            RuntimeMs = 2_880_000,
            ObservedAtUtc = DateTimeOffset.UtcNow
        };
        var decision = EditionMatchService.Decide(snapshot, doc);
        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.NotNull(decision.Episode);
    }

    [Fact]
    public void TargetValidation_RequiresTmdbIdRuntimeAndPairedEpisodeCoordinates()
    {
        var document = new JcfDocument();
        Assert.Throws<ArgumentException>(() => JcfToFilterDocumentConverter.Convert(
            document, new JcfTargetContext { TmdbId = null, RuntimeMs = 1000, FilterId = "jcf_x" }));
        Assert.Throws<ArgumentException>(() => JcfToFilterDocumentConverter.Convert(
            document, new JcfTargetContext { TmdbId = 1, RuntimeMs = 0, FilterId = "jcf_x" }));
        Assert.Throws<ArgumentException>(() => JcfToFilterDocumentConverter.Convert(
            document, new JcfTargetContext { TmdbId = 1, RuntimeMs = 1000, FilterId = " " }));
        Assert.Throws<ArgumentException>(() => JcfToFilterDocumentConverter.Convert(
            document, new JcfTargetContext
            {
                TmdbId = 1, RuntimeMs = 1000, FilterId = "jcf_x", SeasonNumber = 1
            }));
    }

    private static void AssertEntry(
        FilterEntry entry,
        string category,
        string? subcategory,
        string action,
        int severity,
        string label)
    {
        Assert.Equal(category, entry.Category);
        Assert.Equal(subcategory, entry.Subcategory);
        Assert.Equal(action, entry.RecommendedAction);
        Assert.Equal(severity, entry.Severity);
        Assert.Equal(label, entry.Label);
        Assert.Equal("imported", entry.Provenance!.Source);
        Assert.False(entry.Provenance.Reviewed);
        Assert.Null(entry.Provenance.Confidence);
    }
}
