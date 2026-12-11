using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Registry;
using Xunit;

namespace AngelFin.Plugin.Tests.Registry;

/// <summary>
/// PLG-053: publication identity persistence — the identity returned by a
/// successful Community publish/revision POST must survive plugin restarts.
/// </summary>
public sealed class CommunityPublicationStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "angelfin-publication-store-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Record_PersistsIdentity_AcrossStoreRecreation()
    {
        var store = new CommunityPublicationStore(_dir);
        var at = DateTimeOffset.Parse("2026-12-11T10:00:00Z");
        store.Record(new CommunityPublication(
            "flt-new", "rev-1", 1, "W/\"p1\"", at, "PENDING_REVIEW"));

        // A brand-new store instance over the same directory = plugin restart.
        var reloaded = new CommunityPublicationStore(_dir).Get("flt-new");

        Assert.NotNull(reloaded);
        Assert.Equal("flt-new", reloaded!.FilterId);
        Assert.Equal("rev-1", reloaded.RevisionId);
        Assert.Equal(1, reloaded.Revision);
        Assert.Equal("W/\"p1\"", reloaded.ETag);
        Assert.Equal("PENDING_REVIEW", reloaded.Status);
        Assert.Equal(at, reloaded.PublishedAtUtc);
    }

    [Fact]
    public void Record_SameFilterId_UpsertsMostRecent()
    {
        var store = new CommunityPublicationStore(_dir);
        store.Record(new CommunityPublication(
            "flt-1", "rev-1", 1, "W/\"p1\"", DateTimeOffset.Parse("2026-12-11T10:00:00Z"), "PENDING_REVIEW"));
        store.Record(new CommunityPublication(
            "flt-1", "rev-2", 2, "W/\"p2\"", DateTimeOffset.Parse("2026-12-11T11:00:00Z"), "APPROVED"));

        var record = store.Get("flt-1");
        Assert.Equal("rev-2", record!.RevisionId);
        Assert.Equal("APPROVED", record.Status);
        Assert.Single(store.All());
    }

    [Fact]
    public void All_ReturnsMostRecentFirst_AcrossFilters()
    {
        var store = new CommunityPublicationStore(_dir);
        store.Record(new CommunityPublication(
            "flt-old", "rev-1", 1, null, DateTimeOffset.Parse("2026-12-11T10:00:00Z"), "PENDING_REVIEW"));
        store.Record(new CommunityPublication(
            "flt-newer", "rev-9", 9, "W/\"p9\"", DateTimeOffset.Parse("2026-12-11T12:00:00Z"), "PENDING_REVIEW"));

        Assert.Equal(["flt-newer", "flt-old"], store.All().Select(p => p.FilterId).ToArray());
    }

    [Fact]
    public void CorruptStoreFile_DegradesToEmpty_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "community-publications.json"), "{ not valid json !!");

        var store = new CommunityPublicationStore(_dir, warn: _ => { });

        Assert.Empty(store.All());
        Assert.Null(store.Get("flt-any"));
    }

    [Fact]
    public void EmptyStore_Get_ReturnsNull()
    {
        var store = new CommunityPublicationStore(_dir);

        Assert.Null(store.Get("flt-any"));
        Assert.Null(store.Get(string.Empty));
        Assert.Empty(store.All());
        Assert.False(File.Exists(store.StoreFilePath)); // nothing written until a publish
    }
}
