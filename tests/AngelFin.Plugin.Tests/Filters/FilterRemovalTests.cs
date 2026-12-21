using System;
using System.IO;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Filters;

/// <summary>
/// Local filter document deletion helper: matches parsed top-level filterId
/// properties (Ordinal value, case-insensitive property name) among top-level
/// *.json files and deletes ONLY matched files inside the filter data
/// directory; never touches anything outside it.
/// </summary>
public sealed class FilterRemovalTests : IDisposable
{
    private readonly string _dir;

    public FilterRemovalTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-filter-removal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string MovieJson(string filterId, string title = "Fight Club", int? year = 1999, string propertyName = "filterId") =>
        $$"""
        {
          "schemaVersion": 1,
          "{{propertyName}}": "{{filterId}}",
          "revisionId": "rev-1",
          "work": { "title": "{{title}}", "year": {{(year is int y ? y.ToString() : "null")}}, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 8280000 },
          "entries": []
        }
        """;

    private string Write(string fileName, string content)
    {
        var path = Path.Combine(_dir, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void DeletesMatchingFile_LeavesSibling()
    {
        var match = Write("flt_fight_club_1999.json", MovieJson("flt_fight_club_1999"));
        var sibling = Write("flt_other_2001.json", MovieJson("flt_other_2001", "Other Film", 2001));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_fight_club_1999");

        Assert.True(result.Ok);
        Assert.Equal("flt_fight_club_1999", result.FilterId);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal("flt_fight_club_1999.json", result.FileName);
        Assert.Null(result.Error);
        Assert.False(File.Exists(match));
        Assert.True(File.Exists(sibling));
    }

    [Fact]
    public void TwoFilesWithSameFilterId_DeletesBoth()
    {
        var first = Write("flt_dup_a.json", MovieJson("flt_dup"));
        var second = Write("flt_dup_b.json", MovieJson("flt_dup"));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_dup");

        Assert.True(result.Ok);
        Assert.Equal(2, result.FilesDeleted);
        Assert.NotNull(result.FileName);
        Assert.Null(result.Error);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void NoMatch_ReturnsFailureWithError()
    {
        var existing = Write("flt_other.json", MovieJson("flt_other"));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_missing");

        Assert.False(result.Ok);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Null(result.FileName);
        Assert.Equal("no filter file found for filterId flt_missing", result.Error);
        Assert.True(File.Exists(existing));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankOrNullId_ReturnsRequiredError(string? filterId)
    {
        var result = FilterRemoval.DeleteFilterFiles(_dir, filterId);

        Assert.False(result.Ok);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Null(result.FileName);
        Assert.Equal("filterId is required", result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NullOrBlankDirectory_ReturnsUnavailable(string? directory)
    {
        var result = FilterRemoval.DeleteFilterFiles(directory, "flt_any");

        Assert.False(result.Ok);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Null(result.FileName);
        Assert.Equal("filter data directory unavailable", result.Error);
    }

    [Fact]
    public void MissingDirectory_ReturnsUnavailable()
    {
        var missing = Path.Combine(_dir, "does-not-exist");

        var result = FilterRemoval.DeleteFilterFiles(missing, "flt_any");

        Assert.False(result.Ok);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal("filter data directory unavailable", result.Error);
    }

    [Fact]
    public void MalformedJsonFile_IsSkippedWithoutThrowing()
    {
        var malformed = Write("broken.json", "{ not valid json !!!");
        var valid = Write("flt_good.json", MovieJson("flt_good"));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_good");

        Assert.True(result.Ok);
        Assert.Equal(1, result.FilesDeleted);
        Assert.True(File.Exists(malformed));
        Assert.False(File.Exists(valid));
    }

    [Fact]
    public void CaseVariantPropertyName_StillMatches()
    {
        var match = Write("flt_case.json", MovieJson("flt_case", propertyName: "FilterId"));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_case");

        Assert.True(result.Ok);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal("flt_case.json", result.FileName);
        Assert.False(File.Exists(match));
    }

    [Fact]
    public void NonJsonFiles_AreNeverDeleted()
    {
        var notes = Write("notes.txt", "filterId flt_txt");
        var backup = Write("x.json.bak", MovieJson("flt_bak"));

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_txt");

        Assert.False(result.Ok);
        Assert.Equal(0, result.FilesDeleted);
        Assert.True(File.Exists(notes));
        Assert.True(File.Exists(backup));

        var backupResult = FilterRemoval.DeleteFilterFiles(_dir, "flt_bak");
        Assert.False(backupResult.Ok);
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public void PathTraversalFilterId_MatchesNothingAndTouchesNothing()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), "angelfin-filter-removal-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outside = Path.Combine(outsideDir, "flt_outside.json");
            File.WriteAllText(outside, MovieJson("flt_outside"));
            var inside = Write("flt_inside.json", MovieJson("flt_inside"));

            var traversal = "../" + Path.GetFileName(outsideDir) + "/flt_outside";
            var result = FilterRemoval.DeleteFilterFiles(_dir, traversal);

            Assert.False(result.Ok);
            Assert.Equal(0, result.FilesDeleted);
            Assert.StartsWith("no filter file found", result.Error);
            Assert.True(File.Exists(outside));
            Assert.True(File.Exists(inside));
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void FilterLoader_CacheSeesRemovalImmediately()
    {
        Write("flt_cached.json", MovieJson("flt_cached"));
        var loader = new FilterLoader(
            NullLogger.Instance,
            new FilterLoadOptions { FilterDataDirectory = _dir });

        var before = loader.LoadFromDirectory();
        Assert.Single(before.Loaded);
        Assert.Equal("flt_cached", before.Loaded[0].Document.FilterId);

        var result = FilterRemoval.DeleteFilterFiles(_dir, "flt_cached");
        Assert.True(result.Ok);

        var after = loader.LoadFromDirectory();
        Assert.Empty(after.Loaded);
    }
}
