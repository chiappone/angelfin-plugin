using System;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Local filter management endpoints.
///
/// - POST /AngelFin/filters/delete (form field or JSON body: { "filterId": "..." })
///   deletes the local filter document file(s) whose document.filterId matches.
///   The client sends ONLY filterId; the server matches parsed top-level
///   documents inside <see cref="AngelFinRuntime.FilterDataDirectory"/> and
///   deletes only matched files inside that directory. The Community
///   publication (if any) is untouched, and generation jobs/batches/publication
///   records/bindings are left alone.
///
/// No auth attribute: follows the plugin's existing /AngelFin/* convention
/// (see AngelFinBindingsController / AngelFinCommunityController).
/// </summary>
[ApiController]
[Route("AngelFin/filters")]
public sealed class AngelFinFiltersController : ControllerBase
{
    public sealed record DeleteFilterRequest(string? FilterId);

    [HttpPost("delete")]
    public async Task<IActionResult> Delete()
    {
        string? filterId;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            filterId = form["filterId"].ToString();
            if (string.IsNullOrWhiteSpace(filterId))
            {
                filterId = null;
            }
        }
        else
        {
            try
            {
                var request = await Request.ReadFromJsonAsync<DeleteFilterRequest>();
                filterId = request?.FilterId;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                filterId = null;
            }
        }

        return DeleteCore(filterId);
    }

    /// <summary>Core delete handler; shared by the form/JSON action and tests.</summary>
    [NonAction]
    public IActionResult DeleteCore(string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return BadRequest(new { ok = false, error = "filterId is required" });
        }

        var directory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return StatusCode(503, new { ok = false, error = "filter data directory unavailable" });
        }

        var result = FilterRemoval.DeleteFilterFiles(directory, filterId);
        if (result.Ok)
        {
            return Ok(new
            {
                ok = true,
                filterId = result.FilterId,
                deleted = true,
                filesDeleted = result.FilesDeleted,
                file = result.FileName
            });
        }

        if (result.FilesDeleted == 0
            && result.Error is not null
            && result.Error.StartsWith("no filter file found", StringComparison.Ordinal))
        {
            return NotFound(new { ok = false, error = result.Error });
        }

        return StatusCode(500, new { ok = false, error = result.Error });
    }
}
