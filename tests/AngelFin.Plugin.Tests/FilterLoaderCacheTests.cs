using System;
using System.IO;
using System.Threading;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests;

/// <summary>
/// Tests for the FilterLoader directory-scan cache: repeated loads within the TTL
/// reuse the cached result; any add/change/delete of a *.json file bypasses the
/// cache immediately (fingerprint check), so new filters are live within ~5s.
/// </summary>
public sealed class FilterLoaderCacheTests : IDisposable
{
    private static readonly string TestDir =
        Path.Combine(Path.GetTempPath(), "angelfin-plugin-tests", Guid.NewGuid().ToString("N"));

    private static string DocJson(string filterId) => """
        {
            "schemaVersion": 1,
            "filterId": "FLTID",
            "revisionId": null,
            "revision": 1,
            "work": { "tmdbId": 1234, "title": "Cache Test", "year": 2026, "mediaType": "movie" },
            "edition": { "name": "theatrical", "runtimeMs": 7200000, "frameRate": 23.976, "audioLanguage": "en" },
            "coverage": { "language": "complete" },
            "entries": [
                {
                    "startMs": 1000, "endMs": 2000, "recommendedAction": "mute",
                    "category": "language", "severity": 2, "label": "Word"
                }
            ],
            "meta": { "label": "Cache test" }
        }
        """.Replace("FLTID", filterId);

    private FilterLoader CreateLoader() =>
        new(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = TestDir });

    private static void WriteDoc(string fileName, string filterId)
    {
        Directory.CreateDirectory(TestDir);
        File.WriteAllText(Path.Combine(TestDir, fileName), DocJson(filterId));
    }

    [Fact]
    public void UnchangedDirectory_WithinTtl_ReturnsCachedResult()
    {
        WriteDoc("a.json", "flt_cache_a");
        var loader = CreateLoader();

        var first = loader.LoadFromDirectory();
        var second = loader.LoadFromDirectory();

        Assert.Same(first, second);
        Assert.Single(first.Loaded);
    }

    [Fact]
    public void UnchangedDirectory_AfterTtl_Reloads()
    {
        WriteDoc("a.json", "flt_cache_ttl");
        var loader = new FilterLoader(
            NullLogger.Instance,
            new FilterLoadOptions { FilterDataDirectory = TestDir, CacheTtl = TimeSpan.FromMilliseconds(1) });

        var first = loader.LoadFromDirectory();
        Thread.Sleep(30); // let the TTL expire
        var second = loader.LoadFromDirectory();

        Assert.NotSame(first, second);
        Assert.Single(second.Loaded);
    }

    [Fact]
    public void ChangedFile_BypassesCache_Immediately()
    {
        WriteDoc("a.json", "flt_cache_old");
        var loader = CreateLoader();

        var first = loader.LoadFromDirectory();
        Assert.Equal("flt_cache_old", Assert.Single(first.Loaded).Document.FilterId);

        // Touch the file with new content; ensure mtime moves forward.
        Thread.Sleep(20);
        File.WriteAllText(Path.Combine(TestDir, "a.json"), DocJson("flt_cache_new"));

        var second = loader.LoadFromDirectory();
        Assert.Equal("flt_cache_new", Assert.Single(second.Loaded).Document.FilterId);
    }

    [Fact]
    public void AddedFile_BypassesCache_Immediately()
    {
        WriteDoc("a.json", "flt_cache_add_a");
        var loader = CreateLoader();
        Assert.Single(loader.LoadFromDirectory().Loaded);

        WriteDoc("b.json", "flt_cache_add_b");

        var second = loader.LoadFromDirectory();
        Assert.Equal(2, second.Loaded.Count);
    }

    [Fact]
    public void DeletedFile_BypassesCache_Immediately()
    {
        WriteDoc("a.json", "flt_cache_del_a");
        WriteDoc("b.json", "flt_cache_del_b");
        var loader = CreateLoader();
        Assert.Equal(2, loader.LoadFromDirectory().Loaded.Count);

        File.Delete(Path.Combine(TestDir, "b.json"));

        var second = loader.LoadFromDirectory();
        Assert.Single(second.Loaded);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(TestDir)) Directory.Delete(TestDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
