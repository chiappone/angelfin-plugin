using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Test-only controller in the plugin API namespace WITHOUT [Authorize]. The
/// default convention must protect it; only the real host test exercises it.
/// </summary>
[Route("AngelFin/__test_unattributed")]
public sealed class UnattributedProbeController : ControllerBase
{
    [HttpGet("ping")]
    public IActionResult Ping() => Ok("pong");
}
