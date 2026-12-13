using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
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

    [Fact]
    public void DerivesSlugFilterIdAndFileName_FromWorkTitleAndYear()
    {
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir);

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
            _filterDir);

        Assert.True(outcome.Ok);
        Assert.Equal("flt_wuthering_heights", outcome.FilterId);
        Assert.Equal("wuthering-heights.json", outcome.FileName);
    }

    [Fact]
    public void DraftCarryingFilterId_ReusesIt()
    {
        var outcome = _deployer.Deploy(
            WriteDraft("""{"schemaVersion":1,"filterId":"flt_custom","work":{"title":"Fight Club","year":1999},"edition":{"runtimeMs":7200000},"entries":[]}"""),
            _filterDir);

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
        var outcome = _deployer.Deploy(WriteDraft(FightClubDraftJson), _filterDir);

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(1, doc.RootElement.GetProperty("revision").GetInt32());
    }

    [Fact]
    public void ChangedContent_OverwritesWithRevisionBump()
    {
        var draftPath = WriteDraft(FightClubDraftJson);
        Assert.True(_deployer.Deploy(draftPath, _filterDir).Ok);

        var changed = FightClubDraftJson.Replace(
            "\"endMs\":2000", "\"endMs\":3000");
        File.WriteAllText(draftPath, changed);

        var outcome = _deployer.Deploy(draftPath, _filterDir);

        Assert.True(outcome.Ok);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_filterDir, "fight-club.json")));
        Assert.Equal(2, doc.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(3000, doc.RootElement.GetProperty("entries")[0].GetProperty("endMs").GetInt32());
    }

    [Fact]
    public void IdenticalContent_SkipsWrite()
    {
        var draftPath = WriteDraft(FightClubDraftJson);
        Assert.True(_deployer.Deploy(draftPath, _filterDir).Ok);

        var path = Path.Combine(_filterDir, "fight-club.json");
        var beforeWriteUtc = DateTime.UtcNow.AddDays(-2);
        File.SetLastWriteTimeUtc(path, beforeWriteUtc);
        var contentBefore = File.ReadAllText(path);

        var outcome = _deployer.Deploy(draftPath, _filterDir);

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
            _filterDir);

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
            _filterDir);

        Assert.True(outcome.Ok);
        Assert.Equal("flt_the_good_the_bad_the_ugly_1966", outcome.FilterId);
        Assert.Equal("the-good-the-bad-the-ugly.json", outcome.FileName);
    }
}
