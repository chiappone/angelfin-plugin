using System.Text.Json;
using AngelFin.Plugin.Matching;

namespace AngelFin.Plugin.Tests.Matching;

public sealed class BindingStoreTests : IDisposable
{
    private readonly string _dir;

    public BindingStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-binding-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static EditionBinding MakeBinding(Guid itemGuid, string mediaSourceId = "ms1") => new()
    {
        ItemGuid = itemGuid,
        MediaSourceId = mediaSourceId,
        FilterId = "filter-abc",
        RevisionId = "rev-7",
        MatchOutcome = MatchOutcome.Confirmed,
        BoundAtUtc = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero),
        Edition = new EditionDetails { RuntimeMs = 6_000_000, Label = "Theatrical", TmdbId = "1234" }
    };

    [Fact]
    public void Roundtrip_Preserves_All_Fields()
    {
        var store = new JsonBindingStore(_dir);
        var binding = MakeBinding(Guid.NewGuid());
        store.Save(binding);

        var fresh = new JsonBindingStore(_dir);
        var loaded = fresh.Get(binding.ItemGuid, "ms1");

        Assert.NotNull(loaded);
        Assert.Equal(binding, loaded);
        Assert.Equal("filter-abc", loaded!.FilterId);
        Assert.Equal("rev-7", loaded.RevisionId);
        Assert.Equal(MatchOutcome.Confirmed, loaded.MatchOutcome);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), loaded.BoundAtUtc);
        Assert.Equal(6_000_000, loaded.Edition!.RuntimeMs);
        Assert.Equal("Theatrical", loaded.Edition.Label);
    }

    [Fact]
    public void Corrupt_File_Yields_Empty_Store_And_Warning()
    {
        var itemGuid = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_dir, $"{itemGuid:D}.json"), "{ this is not json ]");

        string? warning = null;
        var store = new JsonBindingStore(_dir, m => warning = m);

        Assert.Empty(store.GetAll(itemGuid));
        Assert.Null(store.Get(itemGuid, "ms1"));
        Assert.NotNull(warning);
        Assert.Contains("corrupt", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rebind_Overwrites_Existing_Binding_For_Same_Media_Source()
    {
        var store = new JsonBindingStore(_dir);
        var itemGuid = Guid.NewGuid();
        store.Save(MakeBinding(itemGuid, "ms1"));

        var rebound = MakeBinding(itemGuid, "ms1") with
        {
            MatchOutcome = MatchOutcome.Unconfirmed,
            RevisionId = "rev-8"
        };
        store.Save(rebound);

        var all = store.GetAll(itemGuid);
        var single = Assert.Single(all);
        Assert.Equal(MatchOutcome.Unconfirmed, single.MatchOutcome);
        Assert.Equal("rev-8", single.RevisionId);
    }

    [Fact]
    public void Different_Media_Sources_On_Same_Item_Coexist()
    {
        var store = new JsonBindingStore(_dir);
        var itemGuid = Guid.NewGuid();
        store.Save(MakeBinding(itemGuid, "ms1"));
        store.Save(MakeBinding(itemGuid, "ms2"));

        Assert.Equal(2, store.GetAll(itemGuid).Count);
        Assert.Equal("filter-abc", store.Get(itemGuid, "ms2")!.FilterId);
    }

    [Fact]
    public void Remove_Deletes_Only_Target_Media_Source()
    {
        var store = new JsonBindingStore(_dir);
        var itemGuid = Guid.NewGuid();
        store.Save(MakeBinding(itemGuid, "ms1"));
        store.Save(MakeBinding(itemGuid, "ms2"));

        Assert.True(store.Remove(itemGuid, "ms1"));
        Assert.Null(store.Get(itemGuid, "ms1"));
        Assert.NotNull(store.Get(itemGuid, "ms2"));
        Assert.False(store.Remove(itemGuid, "ms1"));
    }

    [Fact]
    public void Missing_File_Is_Empty_Store_No_Warning()
    {
        string? warning = null;
        var store = new JsonBindingStore(_dir, m => warning = m);

        Assert.Empty(store.GetAll(Guid.NewGuid()));
        Assert.Null(warning);
    }

    [Fact]
    public void Save_Is_Atomic_No_Temp_File_Left_Behind()
    {
        var store = new JsonBindingStore(_dir);
        var itemGuid = Guid.NewGuid();
        store.Save(MakeBinding(itemGuid));

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(_dir, $"{itemGuid:D}.json")));
        Assert.Contains(itemGuid.ToString("D"), JsonSerializer.Serialize(store.GetAll(itemGuid)));
    }
}
