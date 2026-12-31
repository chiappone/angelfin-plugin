using System;
using System.Collections.Generic;
using System.Text.Json;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// PLG-105 ingest mapping (live finding 2026-12-11): the registry schema-v1
/// validator requires filterId/work.tmdbId/edition.name which the assembled
/// draft intentionally lacks — the mapper stamps them from item facts.
/// </summary>
public sealed class CommunityIngestMapperTests
{
    private const string DraftJson = """
        {"schemaVersion":1,"filterId":"","work":{"title":"Crimes and Misdemeanors","year":1989,"mediaType":"Video"},
         "edition":{"runtimeMs":6241083},"coverage":{"language":"complete"},
         "entries":[{"startMs":197030,"endMs":199370,"recommendedAction":"mute","category":"language",
           "subcategory":"profanity","severity":2,"label":"x","provenance":{"source":"wordlist","reviewed":false}}]}
        """;

    private static readonly GenerationItemInfo Item = new(
        "8af072029ec9ad15807918b918b4b3b6", "Crimes and Misdemeanors", 1989, "Video", 6241083,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tmdb"] = "555368",
            ["Imdb"] = "tt0099378"
        });

    [Fact]
    public void MapsPlaceholderFilterId_Tmdb_Movie_EditionName()
    {
        var ok = CommunityIngestMapper.TryBuildIngestDocument(DraftJson, Item, out var json, out var error);

        Assert.True(ok, error);
        Assert.Null(error);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("pending-ingest", root.GetProperty("filterId").GetString());
        var work = root.GetProperty("work");
        Assert.Equal(555368, work.GetProperty("tmdbId").GetInt32());
        Assert.Equal("movie", work.GetProperty("mediaType").GetString());
        Assert.Equal("tt0099378", work.GetProperty("imdbId").GetString());
        Assert.Equal("theatrical", root.GetProperty("edition").GetProperty("name").GetString());
        // untouched passthrough
        Assert.Equal("Crimes and Misdemeanors", work.GetProperty("title").GetString());
        Assert.Equal(6241083, root.GetProperty("edition").GetProperty("runtimeMs").GetInt64());
        Assert.Equal(1, root.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public void PreservesExistingEditionName_AndCaseInsensitiveProviderLookup()
    {
        var draft = DraftJson.Replace("\"runtimeMs\":6241083", "\"runtimeMs\":6241083,\"name\":\"director's cut\"");
        var lower = new GenerationItemInfo(
            Item.ItemId, Item.Title, Item.Year, Item.MediaType, Item.RuntimeMs,
            new Dictionary<string, string> { ["tmdb"] = "555368" });

        var ok = CommunityIngestMapper.TryBuildIngestDocument(draft, lower, out var json, out _);

        Assert.True(ok);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("director's cut", doc.RootElement.GetProperty("edition").GetProperty("name").GetString());
        Assert.Equal(555368, doc.RootElement.GetProperty("work").GetProperty("tmdbId").GetInt32());
    }

    [Fact]
    public void MissingItem_ReturnsFalse_WithClearError()
    {
        var ok = CommunityIngestMapper.TryBuildIngestDocument(DraftJson, null, out _, out var error);

        Assert.False(ok);
        Assert.Contains("TMDB", error);
    }

    [Fact]
    public void ItemWithoutTmdb_ReturnsFalse_WithClearError()
    {
        var noTmdb = new GenerationItemInfo(
            "x", "t", null, "Video", null,
            new Dictionary<string, string> { ["Imdb"] = "tt0000001" });

        var ok = CommunityIngestMapper.TryBuildIngestDocument(DraftJson, noTmdb, out _, out var error);

        Assert.False(ok);
        Assert.Contains("TMDB", error);
    }

    [Fact]
    public void InvalidDraftJson_ReturnsFalse()
    {
        var ok = CommunityIngestMapper.TryBuildIngestDocument("{not json", Item, out _, out var error);

        Assert.False(ok);
        Assert.Contains("JSON", error);
    }

    [Fact]
    public void LegacyDraftWithoutSummary_MapsWithoutAddingFilteredContentSummary()
    {
        const string legacyDraft = """
            {"schemaVersion":1,"filterId":"","work":{"title":"Legacy Movie","year":2001,"mediaType":"Video"},
             "edition":{"runtimeMs":6000000},
             "meta":{"description":"Generated in-plugin from subtitles — no vision analysis.",
                     "counts":{"mute":1,"skip":0},
                     "method":{"vision":false,"subtitles":true,"llm":false}},
             "entries":[{"startMs":1000,"endMs":2000,"recommendedAction":"mute","category":"language",
               "subcategory":"profanity","severity":2,"label":"x","provenance":{"source":"wordlist","reviewed":false}}]}
            """;
        var item = new GenerationItemInfo(
            "legacy-item", "Legacy Movie", 2001, "Video", 6000000,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "555369" });

        var ok = CommunityIngestMapper.TryBuildIngestDocument(legacyDraft, item, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        var meta = doc.RootElement.GetProperty("meta");
        Assert.False(meta.TryGetProperty("filteredContentSummary", out _));
        Assert.Equal("Generated in-plugin from subtitles — no vision analysis.", meta.GetProperty("description").GetString());
        Assert.Equal(1, meta.GetProperty("counts").GetProperty("mute").GetInt32());
        Assert.False(meta.GetProperty("method").GetProperty("vision").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    // ---- series ingest mapping (schemaVersion 3, series filters wave 2) ------

    private const string SeriesDraftJson = """
        {"schemaVersion":3,"filterId":"pending-ingest",
         "work":{"tmdbId":1396,"title":"Breaking Bad","year":2008,"mediaType":"series"},
         "episodes":[{"seasonNumber":1,"episodeNumber":1,"episodeTitle":"Pilot",
           "edition":{"name":"theatrical","runtimeMs":3480000},
           "coverage":{"language":"complete"},
           "entries":[{"startMs":1000,"endMs":2000,"recommendedAction":"mute","category":"language","severity":2}]}],
         "meta":{"license":"CC-BY-4.0","language":"en","counts":{"mute":1,"skip":0},
           "method":{"vision":false,"subtitles":true,"llm":false}}}
        """;

    private static readonly GenerationItemInfo SeriesItem = new(
        "series-1", "Breaking Bad", 2008, "Series", null,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tmdb"] = "1396",
            ["Imdb"] = "tt0903747"
        });

    [Fact]
    public void SeriesMapper_StampsSeriesMediaType_PlaceholderFilterId_PreservesEpisodesAndMeta()
    {
        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(
            SeriesDraftJson, SeriesItem, out var json, out var error);

        Assert.True(ok, error);
        Assert.Null(error);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("pending-ingest", root.GetProperty("filterId").GetString());
        var work = root.GetProperty("work");
        Assert.Equal("series", work.GetProperty("mediaType").GetString());
        Assert.Equal(1396, work.GetProperty("tmdbId").GetInt64());
        Assert.Equal("tt0903747", work.GetProperty("imdbId").GetString());
        Assert.Equal("Breaking Bad", work.GetProperty("title").GetString());
        Assert.Equal(1, root.GetProperty("episodes").GetArrayLength());
        Assert.Equal("Pilot", root.GetProperty("episodes")[0].GetProperty("episodeTitle").GetString());
        Assert.Equal("CC-BY-4.0", root.GetProperty("meta").GetProperty("license").GetString());
        // Episodes / meta untouched; no top-level edition/entries added.
        Assert.False(root.TryGetProperty("edition", out _));
        Assert.False(root.TryGetProperty("entries", out _));
    }

    [Fact]
    public void SeriesMapper_FilterIdOverride_ReplacesPlaceholder_AndForcesSeriesMediaType()
    {
        var draft = SeriesDraftJson.Replace("\"mediaType\":\"series\"", "\"mediaType\":\"movie\"");
        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(
            draft, SeriesItem, out var json, out var error, filterIdOverride: "flt_existing_chain");

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("flt_existing_chain", doc.RootElement.GetProperty("filterId").GetString());
        Assert.Equal("series", doc.RootElement.GetProperty("work").GetProperty("mediaType").GetString());
    }

    [Fact]
    public void SeriesMapper_MissingDraftTmdb_StampsFromSeriesItem()
    {
        var draft = SeriesDraftJson.Replace("\"tmdbId\":1396,", string.Empty);
        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(draft, SeriesItem, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1396, doc.RootElement.GetProperty("work").GetProperty("tmdbId").GetInt64());
    }

    [Fact]
    public void SeriesMapper_MissingTmdbEverywhere_ReturnsFalse()
    {
        var draft = SeriesDraftJson.Replace("\"tmdbId\":1396,", string.Empty);
        var itemWithoutTmdb = new GenerationItemInfo(
            "series-1", "Breaking Bad", 2008, "Series", null,
            new Dictionary<string, string> { ["Imdb"] = "tt0903747" });

        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(draft, itemWithoutTmdb, out _, out var error);

        Assert.False(ok);
        Assert.Contains("work.tmdbId", error);
    }

    [Fact]
    public void SeriesMapper_ImdbStampedWhenAbsent_AndExistingPreserved()
    {
        var draft = SeriesDraftJson.Replace(
            "\"tmdbId\":1396,",
            "\"tmdbId\":1396,\"imdbId\":\"tt9999999\",");
        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(draft, SeriesItem, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("tt9999999", doc.RootElement.GetProperty("work").GetProperty("imdbId").GetString());
    }

    [Fact]
    public void SeriesMapper_MalformedJson_AndMissingWork_ReturnFalse()
    {
        Assert.False(CommunityIngestMapper.TryBuildSeriesIngestDocument("{not json", SeriesItem, out _, out var badJsonError));
        Assert.Contains("not valid JSON", badJsonError);

        Assert.False(CommunityIngestMapper.TryBuildSeriesIngestDocument("{\"schemaVersion\":3}", SeriesItem, out _, out var noWorkError));
        Assert.Contains("missing the work object", noWorkError);
    }

    // ---- Wave 4: synchronization fingerprint carry-through ----------------

    [Fact]
    public void MovieMapper_CarriesMetaSynchronizationBlockIntoRegistryPayload()
    {
        var syncJson = JsonSerializer.Serialize(
            FingerprintTestFixtures.ValidFingerprint(runtimeMs: 6_241_083));
        var draft = DraftJson.Replace(
            "\"entries\":",
            $"\"meta\":{{\"synchronization\":{syncJson}}},\"entries\":");

        var ok = CommunityIngestMapper.TryBuildIngestDocument(draft, Item, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        var sync = doc.RootElement.GetProperty("meta").GetProperty("synchronization");
        Assert.Equal(1, sync.GetProperty("version").GetInt32());
        Assert.Equal("subtitle-timing", sync.GetProperty("method").GetString());
        Assert.Equal(6_241_083, sync.GetProperty("sourceRuntimeMs").GetInt64());
        Assert.Equal(4, sync.GetProperty("windows").GetArrayLength());
    }

    [Fact]
    public void SeriesMapper_CarriesEpisodeSynchronizationBlockIntoRegistryPayload()
    {
        var syncJson = JsonSerializer.Serialize(
            FingerprintTestFixtures.ValidFingerprint(runtimeMs: 3_480_000));
        var draft = SeriesDraftJson.Replace(
            "\"coverage\":{\"language\":\"complete\"},",
            $"\"coverage\":{{\"language\":\"complete\"}},\"synchronization\":{syncJson},");

        var ok = CommunityIngestMapper.TryBuildSeriesIngestDocument(
            draft, SeriesItem, out var json, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(json);
        var sync = doc.RootElement.GetProperty("episodes")[0].GetProperty("synchronization");
        Assert.Equal(1, sync.GetProperty("version").GetInt32());
        Assert.Equal("subtitle-timing", sync.GetProperty("method").GetString());
        Assert.Equal(3_480_000, sync.GetProperty("sourceRuntimeMs").GetInt64());
        Assert.Equal(4, sync.GetProperty("windows").GetArrayLength());
    }
}
