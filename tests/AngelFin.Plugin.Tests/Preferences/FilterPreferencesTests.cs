using AngelFin.Plugin.Preferences;

namespace AngelFin.Plugin.Tests.Preferences;

public sealed class FilterPreferencesTests : IDisposable
{
    private readonly string _dir;

    public FilterPreferencesTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-prefs-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Empty_File_Is_Not_Possible_But_Missing_File_Yields_Spec_Defaults()
    {
        var store = new JsonUserPreferencesStore(_dir);
        var prefs = store.Get("user-1");

        Assert.Equal(1500, prefs.MuteLeadMs);
        Assert.Equal(200, prefs.MuteTailMs);
        Assert.Equal(800, prefs.SkipLeadMs);
        Assert.Equal(500, prefs.SkipLandingMs);
        Assert.Equal(60000, prefs.ClusterSkipGapMs);
        Assert.False(prefs.Categories["substances"]);
        Assert.True(prefs.Categories["language"]);
        Assert.True(prefs.Categories["sexNudity"]);
        Assert.True(prefs.Categories["violence"]);
        Assert.True(prefs.Categories["misc"]);
        Assert.Empty(prefs.ActionOverrides);
        Assert.Equal(1, prefs.MinSeverity);
        Assert.False(prefs.OnlyReviewed);
        Assert.Null(prefs.Mode); // PLG-030: mode inherits the server default when unspecified
    }

    [Fact]
    public void Partial_File_Merges_Field_By_Field_Over_Defaults()
    {
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(Path.Combine(_dir, "users"));
        File.WriteAllText(
            Path.Combine(_dir, "users", "user-2.json"),
            """{ "muteLeadMs": 2500, "mode": "report-only", "substances": null }""");

        var store = new JsonUserPreferencesStore(_dir);
        var prefs = store.Get("user-2");

        Assert.Equal(2500, prefs.MuteLeadMs);
        Assert.Equal(FilterMode.ReportOnly, prefs.Mode);
        // Untouched fields keep defaults.
        Assert.Equal(200, prefs.MuteTailMs);
        Assert.Equal(60000, prefs.ClusterSkipGapMs);
        Assert.False(prefs.Categories["substances"]);
    }

    [Fact]
    public void Server_Default_File_Overrides_Builtins_And_User_Inherits()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(
            Path.Combine(_dir, "server-defaults.json"),
            """{ "clusterSkipGapMs": 30000, "minSeverity": 2 }""");

        var store = new JsonUserPreferencesStore(_dir);

        Assert.Equal(30000, store.ServerDefault.ClusterSkipGapMs);
        Assert.Equal(2, store.ServerDefault.MinSeverity);
        // Non-overridden server-default fields keep builtin defaults.
        Assert.Equal(1500, store.ServerDefault.MuteLeadMs);

        var prefs = store.Get("user-3");
        Assert.Equal(30000, prefs.ClusterSkipGapMs);
        Assert.Equal(2, prefs.MinSeverity);
    }

    [Fact]
    public void Clamps_Enforce_Spec_Limits()
    {
        var prefs = new FilterPreferences
        {
            MuteLeadMs = -5,
            MuteTailMs = 9999,
            SkipLeadMs = 5000,
            SkipLandingMs = 5001,
            ClusterSkipGapMs = 999999
        };
        prefs.Clamp();

        Assert.Equal(0, prefs.MuteLeadMs);
        Assert.Equal(5000, prefs.MuteTailMs);
        Assert.Equal(5000, prefs.SkipLeadMs);
        Assert.Equal(5000, prefs.SkipLandingMs);
        Assert.Equal(300000, prefs.ClusterSkipGapMs);
    }

    [Fact]
    public void Save_Clamps_And_Roundtrips()
    {
        var store = new JsonUserPreferencesStore(_dir);
        var prefs = new FilterPreferences { MuteLeadMs = 9000, Mode = FilterMode.Notify };
        store.Save("user-4", prefs);

        var loaded = store.Get("user-4");
        Assert.Equal(5000, loaded.MuteLeadMs);
        Assert.Equal(FilterMode.Notify, loaded.Mode);
        Assert.Equal(200, loaded.MuteTailMs); // default preserved
    }

    [Fact]
    public void Users_Are_Isolated()
    {
        var store = new JsonUserPreferencesStore(_dir);
        store.Save("user-a", new FilterPreferences { MuteLeadMs = 2000, Mode = FilterMode.ReportOnly });
        store.Save("user-b", new FilterPreferences { MuteLeadMs = 3000, Mode = FilterMode.Enforce });

        var a = store.Get("user-a");
        var b = store.Get("user-b");
        Assert.Equal(2000, a.MuteLeadMs);
        Assert.Equal(FilterMode.ReportOnly, a.Mode);
        Assert.Equal(3000, b.MuteLeadMs);
        Assert.Equal(FilterMode.Enforce, b.Mode);

        // A third user gets untouched defaults.
        var c = store.Get("user-c");
        Assert.Equal(1500, c.MuteLeadMs);
        Assert.Null(c.Mode); // PLG-030: untouched user inherits the server default mode
    }

    [Fact]
    public void Corrupt_User_File_Falls_Back_To_Defaults_With_Warning()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "users"));
        File.WriteAllText(Path.Combine(_dir, "users", "user-x.json"), "not json at all <<<");

        string? warning = null;
        var store = new JsonUserPreferencesStore(_dir, m => warning = m);
        var prefs = store.Get("user-x");

        Assert.Equal(1500, prefs.MuteLeadMs);
        Assert.NotNull(warning);
    }

    [Fact]
    public void Unknown_Fields_Are_Ignored_Forward_Compatible()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "users"));
        File.WriteAllText(
            Path.Combine(_dir, "users", "user-y.json"),
            """{ "muteLeadMs": 1800, "futureField": { "a": 1 }, "anotherFuture": true }""");

        var store = new JsonUserPreferencesStore(_dir);
        var prefs = store.Get("user-y");
        Assert.Equal(1800, prefs.MuteLeadMs);
        Assert.Equal(200, prefs.MuteTailMs);
    }

    [Fact]
    public void Category_Map_Replaces_When_Present()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "users"));
        File.WriteAllText(
            Path.Combine(_dir, "users", "user-z.json"),
            """{ "categories": { "language": false, "violence": false } }""");

        var store = new JsonUserPreferencesStore(_dir);
        var prefs = store.Get("user-z");
        Assert.False(prefs.Categories["language"]);
        Assert.False(prefs.Categories["violence"]);
        // Keys absent from the user map keep spec defaults.
        Assert.False(prefs.Categories["substances"]);
        Assert.True(prefs.Categories["misc"]);
    }
}
