using System;
using System.Linq;
using AngelFin.Plugin.Matching;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// PLG-024: REST surface for the manual binding flow. An unconfirmed match is
/// surfaced as a pending candidate by the enforcement coordinator; these
/// endpoints list, accept and reject candidates.
///
/// - GET  /AngelFin/bindings/pending
/// - POST /AngelFin/bindings/accept {itemId, filterId?}  → persists via the binding store (PLG-022)
/// - POST /AngelFin/bindings/reject {itemId, filterId?}  → remembers the rejection; the item stays
///   report-only and the candidate is not re-surfaced unless ids/runtime change.
/// </summary>
[ApiController]
[Route("AngelFin/bindings")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinBindingsController : ControllerBase
{
    public sealed record BindingDecisionRequest(Guid ItemId, string? FilterId);

    [HttpGet("pending")]
    public IActionResult GetPending()
    {
        var registry = PendingBindingRegistry.Shared;
        return Ok(new
        {
            plugin = "AngelFin",
            enabled = registry.Enabled,
            pending = registry.Snapshot().Select(c => new
            {
                itemId = c.ItemId,
                mediaSourceId = c.MediaSourceId,
                detectedTmdbId = c.DetectedTmdbId,
                detectedImdbId = c.DetectedImdbId,
                detectedRuntimeMs = c.DetectedRuntimeMs,
                detectedAtUtc = c.DetectedAtUtc,
                revisions = c.Revisions
            })
        });
    }

    [HttpPost("accept")]
    public async Task<IActionResult> Accept()
    {
        return AcceptCore(await ReadDecision());
    }

    /// <summary>Core accept handler; shared by the JSON/form action and tests.</summary>
    public IActionResult AcceptCore(BindingDecisionRequest request)
    {
        if (request.ItemId == Guid.Empty)
        {
            return BadRequest(new { error = "itemId is required" });
        }

        var candidate = PendingBindingRegistry.Shared.Find(request.ItemId, request.FilterId);
        if (candidate is null)
        {
            return NotFound(new { error = $"no pending candidate for item {request.ItemId}" });
        }

        var revision = SelectRevision(candidate, request.FilterId);
        var store = AngelFinRuntime.BindingStore;
        if (store is null)
        {
            return Problem("Binding store unavailable (persistence disabled).");
        }

        var filterId = revision?.FilterId ?? candidate.Revisions.FirstOrDefault()?.FilterId ?? string.Empty;
        store.Save(new EditionBinding
        {
            ItemGuid = candidate.ItemId,
            MediaSourceId = candidate.MediaSourceId,
            FilterId = filterId,
            RevisionId = revision?.RevisionId,
            MatchOutcome = MatchOutcome.Unconfirmed, // user-accepted despite predicate mismatch
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails
            {
                RuntimeMs = revision?.EditionRuntimeMs,
                ItemRuntimeMs = candidate.DetectedRuntimeMs,
                Label = revision?.EditionLabel,
                // PLG-022 revalidation compares edition.tmdbId against the document's
                // work.tmdbId; omitting it made every user-accepted binding look STALE.
                TmdbId = candidate.DetectedTmdbId
            }
        });

        PendingBindingRegistry.Shared.MarkAccepted(candidate.ItemId);
        return Ok(new { accepted = true, itemId = candidate.ItemId, filterId });
    }

    [HttpPost("reject")]
    public async Task<IActionResult> Reject()
    {
        return RejectCore(await ReadDecision());
    }

    /// <summary>Core reject handler; shared by the JSON/form action and tests.</summary>
    public IActionResult RejectCore(BindingDecisionRequest request)
    {
        if (request.ItemId == Guid.Empty)
        {
            return BadRequest(new { error = "itemId is required" });
        }

        // filterId is informational — the candidate is tracked per item+media source.
        var removed = PendingBindingRegistry.Shared.MarkRejected(request.ItemId, DateTimeOffset.UtcNow);
        return removed
            ? Ok(new { rejected = true, itemId = request.ItemId })
            : NotFound(new { error = $"no pending candidate for item {request.ItemId}" });
    }

    private static CandidateRevision? SelectRevision(PendingCandidate candidate, string? filterId) =>
        string.IsNullOrEmpty(filterId)
            ? candidate.Revisions.FirstOrDefault()
            : candidate.Revisions.FirstOrDefault(r => string.Equals(r.FilterId, filterId, StringComparison.Ordinal));

    /// <summary>
    /// Reads the decision payload from either a JSON request body (REST clients)
    /// or a urlencoded form post (the dashboard's Accept/Reject buttons).
    /// </summary>
    private async Task<BindingDecisionRequest> ReadDecision()
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            _ = Guid.TryParse(form["itemId"], out var itemId);
            var filterId = form["filterId"].ToString();
            return new BindingDecisionRequest(itemId, string.IsNullOrWhiteSpace(filterId) ? null : filterId);
        }

        try
        {
            return await Request.ReadFromJsonAsync<BindingDecisionRequest>() ?? new(Guid.Empty, null);
        }
        catch (System.Text.Json.JsonException)
        {
            return new BindingDecisionRequest(Guid.Empty, null);
        }
    }
}
