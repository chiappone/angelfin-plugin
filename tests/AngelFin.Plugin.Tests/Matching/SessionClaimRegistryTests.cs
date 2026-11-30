using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Matching;
using Xunit;

namespace AngelFin.Plugin.Tests.Matching;

/// <summary>PLG-061: session claim registry (watcher/plugin mutual exclusion).</summary>
public class SessionClaimRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "angelfin-claim-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Claim_Release_RoundTrip()
    {
        var registry = new SessionClaimRegistry();
        Assert.False(registry.IsClaimed("s1"));

        Assert.True(registry.Claim("s1"));
        Assert.True(registry.IsClaimed("s1"));
        Assert.Single(registry.Snapshot());

        Assert.False(registry.Claim("s1")); // idempotent
        Assert.True(registry.Release("s1"));
        Assert.False(registry.IsClaimed("s1"));
        Assert.False(registry.Release("s1"));
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Disabled_NeverClaims()
    {
        var registry = new SessionClaimRegistry();
        registry.Configure(enabled: false, persistDirectory: null);

        Assert.False(registry.Claim("s1"));
        Assert.Empty(registry.Snapshot());
        Assert.False(registry.Enabled);
    }

    [Fact]
    public void PersistsClaimsToJson_AndReleasesAll()
    {
        var registry = new SessionClaimRegistry();
        registry.Configure(enabled: true, persistDirectory: _dir);

        registry.Claim("s1");
        registry.Claim("s2");

        var path = Path.Combine(_dir, "claims.json");
        Assert.True(File.Exists(path));

        registry.ReleaseAll();
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Release_RemovesOnlyTarget()
    {
        var registry = new SessionClaimRegistry();
        registry.Claim("s1");
        registry.Claim("s2");

        registry.Release("s1");

        Assert.Equal(new[] { "s2" }, registry.Snapshot().Select(c => c.SessionId).ToList());
    }
}

/// <summary>PLG-031/PLG-061: plugin configuration defaults.</summary>
public class PluginConfigurationDefaultsTests
{
    [Fact]
    public void EnforcementMode_DefaultsToEnforce_AndParses()
    {
        var config = new AngelFin.Plugin.PluginConfiguration();
        Assert.Equal("enforce", config.EnforcementMode);
        Assert.True(AngelFin.Plugin.Enforcement.EnforcementModeParser.TryParse(
            config.EnforcementMode, out var mode));
        Assert.Equal(AngelFin.Plugin.Enforcement.EnforcementMode.Enforce, mode);
    }

    [Fact]
    public void ClaimSessions_DefaultsToTrue()
    {
        Assert.True(new AngelFin.Plugin.PluginConfiguration().ClaimSessions);
    }
}
