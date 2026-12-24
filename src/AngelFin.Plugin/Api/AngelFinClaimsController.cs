using System.Linq;
using AngelFin.Plugin.Matching;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Plugin-owned HTTP surface for watcher/plugin mutual exclusion (PLG-061).
/// The Angelfin app's Node mute-watcher probes <c>GET /AngelFin/claims</c>
/// (docs/MUTUAL-EXCLUSION.md) before firing any Mute/Unmute/Seek command and
/// stands down for claimed sessions. Requires the Jellyfin administrator
/// (<see cref="Policies.RequiresElevation"/>) policy; the watcher already sends
/// its Jellyfin API-key Authorization header (API keys carry the Administrator
/// role in Jellyfin). Response remains session ids + claim timestamps only.
/// </summary>
[ApiController]
[Route("AngelFin")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinClaimsController : ControllerBase
{
    [HttpGet("claims")]
    public IActionResult GetClaims()
    {
        var registry = SessionClaimRegistry.Shared;
        return Ok(new
        {
            plugin = "AngelFin",
            claimSessions = registry.Enabled,
            contract = "watcher must stand down for claimed sessions (MUTUAL-EXCLUSION.md)",
            sessions = registry.Snapshot().Select(c => new
            {
                sessionId = c.SessionId,
                claimedAtUtc = c.ClaimedAtUtc
            })
        });
    }
}
