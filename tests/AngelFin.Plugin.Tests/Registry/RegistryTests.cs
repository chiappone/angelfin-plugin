using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>PLG-040: on-disk filter cache.</summary>
public class FilterCacheTests : IDisposable
{
    private readonly string _dir;

    public FilterCacheTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-cache-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static FilterDocument Document(string filterId = "f1", string title = "Movie") => new()
    {
        SchemaVersion = 1,
        FilterId = filterId,
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = 42, Title = title }
    };

    private FilterCache CreateCache(TimeSpan? ttl = null) =>
        new(Path.Combine(_dir, "cache"), ttl, NullLogger.Instance);

    [Fact]
    public void Put_Get_Roundtrip()
    {
        var cache = CreateCache();
        var doc = Document();
        var at = DateTimeOffset.Parse("2026-11-25T10:00:00Z");

        cache.Put(doc, "f1", "rev-1", cachedAtUtc: at);
        var entry = cache.Get("f1", "rev-1", at.AddMinutes(5));

        Assert.NotNull(entry);
        Assert.Equal("f1", entry!.FilterId);
        Assert.Equal("rev-1", entry.RevisionId);
        Assert.Equal(at, entry.CachedAtUtc);
        Assert.Equal(42, entry.Document!.Work.TmdbId);
        Assert.False(entry.IsStale);
    }

    [Fact]
    public void Get_Miss_ReturnsNull()
    {
        Assert.Null(CreateCache().Get("f1", "rev-404"));
    }

    [Fact]
    public void Get_TtlExceeded_IsStale_ButNeverAutoDeleted()
    {
        var cache = CreateCache(TimeSpan.FromHours(1));
        var at = DateTimeOffset.Parse("2026-11-25T10:00:00Z");
        cache.Put(Document(), "f1", "rev-1", cachedAtUtc: at);

        var stale = cache.Get("f1", "rev-1", at.AddHours(2));
        Assert.NotNull(stale);
        Assert.True(stale!.IsStale);
        // File still on disk — stale entries are never auto-deleted.
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_dir, "cache"), "*.json"));
    }

    [Fact]
    public void Get_ExactlyAtTtl_NotStale()
    {
        var cache = CreateCache(TimeSpan.FromHours(1));
        var at = DateTimeOffset.Parse("2026-11-25T10:00:00Z");
        cache.Put(Document(), "f1", "rev-1", cachedAtUtc: at);

        Assert.False(cache.Get("f1", "rev-1", at.AddHours(1))!.IsStale);
    }

    [Fact]
    public void Get_CorruptFile_Tolerated_ReturnsNull_FileKept()
    {
        var cache = CreateCache();
        Directory.CreateDirectory(cache.CacheDirectory);
        File.WriteAllText(Path.Combine(cache.CacheDirectory, "f1__rev-1.json"), "{ not valid json !!");

        Assert.Null(cache.Get("f1", "rev-1"));

        var listing = cache.All();
        Assert.Equal(1, listing.CorruptCount);
        Assert.Empty(listing.Entries);
        Assert.True(File.Exists(Path.Combine(cache.CacheDirectory, "f1__rev-1.json")));
    }

    [Fact]
    public void Put_IsAtomic_NoTempFileLeftBehind()
    {
        var cache = CreateCache();
        cache.Put(Document(), "f1", "rev-1");

        Assert.Empty(Directory.GetFiles(cache.CacheDirectory, "*.tmp"));
    }

    [Fact]
    public void Put_OverwritesExisting()
    {
        var cache = CreateCache();
        cache.Put(Document(title: "v1"), "f1", "rev-1");
        cache.Put(Document(title: "v2"), "f1", "rev-1");

        var entry = cache.Get("f1", "rev-1");
        Assert.Equal("v2", entry!.Document!.Work.Title);
    }

    [Fact]
    public void Evict_RemovesSingleEntry()
    {
        var cache = CreateCache();
        cache.Put(Document(), "f1", "rev-1");
        cache.Put(Document(), "f1", "rev-2");

        Assert.True(cache.Evict("f1", "rev-1"));
        Assert.Null(cache.Get("f1", "rev-1"));
        Assert.NotNull(cache.Get("f1", "rev-2"));
        Assert.False(cache.Evict("f1", "rev-1")); // already gone
    }

    [Fact]
    public void All_ListsEntriesOrdered_AndFlagsStale()
    {
        var cache = CreateCache(TimeSpan.FromHours(1));
        var now = DateTimeOffset.Parse("2026-11-25T12:00:00Z");
        cache.Put(Document(filterId: "a"), "a", "rev-1", cachedAtUtc: now.AddHours(-3));
        cache.Put(Document(filterId: "b"), "b", "rev-1", cachedAtUtc: now.AddMinutes(-5));

        var listing = cache.All(now);

        Assert.Equal(2, listing.Entries.Count);
        Assert.Equal(0, listing.CorruptCount);
        Assert.Equal("a", listing.Entries[0].FilterId);
        Assert.True(listing.Entries[0].IsStale);
        Assert.False(listing.Entries[1].IsStale);
    }

    [Fact]
    public void Keys_WithUnsafeCharacters_AreSanitized()
    {
        var cache = CreateCache();
        cache.Put(Document(), "../evil filter", "rev/1");

        Assert.NotNull(cache.Get("../evil filter", "rev/1"));
        Assert.All(Directory.GetFiles(cache.CacheDirectory), f =>
            Assert.DoesNotContain(Path.GetFileName(f), ".."));
    }

    [Fact]
    public void All_EmptyDirectory_ReturnsEmpty()
    {
        var listing = CreateCache().All();
        Assert.Empty(listing.Entries);
    }
}

/// <summary>PLG-041: revision update policy (§3.5 — never swap an active session).</summary>
public class RevisionUpdateDeciderTests
{
    [Theory]
    [InlineData(RevisionSessionState.Idle, RevisionUpdateDecision.ApplyNow)]
    [InlineData(RevisionSessionState.Playing, RevisionUpdateDecision.ApplyAtNextPlayback)]
    public void DifferentRevision_DecidesBySessionState(
        RevisionSessionState state, RevisionUpdateDecision expected)
    {
        Assert.Equal(expected, RevisionUpdateDecider.Decide("rev-1", state, "rev-2"));
    }

    [Theory]
    [InlineData(RevisionSessionState.Idle)]
    [InlineData(RevisionSessionState.Playing)]
    public void SameRevision_Ignored(RevisionSessionState state)
    {
        Assert.Equal(RevisionUpdateDecision.Ignore, RevisionUpdateDecider.Decide("rev-1", state, "rev-1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingNewRevision_Ignored(string? newRevisionId)
    {
        Assert.Equal(
            RevisionUpdateDecision.Ignore,
            RevisionUpdateDecider.Decide("rev-1", RevisionSessionState.Idle, newRevisionId));
    }

    [Fact]
    public void NoBoundRevision_Idle_AppliesNow()
    {
        Assert.Equal(
            RevisionUpdateDecision.ApplyNow,
            RevisionUpdateDecider.Decide(null, RevisionSessionState.Idle, "rev-1"));
    }

    [Fact]
    public void NoBoundRevision_Playing_Defers()
    {
        Assert.Equal(
            RevisionUpdateDecision.ApplyAtNextPlayback,
            RevisionUpdateDecider.Decide(null, RevisionSessionState.Playing, "rev-1"));
    }

    [Fact]
    public void WhitespaceDifferences_AreStillTheSameRevision()
    {
        Assert.Equal(
            RevisionUpdateDecision.Ignore,
            RevisionUpdateDecider.Decide("rev-1", RevisionSessionState.Idle, " rev-1 "));
    }

    [Fact]
    public void CaseSensitive_Ids_AreDifferentRevisions()
    {
        Assert.Equal(
            RevisionUpdateDecision.ApplyNow,
            RevisionUpdateDecider.Decide("rev-1", RevisionSessionState.Idle, "REV-1"));
    }
}
