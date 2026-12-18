using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Filters;

/// <summary>
/// Schema-v3 series filter document validation matrix (series filters contract §1.3).
/// Also covers v1/v2 legacy behavior + the "episodes only on v3" guard.
/// </summary>
public sealed class SeriesFilterLoaderTests : IDisposable
{
    private static readonly string TestDir =
        Path.Combine(Path.GetTempPath(), "angelfin-series-loader-tests", Guid.NewGuid().ToString("N"));

    private const string ValidV3Json = """
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking-bad_2008",
          "revisionId": "rev-1",
          "work": { "tmdbId": 1396, "title": "Breaking Bad", "year": 2008, "mediaType": "series" },
          "episodes": [
            {
              "seasonNumber": 1, "episodeNumber": 1,
              "episodeTitle": "Pilot", "episodeTmdbId": 62085,
              "edition": { "name": "theatrical", "runtimeMs": 3480000 },
              "coverage": { "language": "complete" },
              "entries": [
                {
                  "startMs": 10000, "endMs": 12000,
                  "recommendedAction": "mute", "category": "language",
                  "severity": 3, "label": "Profanity"
                }
              ]
            },
            {
              "seasonNumber": 1, "episodeNumber": 2,
              "edition": { "name": "theatrical", "runtimeMs": 3000000 },
              "entries": []
            }
          ],
          "meta": { "label": "Family-friendly" }
        }
        """;

    private FilterLoader CreateLoader(FilterLoadOptions? options = null) =>
        new(NullLogger.Instance, options ?? new FilterLoadOptions { FilterDataDirectory = TestDir });

    private FilterDocument Parse(string json)
    {
        var doc = CreateLoader().TryParseJson(json, "memory");
        Assert.NotNull(doc);
        return doc!;
    }

    private string WriteDoc(string fileName, string json)
    {
        Directory.CreateDirectory(TestDir);
        var path = Path.Combine(TestDir, fileName);
        File.WriteAllText(path, json);
        return path;
    }

    private static string DocWithEpisode(string episodeJson, string workJson = "\"tmdbId\": 1396, \"title\": \"Breaking Bad\", \"year\": 2008, \"mediaType\": \"series\"", string? topLevelExtra = null) => $$"""
        {
          "schemaVersion": 3,
          "filterId": "flt_breaking-bad_2008",
          "work": { {{workJson}} },
          "episodes": [ {{episodeJson}} ]{{(topLevelExtra is null ? "" : ", " + topLevelExtra)}}
        }
        """;

    // ---- valid documents ----

    [Fact]
    public void ValidV3SeriesDoc_LoadsFromDirectory()
    {
        WriteDoc("series.json", ValidV3Json);
        var result = CreateLoader().LoadFromDirectory();

        var loaded = Assert.Single(result.Loaded);
        Assert.Empty(result.Quarantined);
        Assert.Equal(3, loaded.Document.SchemaVersion);
        Assert.Equal("flt_breaking-bad_2008", loaded.Document.FilterId);
        Assert.Equal(1396, loaded.Document.Work.TmdbId);
        Assert.Equal("series", loaded.Document.Work.MediaType);
        Assert.NotNull(loaded.Document.Episodes);
        Assert.Equal(2, loaded.Document.Episodes!.Count);
        var ep = loaded.Document.Episodes[0];
        Assert.Equal(1, ep.SeasonNumber);
        Assert.Equal(1, ep.EpisodeNumber);
        Assert.Equal("Pilot", ep.EpisodeTitle);
        Assert.Equal(62085, ep.EpisodeTmdbId);
        Assert.Equal(3480000, ep.Edition.RuntimeMs);
        Assert.Equal("theatrical", ep.Edition.Name);
        Assert.Equal("complete", ep.Coverage?.Language);
        Assert.Single(ep.Entries);
    }

    [Fact]
    public void ValidV3SeriesDoc_WithoutEpisodesEntries_IsValid()
    {
        var doc = Parse(ValidV3Json);
        Assert.Empty(CreateLoader().Validate(doc));
    }

    [Fact]
    public void V2Document_IsAccepted_LikeV1()
    {
        var json = """
            {
              "schemaVersion": 2,
              "filterId": "flt_v2",
              "work": { "tmdbId": 42, "title": "Movie", "mediaType": "movie" },
              "edition": { "runtimeMs": 3600000 },
              "entries": []
            }
            """;
        var doc = Parse(json);
        Assert.Empty(CreateLoader().Validate(doc));
    }

    [Fact]
    public void V3_TopLevelEditionRuntimeZero_IsIgnored()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 1000000 }, "entries": [] }
            """,
            topLevelExtra: "\"edition\": { \"runtimeMs\": 0 }"));
        Assert.Empty(CreateLoader().Validate(doc));
    }

    // ---- schema version ----

    [Fact]
    public void UnknownSchemaVersion_IsRejectedWithSupportedList()
    {
        var doc = Parse("""
            {
              "schemaVersion": 4,
              "filterId": "flt_v4",
              "work": { "tmdbId": 1, "title": "X", "mediaType": "movie" },
              "edition": { "runtimeMs": 1000 },
              "entries": []
            }
            """);
        var errors = CreateLoader().Validate(doc);
        var error = Assert.Single(errors);
        Assert.Equal("Unsupported schemaVersion 4 (supported: 1, 2, 3)", error);
    }

    [Fact]
    public void V1WithEpisodes_IsRejected()
    {
        var json = """
            {
              "schemaVersion": 1,
              "filterId": "flt_v1",
              "edition": { "runtimeMs": 3600000 },
              "entries": [],
              "episodes": [
                { "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }
              ]
            }
            """;
        var errors = CreateLoader().Validate(Parse(json));
        Assert.Contains(errors, e => e.Contains("episodes[] is only valid on schemaVersion 3 series documents"));
    }

    [Fact]
    public void V2WithEpisodes_IsRejected()
    {
        var json = """
            {
              "schemaVersion": 2,
              "filterId": "flt_v2",
              "edition": { "runtimeMs": 3600000 },
              "entries": [],
              "episodes": [
                { "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }
              ]
            }
            """;
        var errors = CreateLoader().Validate(Parse(json));
        Assert.Contains(errors, e => e.Contains("episodes[] is only valid on schemaVersion 3 series documents"));
    }

    // ---- work identity ----

    [Fact]
    public void V3_MissingWorkTmdbId_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            workJson: "\"title\": \"Breaking Bad\", \"mediaType\": \"series\""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("schemaVersion 3 requires work.tmdbId (the TMDB series id)"));
    }

    [Fact]
    public void V3_NonPositiveWorkTmdbId_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            workJson: "\"tmdbId\": 0, \"title\": \"Breaking Bad\", \"mediaType\": \"series\""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("work.tmdbId"));
    }

    [Fact]
    public void V3_MissingWorkTitle_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            workJson: "\"tmdbId\": 1396, \"mediaType\": \"series\""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("schemaVersion 3 requires work.title"));
    }

    [Fact]
    public void V3_WrongWorkMediaType_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            workJson: "\"tmdbId\": 1396, \"title\": \"Breaking Bad\", \"mediaType\": \"movie\""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("schemaVersion 3 requires work.mediaType \"series\""));
    }

    [Fact]
    public void V3_MediaTypeCompare_IsCaseInsensitive()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            workJson: "\"tmdbId\": 1396, \"title\": \"Breaking Bad\", \"mediaType\": \"Series\""));
        Assert.Empty(CreateLoader().Validate(doc));
    }

    // ---- episodes array ----

    [Fact]
    public void V3_MissingOrEmptyEpisodes_IsRejected()
    {
        var missing = Parse("""
            {
              "schemaVersion": 3,
              "filterId": "flt_x",
              "work": { "tmdbId": 1, "title": "X", "mediaType": "series" }
            }
            """);
        Assert.Contains(CreateLoader().Validate(missing), e => e.Contains("schemaVersion 3 requires a non-empty episodes[] array"));

        var empty = Parse("""
            {
              "schemaVersion": 3,
              "filterId": "flt_x",
              "work": { "tmdbId": 1, "title": "X", "mediaType": "series" },
              "episodes": []
            }
            """);
        Assert.Contains(CreateLoader().Validate(empty), e => e.Contains("schemaVersion 3 requires a non-empty episodes[] array"));
    }

    [Fact]
    public void V3_MissingSeasonNumber_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }"""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: seasonNumber is required"));
    }

    [Fact]
    public void V3_MissingEpisodeNumber_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }"""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: episodeNumber is required"));
    }

    [Fact]
    public void V3_NegativeCoordinates_AreRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": -1, "episodeNumber": -2, "edition": { "runtimeMs": 1000000 }, "entries": [] }"""));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: seasonNumber must be >= 0"));
        Assert.Contains(errors, e => e.Contains("episodes[0]: episodeNumber must be >= 0"));
    }

    [Fact]
    public void V3_EpisodeRuntimeZero_IsRejected_AndSkipsEntryChecks()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 0 },
              "entries": [ { "startMs": -5, "endMs": 10, "recommendedAction": "bogus", "category": "bogus", "severity": 9 } ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: edition.runtimeMs must be > 0"));
        Assert.DoesNotContain(errors, e => e.Contains("entries[0]"));
    }

    [Fact]
    public void V3_DuplicateEpisode_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[1]: duplicate episode S01E01"));
    }

    [Fact]
    public void V3_UnsortedEpisodes_AreRejected()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 2, "edition": { "runtimeMs": 1000000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[1]: episodes not sorted by (seasonNumber, episodeNumber)"));
    }

    [Fact]
    public void V3_UnsortedAcrossSeasons_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 2, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] },
            { "seasonNumber": 1, "episodeNumber": 5, "edition": { "runtimeMs": 1000000 }, "entries": [] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[1]: episodes not sorted by (seasonNumber, episodeNumber)"));
    }

    // ---- entries (shared v1 rules, per-episode runtime) ----

    [Fact]
    public void V3_EntryBeyondEpisodeRuntime_IsRejected_WithEpisodeEntryPrefix()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 100000 },
              "entries": [
                { "startMs": 90000, "endMs": 110000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: endMs 110000 exceeds edition runtimeMs 100000"));
    }

    [Fact]
    public void V3_OversizedInterval_IsRejected_WithEpisodeEntryPrefix()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 10000000 },
              "entries": [
                { "startMs": 0, "endMs": 700000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: single interval 700000ms exceeds cap 600000ms"));
    }

    [Fact]
    public void V3_UnknownActionOrCategory_IsRejected_WithEpisodeEntryPrefix()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 1000000 },
              "entries": [
                { "startMs": 1000, "endMs": 2000, "recommendedAction": "fastforward", "category": "jokes", "severity": 9 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: unknown recommendedAction"));
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: unknown category"));
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: severity 9 outside 1-5"));
    }

    [Fact]
    public void V3_UnsortedEntries_IsRejected_WithEpisodeEntryPrefix()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 1000000 },
              "entries": [
                { "startMs": 5000, "endMs": 6000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 1000, "endMs": 2000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[1]: entries not sorted by startMs"));
    }

    [Fact]
    public void V3_PerEpisodeCumulativeSkipCap_IsEnforced()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 7200000 },
              "entries": [
                { "startMs": 1000000, "endMs": 1600000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 2000000, "endMs": 2600000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 3000000, "endMs": 3600000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 4000000, "endMs": 4600000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: cumulative skip coverage") && e.Contains("hard cap"));
    }

    [Fact]
    public void V3_PerEpisodeCumulativeMuteCap_IsEnforced()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 6000000 },
              "entries": [
                { "startMs": 1000000, "endMs": 1600000, "recommendedAction": "mute", "category": "language", "severity": 2 },
                { "startMs": 2000000, "endMs": 2600000, "recommendedAction": "mute", "category": "language", "severity": 2 },
                { "startMs": 3000000, "endMs": 3600000, "recommendedAction": "mute", "category": "language", "severity": 2 },
                { "startMs": 4000000, "endMs": 4600000, "recommendedAction": "mute", "category": "language", "severity": 2 }
              ] }
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("episodes[0]: cumulative mute coverage") && e.Contains("hard cap"));
    }

    [Fact]
    public void V3_CumulativeCaps_ArePerEpisode_NotAcrossEpisodes()
    {
        // Each episode carries 20% skip coverage (under the 30% hard cap).
        // The series total would be 40% — capping per episode keeps this valid.
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 3600000 },
              "entries": [
                { "startMs": 0, "endMs": 360000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 400000, "endMs": 760000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] },
            { "seasonNumber": 1, "episodeNumber": 2,
              "edition": { "runtimeMs": 3600000 },
              "entries": [
                { "startMs": 0, "endMs": 360000, "recommendedAction": "skip", "category": "violence", "severity": 2 },
                { "startMs": 400000, "endMs": 760000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        Assert.Empty(CreateLoader().Validate(doc));
    }

    [Fact]
    public void V3_TopLevelEntriesNonEmpty_IsRejected()
    {
        var doc = Parse(DocWithEpisode(
            """{ "seasonNumber": 1, "episodeNumber": 1, "edition": { "runtimeMs": 1000000 }, "entries": [] }""",
            topLevelExtra: """
            "entries": [ { "startMs": 1000, "endMs": 2000, "recommendedAction": "skip", "category": "violence", "severity": 2 } ]
            """));
        var errors = CreateLoader().Validate(doc);
        Assert.Contains(errors, e => e.Contains("schemaVersion 3 entries must live in episodes[] (top-level entries must be empty)"));
    }

    [Fact]
    public void V3_RuntimeClamp_AppliesPerEpisode()
    {
        var doc = Parse(DocWithEpisode(
            """
            { "seasonNumber": 1, "episodeNumber": 1,
              "edition": { "runtimeMs": 7200000 },
              "entries": [
                { "startMs": 3500000, "endMs": 3700000, "recommendedAction": "skip", "category": "violence", "severity": 2 }
              ] }
            """));
        var options = new FilterLoadOptions
        {
            FilterDataDirectory = TestDir,
            RuntimeClampMs = 3_600_000
        };
        var errors = CreateLoader(options).Validate(doc, options);
        Assert.Contains(errors, e => e.Contains("episodes[0].entries[0]: endMs 3700000 exceeds edition runtimeMs 3600000"));
    }

    [Fact]
    public void V3_DoctoredNulls_NeverThrow()
    {
        var doc = Parse("""
            {
              "schemaVersion": 3,
              "filterId": "flt_null",
              "work": null,
              "episodes": [ null, { "seasonNumber": null, "episodeNumber": null, "edition": null, "entries": null } ]
            }
            """);
        var errors = CreateLoader().Validate(doc);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains("episodes[0]: episode block is required"));
        Assert.Contains(errors, e => e.Contains("episodes[1]: seasonNumber is required"));
        Assert.Contains(errors, e => e.Contains("episodes[1]: edition.runtimeMs must be > 0"));
    }

    public void Dispose()
    {
        if (Directory.Exists(TestDir))
        {
            Directory.Delete(TestDir, recursive: true);
        }
    }
}
