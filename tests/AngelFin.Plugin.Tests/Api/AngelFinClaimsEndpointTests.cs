using System;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Matching;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// PLG-061: GET /AngelFin/claims wire contract consumed by the Angelfin app's
/// Node mute-watcher (src/lib/mute-watcher.ts, getClaimedSessions). The watcher
/// parses <c>data.sessions[].sessionId</c> and stands down for those ids; a
/// missing/404 endpoint or an empty sessions array means "no claims known" →
/// legacy watcher behavior. These tests pin the response shape and the
/// empty/disabled semantics against that consumer.
/// </summary>
public class AngelFinClaimsEndpointTests : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new();

    public AngelFinClaimsEndpointTests()
    {
        SessionClaimRegistry.Shared.Configure(enabled: true, persistDirectory: null);
        SessionClaimRegistry.Shared.ReleaseAll();
    }

    public void Dispose()
    {
        SessionClaimRegistry.Shared.ReleaseAll();
        SessionClaimRegistry.Shared.Configure(enabled: true, persistDirectory: null);
    }

    private static string InvokeAsJson()
    {
        var result = new AngelFinClaimsController().GetClaims();
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.Serialize(ok.Value, SerializerOptions);
    }

    [Fact]
    public void GetClaims_PublishesWatcherContractShape()
    {
        SessionClaimRegistry.Shared.Claim("sess-1");

        using var doc = JsonDocument.Parse(InvokeAsJson());
        var root = doc.RootElement;

        Assert.Equal("AngelFin", root.GetProperty("plugin").GetString());
        Assert.True(root.GetProperty("claimSessions").GetBoolean());

        var sessions = root.GetProperty("sessions");
        Assert.Equal(JsonValueKind.Array, sessions.ValueKind);
        var first = Assert.Single(sessions.EnumerateArray());
        Assert.Equal("sess-1", first.GetProperty("sessionId").GetString());
        // Wire keys are camelCase exactly as the watcher reads them.
        Assert.Equal(
            new[] { "claimedAtUtc", "sessionId" },
            first.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToList());
        Assert.True(first.GetProperty("claimedAtUtc").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public void GetClaims_EmptySessions_WhenNothingClaimed_LegacyWatcherBehavior()
    {
        // No claims: the watcher must see an empty sessions array and behave
        // exactly as before PLG-061 (no stand-down).
        using var doc = JsonDocument.Parse(InvokeAsJson());
        var root = doc.RootElement;

        Assert.True(root.GetProperty("claimSessions").GetBoolean());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("sessions").ValueKind);
        Assert.Empty(root.GetProperty("sessions").EnumerateArray());
    }

    [Fact]
    public void GetClaims_Release_RemovesSessionFromPayload()
    {
        SessionClaimRegistry.Shared.Claim("sess-1");
        SessionClaimRegistry.Shared.Claim("sess-2");
        SessionClaimRegistry.Shared.Release("sess-1");

        using var doc = JsonDocument.Parse(InvokeAsJson());
        var ids = doc.RootElement.GetProperty("sessions")
            .EnumerateArray()
            .Select(s => s.GetProperty("sessionId").GetString())
            .ToList();

        Assert.Equal(new[] { "sess-2" }, ids);
    }

    [Fact]
    public void GetClaims_Disabled_NeverPublishesSessions()
    {
        SessionClaimRegistry.Shared.Configure(enabled: false, persistDirectory: null);

        // Claim is a no-op when disabled; even so the payload must advertise
        // claimSessions=false with an empty sessions list.
        Assert.False(SessionClaimRegistry.Shared.Claim("sess-1"));

        using var doc = JsonDocument.Parse(InvokeAsJson());
        var root = doc.RootElement;
        Assert.False(root.GetProperty("claimSessions").GetBoolean());
        Assert.Empty(root.GetProperty("sessions").EnumerateArray());
    }
}
