using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Local auto-deploy: completed generation drafts are published as local
/// filter documents — slug + filterId derivation, schema-v1 validation,
/// revision bump on differing overwrite, skip on identical content, and
/// error outcomes (never throws) for unreadable/invalid drafts.
/// </summary>
public sealed class GenerationDraftDeployerTests : IDisposable
{
    private const string FightClubDraftJson = """
        {"schemaVersion":1,"work":{"title":"Fight Club","year":1999},
         "edition":{"runtimeMs":7200000},
         "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly GenerationDraftDeployer _deployer = new(NullLogger.Instance);

    public GenerationDraftDeployerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-deployer-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string WriteDraft(string json, string name = "draft.json")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>Item facts carrying provider ids; Fight Club is TMDB 550.</summary>
    private static GenerationItemInfo Item(long? tmdb = 550, string? imdb = "tt0137523")
    {
        var ids = new Dictionary<string, string>();
        if (tmdb is long t)
        {
            ids["Tmdb"] = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (imdb is not null)
        {
            ids["Imdb"] = imdb;
        }

        return new GenerationItemInfo("item-1", "Fight Club", 1999, "Video", 7_200_000, ids);
    }

    [Fact]
    public void DerivesSlugFilterIdAndFileName_FromWorkTitleAndYear()
    {
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, Item());

        Assert.True(outcome.Ok);
        Assert.Null(outcome.Error);
        Assert.Equal("flt_fight_club_1999", outcome.FilterId);
        Assert.Equal("fight-club.json", outcome.FileName);

        var path = Path.Combine(_filterDir, "fight-club.json");
        Assert.True(File.Exists(path));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("flt_fight_club_1999", doc.RootElement.GetProperty("filterId").GetString());
        Assert.Equal("Fight Club", doc.RootElement.GetProperty("work").GetProperty("title").GetString());

        // The written document loads through the regular directory scan.
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        var result = loader.LoadFromDirectory();
        var loaded = Assert.Single(result.Loaded);
        Assert.Equal("flt_fight_club_1999", loaded.Document.FilterId);
        Assert.Empty(loader.Validate(loaded.Document));
    }

    [Fact]
    public void TitleWithoutYear_DerivesFilterIdWithoutYearSegment()
    {
        var outcome = _deployer.Deploy(
            WriteDraft("""{"schemaVersion":1,"work":{"title":"Wuthering Heights"},"edition":{"runtimeMs":7200000},"entries":[]}"""),
            _filterDir,
            Item(tmdb: 1316092, imdb: null));

        Assert.True(outcome.Ok);
        Assert.Equal("flt_wuthering_heights", outcome.FilterId);
        Assert.Equal("wuthering-heights.json", outcome.FileName);
    }

    [Fact]
    public void DraftCarryingFilterId_ReusesIt()
    {
        var outcome = _deployer.Deploy(
            WriteDraft("""{"schemaVersion":1,"filterId":"flt_custom","work":{"title":"Fight Club","year":1999},"edition":{"runtimeMs":7200000},"entries":[]}"""),
            _filterDir,
            Item());

        Assert.True(outcome.Ok);
        Assert.Equal("flt_custom", outcome.FilterId);
        // The file name still follows the title-slug convention.
        Assert.Equal("fight-club.json", outcome.FileName);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal("flt_custom", doc.RootElement.GetProperty("filterId").GetString());
    }

    [Fact]
    public void NewDocument_WritesRevisionOne()
    {
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, Item());

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(1, doc.RootElement.GetProperty("revision").GetInt32());
    }

    [Fact]
    public void ChangedContent_OverwritesWithRevisionBump()
    {
        var draftPath = WriteDraft(FightClubDraftJson);
        Assert.True(_deployer.Deploy(draftPath, _filterDir, Item()).Ok);

        var changed = FightClubDraftJson.Replace(
            "\"endMs\":2000", "\"endMs\":3000");
        File.WriteAllText(draftPath, changed);

        var outcome = _deployer.Deploy(draftPath, _filterDir, Item());

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(2, doc.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(3000, doc.RootElement.GetProperty("entries")[0].GetProperty("endMs").GetInt32());
    }

    [Fact]
    public void IdenticalContent_SkipsWrite()
    {
        var draftPath = WriteDraft(FightClubDraftJson);
        Assert.True(_deployer.Deploy(draftPath, _filterDir, Item()).Ok);

        var path = Path.Combine(_filterDir, "fight-club.json");
        var beforeWriteUtc = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(path, beforeWriteUtc);
        var contentBefore = File.ReadAllText(path);

        var outcome = _deployer.Deploy(draftPath, _filterDir, Item());

        Assert.True(outcome.Ok);
        Assert.Equal("flt_fight_club_1999", outcome.FilterId);
        Assert.Equal(contentBefore, File.ReadAllText(path));
        Assert.Equal(beforeWriteUtc, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void InvalidJson_ReturnsErrorOutcome_WritesNothing()
    {
        var outcome = _deployer.Deploy(WriteDraft("{ definitely not json"), _filterDir);

        Assert.False(outcome.Ok);
        Assert.NotNull(outcome.Error);
        Assert.Null(outcome.FilterId);
        Assert.Null(outcome.FileName);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void DraftWithoutTitleOrFilterId_ReturnsErrorOutcome()
    {
        var outcome = _deployer.Deploy(
            WriteDraft("""{"schemaVersion":1,"work":{"year":1999},"edition":{"runtimeMs":7200000},"entries":[]}"""),
            _filterDir,
            Item());

        Assert.False(outcome.Ok);
        Assert.Contains("work.title", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void UnreadableDraft_ReturnsErrorOutcome_NeverThrows()
    {
        var outcome = _deployer.Deploy(Path.Combine(_dir, "missing-draft.json"), _filterDir);

        Assert.False(outcome.Ok);
        Assert.Contains("unreadable", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void UnwritableTargetDirectory_ReturnsErrorOutcome_NeverThrows()
    {
        // A regular file where the filter directory should be created.
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "not a directory");

        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), Path.Combine(blocker, "filters"));

        Assert.False(outcome.Ok);
        Assert.NotNull(outcome.Error);
    }

    [Fact]
    public void NullTargetDirectory_ReturnsErrorOutcome_NeverThrows()
    {
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), null);

        Assert.False(outcome.Ok);
        Assert.Contains("directory", outcome.Error);
    }

    [Fact]
    public void TitlesCollapseRepeatedSeparators_InSlugAndFileName()
    {
        var outcome = _deployer.Deploy(
            WriteDraft("""{"schemaVersion":1,"work":{"title":"The  Good,  the Bad & the Ugly!","year":1966},"edition":{"runtimeMs":7200000},"entries":[]}"""),
            _filterDir,
            Item(tmdb: 429, imdb: "tt0060196"));

        Assert.True(outcome.Ok);
        Assert.Equal("flt_the_good_the_bad_the_ugly_1966", outcome.FilterId);
        Assert.Equal("the-good-the-bad-the-ugly.json", outcome.FileName);
    }

    [Fact]
    public void StampsProviderIds_FromItemFacts_WhenDraftLacksThem()
    {
        // Drafts speak Jellyfin shapes (no tmdb) — the deployer stamps ids
        // from the resolved item so edition matching can confirm the match.
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, Item());

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(550, doc.RootElement.GetProperty("work").GetProperty("tmdbId").GetInt64());
        Assert.Equal("tt0137523", doc.RootElement.GetProperty("work").GetProperty("imdbId").GetString());
    }

    [Fact]
    public void DraftAlreadyCarryingIds_LeftUntouched()
    {
        var draft = """{"schemaVersion":1,"work":{"title":"Fight Club","year":1999,"tmdbId":999,"imdbId":"tt9999999"},"edition":{"runtimeMs":7200000},"entries":[]}""";
        var outcome = _deployer.Deploy(WriteDraft(draft), _filterDir, Item());

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(999, doc.RootElement.GetProperty("work").GetProperty("tmdbId").GetInt64());
        Assert.Equal("tt9999999", doc.RootElement.GetProperty("work").GetProperty("imdbId").GetString());
    }

    [Fact]
    public void MissingTmdbOnDraftAndItem_FailsClosed_WritesNothing()
    {
        // A deployed filter without work.tmdbId can NEVER match (edition
        // predicate requires it on both sides) — deployment must refuse.
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, Item(tmdb: null));

        Assert.False(outcome.Ok);
        Assert.NotNull(outcome.Error);
        Assert.Contains("TMDB", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void ItemWithoutProviderIds_FailsClosed_WritesNothing()
    {
        var itemNoIds = new GenerationItemInfo("item-1", "Fight Club", 1999, "Video", 7_200_000, null);
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, itemNoIds);

        Assert.False(outcome.Ok);
        Assert.Contains("TMDB", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    // ---- series deploy (schemaVersion 3, series filters wave 2) --------------

    private const string SeriesDraftJson = """
        {"schemaVersion":3,"filterId":"flt_breaking_bad_2008",
         "work":{"tmdbId":1396,"title":"Breaking Bad","year":2008,"mediaType":"series"},
         "episodes":[{"seasonNumber":1,"episodeNumber":1,"episodeTitle":"Pilot",
           "edition":{"name":"theatrical","runtimeMs":3480000,"frameRate":23.976,"audioLanguage":"en"},
           "coverage":{"language":"complete","sexNudity":"notAnalyzed","violence":"notAnalyzed","substances":"notAnalyzed","misc":"notAnalyzed"},
           "entries":[{"startMs":1000,"endMs":2000,"recommendedAction":"mute","category":"language","severity":2,"label":"x","provenance":{"source":"wordlist","confidence":0.8,"reviewed":false}}]}],
         "meta":{"language":"en","license":"CC-BY-4.0","counts":{"mute":1,"skip":0},
           "method":{"vision":false,"subtitles":true,"llm":false},
           "generatedBy":{"pipeline":"angelfin-llm-vision","model":"model-a","generatedAt":"2026-12-18T12:00:00.0000000+00:00"}}}
        """;

    private static GenerationItemInfo SeriesItem(long? tmdb = 1396, string? imdb = "tt0903747")
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tmdb is long t)
        {
            ids["Tmdb"] = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (imdb is not null)
        {
            ids["Imdb"] = imdb;
        }

        return new GenerationItemInfo("series-1", "Breaking Bad", 2008, "Series", null, ids);
    }

    [Fact]
    public void DeploySeries_WritesSlugFile_CleanV3Json_AndLoadsThroughDirectoryScan()
    {
        var outcome = _deployer.DeploySeries(SeriesDraftJson, _filterDir, SeriesItem());

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Null(outcome.Error);
        Assert.Equal("flt_breaking_bad_2008", outcome.FilterId);
        Assert.Equal("breaking-bad.json", outcome.FileName);

        var path = Path.Combine(_filterDir, "breaking-bad.json");
        Assert.True(File.Exists(path));
        using var raw = JsonDocument.Parse(File.ReadAllText(path));
        var root = raw.RootElement;
        var keys = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        // Clean v3 JSON: no top-level edition/entries/coverage.
        Assert.Equal(new[] { "episodes", "filterId", "meta", "revision", "schemaVersion", "work" }, keys);
        Assert.False(root.TryGetProperty("edition", out _));
        Assert.False(root.TryGetProperty("entries", out _));
        Assert.False(root.TryGetProperty("coverage", out _));
        Assert.Equal(1, root.GetProperty("revision").GetInt32());
        Assert.Equal("series", root.GetProperty("work").GetProperty("mediaType").GetString());
        Assert.Equal("tt0903747", root.GetProperty("work").GetProperty("imdbId").GetString());
        Assert.Equal(1, root.GetProperty("episodes").GetArrayLength());
        // generatedBy preserved across the parse/re-serialize round trip.
        var generatedBy = root.GetProperty("meta").GetProperty("generatedBy");
        Assert.Equal("angelfin-llm-vision", generatedBy.GetProperty("pipeline").GetString());
        Assert.Equal("model-a", generatedBy.GetProperty("model").GetString());
        Assert.Equal("2026-12-18T12:00:00.0000000+00:00", generatedBy.GetProperty("generatedAt").GetString());

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
        var result = loader.LoadFromDirectory();
        var loaded = Assert.Single(result.Loaded);
        Assert.Equal(3, loaded.Document.SchemaVersion);
        Assert.Equal("flt_breaking_bad_2008", loaded.Document.FilterId);
        Assert.Single(loaded.Document.Episodes!);
        Assert.Empty(loader.Validate(loaded.Document));
        // generatedBy round-trips through FilterMeta.GeneratedBy on the parsed model.
        Assert.NotNull(loaded.Document.Meta?.GeneratedBy);
        Assert.Equal("angelfin-llm-vision", loaded.Document.Meta!.GeneratedBy!.Pipeline);
        Assert.Equal("model-a", loaded.Document.Meta.GeneratedBy.Model);
        Assert.Equal("2026-12-18T12:00:00.0000000+00:00", loaded.Document.Meta.GeneratedBy.GeneratedAt);
    }

    [Fact]
    public void FilterLoader_ParsesMetaGeneratedBy_IntoFilterDocumentModel()
    {
        var doc = new FilterLoader(NullLogger.Instance, new FilterLoadOptions())
            .TryParseJson(SeriesDraftJson, "series-draft");

        Assert.NotNull(doc);
        Assert.NotNull(doc!.Meta?.GeneratedBy);
        Assert.Equal("angelfin-llm-vision", doc.Meta!.GeneratedBy!.Pipeline);
        Assert.Equal("model-a", doc.Meta.GeneratedBy.Model);
        Assert.Equal("2026-12-18T12:00:00.0000000+00:00", doc.Meta.GeneratedBy.GeneratedAt);
    }

    [Fact]
    public void Deploy_MovieDraft_SerializedJsonHasNoGeneratedByKey()
    {
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir, Item());

        Assert.True(outcome.Ok, outcome.Error);
        var written = File.ReadAllText(Path.Combine(_filterDir, "fight-club.json"));
        Assert.DoesNotContain("generatedBy", written);
        var parsed = new FilterLoader(NullLogger.Instance, new FilterLoadOptions())
            .TryParseJson(written, "movie");
        Assert.Null(parsed?.Meta?.GeneratedBy);
    }

    [Fact]
    public void DeploySeries_IdenticalContent_SkipsWrite_ChangedContentBumpsRevision()
    {
        Assert.True(_deployer.DeploySeries(SeriesDraftJson, _filterDir, SeriesItem()).Ok);
        var path = Path.Combine(_filterDir, "breaking-bad.json");
        var beforeWriteUtc = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(path, beforeWriteUtc);
        var contentBefore = File.ReadAllText(path);

        Assert.True(_deployer.DeploySeries(SeriesDraftJson, _filterDir, SeriesItem()).Ok);
        Assert.Equal(contentBefore, File.ReadAllText(path));
        Assert.Equal(beforeWriteUtc, File.GetLastWriteTimeUtc(path));

        var changed = SeriesDraftJson.Replace("\"endMs\":2000", "\"endMs\":3000");
        var outcome = _deployer.DeploySeries(changed, _filterDir, SeriesItem());

        Assert.True(outcome.Ok, outcome.Error);
        using var raw = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(2, raw.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(3000, raw.RootElement.GetProperty("episodes")[0].GetProperty("entries")[0].GetProperty("endMs").GetInt32());
        // Still clean v3 JSON after revision bump.
        Assert.False(raw.RootElement.TryGetProperty("edition", out _));
    }

    [Fact]
    public void DeploySeries_InvalidDocument_FailsClosed_WritesNothing()
    {
        // Entry beyond the episode runtime fails schema-v3 validation.
        var invalid = SeriesDraftJson.Replace("\"endMs\":2000", "\"endMs\":99999999");
        var outcome = _deployer.DeploySeries(invalid, _filterDir, SeriesItem());

        Assert.False(outcome.Ok);
        Assert.NotNull(outcome.Error);
        Assert.Contains("series draft failed validation", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void DeploySeries_BlankDirectory_FailsWithMovieWording()
    {
        var outcome = _deployer.DeploySeries(SeriesDraftJson, null);

        Assert.False(outcome.Ok);
        Assert.Equal("filter data directory is not configured", outcome.Error);
    }

    [Fact]
    public void DeploySeries_MissingTmdb_FailsClosed()
    {
        var noTmdb = SeriesDraftJson
            .Replace("\"tmdbId\":1396,", string.Empty);
        var outcome = _deployer.DeploySeries(noTmdb, _filterDir, SeriesItem(tmdb: null));

        Assert.False(outcome.Ok);
        Assert.NotNull(outcome.Error);
        Assert.Contains("TMDB", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public void DeploySeries_DraftWithoutTmdb_StampsFromSeriesItem()
    {
        var noTmdb = SeriesDraftJson.Replace("\"tmdbId\":1396,", string.Empty);
        var outcome = _deployer.DeploySeries(noTmdb, _filterDir, SeriesItem());

        Assert.True(outcome.Ok, outcome.Error);
        using var raw = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "breaking-bad.json")));
        Assert.Equal(1396, raw.RootElement.GetProperty("work").GetProperty("tmdbId").GetInt64());
    }

    [Fact]
    public void DeploySeries_MalformedJson_FailsClosed()
    {
        var outcome = _deployer.DeploySeries("{ definitely not json", _filterDir, SeriesItem());

        Assert.False(outcome.Ok);
        Assert.Contains("parsing", outcome.Error);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }
}
