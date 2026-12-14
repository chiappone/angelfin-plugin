using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Jellyfin.Data.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace AngelFin.Plugin.Api;

/// <summary>
/// PLG-111 (issue #50): explicit movie picker for generation — the ONLY
/// enqueue path for generation jobs (playback never enqueues; the PLG-110
/// auto-queue was removed by design).
///
/// <para>
/// <c>GET /AngelFin/generation-search?q=&amp;limit=</c> searches the library
/// for movies by title (case-insensitive contains) and returns, per movie,
/// the N-form item id, production year, whether a loaded filter document
/// covers the title and the item's latest generation job from the persisted
/// queue. <c>POST /AngelFin/generation-jobs</c> <c>{"itemId":"…"}</c> gates
/// on the generation configuration (enabled → consent → Community registry
/// URL + publish-scoped device token, the auto-publish prerequisite),
/// resolves the item via
/// <see cref="IGenerationItemProvisioner"/>, derives the requested categories
/// from the configured category scope and enqueues through
/// <see cref="GenerationJobQueue"/> with the pipeline's configuration
/// fingerprint. Duplicate submissions dedupe (created=false) per the queue's
/// idempotency key. Failures return 400/404/503 with a JSON
/// <c>{error}</c> body — never a stack trace.
/// </para>
/// </summary>
[Route("AngelFin")]
public sealed class AngelFinGenerationJobsController : ControllerBase
{
    /// <summary>Canonical generation category order (spec §6.4 category scope).</summary>
    private static readonly string[] Categories =
    {
        "language", "sexNudity", "violence", "substances", "misc"
    };

    private const int DefaultSearchLimit = 20;
    private const int MaxSearchLimit = 50;

    /// <summary>
    /// Movie search for the Generation card picker: movies only, filtered by
    /// title term (when given), limited (default 20, capped at 50).
    /// </summary>
    [HttpGet("generation-search")]
    public IActionResult Search([FromQuery] string? q, [FromQuery] int? limit)
    {
        var libraryManager = HttpContext?.RequestServices.GetService(typeof(ILibraryManager)) as ILibraryManager;
        if (libraryManager is null)
        {
            return ServiceUnavailable(new { error = "library manager unavailable" });
        }

        try
        {
            var items = libraryManager.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                IsFolder = false,
                IsVirtualItem = false,
                IncludeItemTypes = new[] { BaseItemKind.Movie }
            });
            return SearchCore(items, q, limit);
        }
        catch (Exception ex)
        {
            return ServiceUnavailable(new { error = $"library query failed ({ex.GetType().Name})" });
        }
    }

    /// <summary>
    /// Search mapping core over already-resolved library items (public for
    /// tests; <see cref="Search"/> resolves the items from
    /// <c>ILibraryManager</c> first).
    /// </summary>
    [NonAction]
    public IActionResult SearchCore(IReadOnlyList<BaseItem> items, string? q, int? limit)
    {
        var jobs = ResolveJobQueue()?.Jobs ?? Array.Empty<GenerationJob>();
        var response = BuildSearchResponse(MapSearchCandidates(items), q, limit, LoadFilterDocuments(), jobs);
        return Ok(new
        {
            items = response.Items.Select(i => new
            {
                itemId = i.ItemId,
                name = i.Name,
                year = i.Year,
                hasFilter = i.HasFilter,
                job = i.Job is null ? null : new { jobId = i.Job.JobId, status = i.Job.Status }
            }).ToList()
        });
    }

    /// <summary>One search result row before camelCase shaping.</summary>
    public sealed record GenerationSearchCandidate(string ItemId, string? Name, int? Year);

    /// <summary>Search response: movies matching the term (bounded by limit).</summary>
    public sealed record GenerationSearchResponse(IReadOnlyList<GenerationSearchItem> Items);

    /// <summary>Search result item: id/year/filter coverage + latest job (if any).</summary>
    public sealed record GenerationSearchItem(
        string ItemId,
        string Name,
        int? Year,
        bool HasFilter,
        GenerationSearchJobSummary? Job);

    /// <summary>Latest generation job for a search result item.</summary>
    public sealed record GenerationSearchJobSummary(string JobId, string Status);

    /// <summary>
    /// Library items → picker candidates: movies only, N-form item ids. All
    /// other media types (episodes, music, folders, …) are dropped — the
    /// generation pipeline generates per-movie filters.
    /// </summary>
    [NonAction]
    public static IReadOnlyList<GenerationSearchCandidate> MapSearchCandidates(IReadOnlyList<BaseItem> items) =>
        items.OfType<Movie>()
            .Select(m => new GenerationSearchCandidate(m.Id.ToString("N"), m.Name, m.ProductionYear))
            .ToList();

    /// <summary>
    /// Term filter + limit + filter-coverage flag + latest-job join. Filter
    /// coverage matches a loaded filter document's work title against the
    /// movie title (case-insensitive — the same convention the dashboard's
    /// activity report action uses).
    /// </summary>
    [NonAction]
    public static GenerationSearchResponse BuildSearchResponse(
        IReadOnlyList<GenerationSearchCandidate> candidates,
        string? q,
        int? limit,
        IReadOnlyList<FilterDocument> documents,
        IReadOnlyList<GenerationJob> jobs)
    {
        var term = q?.Trim();
        var effectiveLimit = Math.Clamp(limit ?? DefaultSearchLimit, 1, MaxSearchLimit);
        var items = candidates
            .Where(c => !string.IsNullOrEmpty(c.ItemId))
            .Where(c => string.IsNullOrEmpty(term) ||
                        (c.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.ItemId, StringComparer.Ordinal)
            .Take(effectiveLimit)
            .Select(c =>
            {
                var hasFilter = documents.Any(d =>
                    string.Equals(d.Work.Title, c.Name, StringComparison.OrdinalIgnoreCase));
                var job = jobs
                    .Where(j => string.Equals(j.ItemId, c.ItemId, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
                    .FirstOrDefault();
                return new GenerationSearchItem(
                    c.ItemId,
                    c.Name ?? string.Empty,
                    c.Year,
                    hasFilter,
                    job is null ? null : new GenerationSearchJobSummary(job.JobId, job.Status.ToString()));
            })
            .ToList();
        return new GenerationSearchResponse(items);
    }

    /// <summary>
    /// Queue a generation job for a movie: <c>{"itemId":"…"}</c> (JSON; a
    /// urlencoded form with an <c>itemId</c> field is accepted too so the
    /// dashboard can post either way).
    /// </summary>
    [HttpPost("generation-jobs")]
    public async Task<IActionResult> CreateJob()
    {
        GenerationJobCreateRequest? request;
        try
        {
            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync();
                request = new GenerationJobCreateRequest(
                    form["itemId"].ToString(),
                    ParseBool(form["regenerate"].ToString()));
            }
            else
            {
                request = await Request.ReadFromJsonAsync<GenerationJobCreateRequest>();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            return BadRequest(new { error = "invalid request body" });
        }

        return CreateCore(request);
    }

    /// <summary>POST body: the movie to queue a generation filter for.
    /// <c>regenerate: true</c> re-generates a filter that already exists
    /// (bypasses the completed-job dedupe; queued/running still dedupe).
    /// </summary>
    public sealed record GenerationJobCreateRequest(string? ItemId, bool? Regenerate = null);

    /// <summary>
    /// Enqueue core (public for tests; <see cref="CreateJob"/> binds the
    /// request first). Gates in order: config store → enabled → consent →
    /// Community registry configured (URL + publish-scoped token, fail
    /// closed) → item resolvable → non-empty category scope → queue enqueue.
    /// </summary>
    [NonAction]
    public IActionResult CreateCore(GenerationJobCreateRequest? request)
    {
        try
        {
            if (request is null || string.IsNullOrWhiteSpace(request.ItemId))
            {
                return BadRequest(new { error = "itemId is required" });
            }

            var configStore = HttpContext?.RequestServices
                .GetService(typeof(IGenerationConfigStore)) as IGenerationConfigStore;
            if (configStore is null)
            {
                return ServiceUnavailable(new { error = "generation configuration store unavailable" });
            }

            var config = configStore.Get();
            if (!config.GenerationEnabled)
            {
                return BadRequest(new { error = "generation is disabled" });
            }

            if (!config.ExternalInferenceConsent)
            {
                return BadRequest(new { error = "external-inference consent is required" });
            }

            // Community publication is NOT optional (open-source flow): every
            // generated filter is auto-published to the Community registry for
            // review when the job completes, so generation requires a configured
            // registry URL AND a publish-scoped device token — fail closed BEFORE
            // the item is resolved or any job is queued. A client factory null
            // means the registry URL or token is missing from configuration; a
            // read-scoped/absent token fails the ScopeGate the same way the
            // dashboard publish action does.
            var communityClient = AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
            if (communityClient is null)
            {
                return BadRequest(new
                {
                    error = "a Community registry URL and device token are required to generate filters (generated filters are published to Community automatically) — configure them in Settings → Connection"
                });
            }

            try
            {
                ScopeGate.Require(AngelFinRuntime.PublishTokenResolver?.Invoke(), TokenScope.Publish);
            }
            catch (DeviceTokenUnauthorizedException)
            {
                return BadRequest(new
                {
                    error = "a Community device token with publish scope is required to generate filters (generated filters are published to Community automatically) — set the token's scope to publish in Settings → Connection"
                });
            }

            var provisioner = HttpContext?.RequestServices
                .GetService(typeof(IGenerationItemProvisioner)) as IGenerationItemProvisioner;
            var item = provisioner?.Resolve(request.ItemId.Trim());
            if (item is null)
            {
                return NotFound(new { error = "item not found" });
            }

            // Enabled categories from the configured scope, in canonical order.
            var categories = Categories
                .Where(c => config.CategoryScope.TryGetValue(c, out var enabled) && enabled)
                .ToList();
            if (categories.Count == 0)
            {
                return BadRequest(new { error = "no generation categories enabled in category scope" });
            }

            var pipeline = HttpContext?.RequestServices
                .GetService(typeof(IGenerationPipeline)) as IGenerationPipeline;
            var queue = HttpContext?.RequestServices
                .GetService(typeof(GenerationJobQueue)) as GenerationJobQueue;
            if (pipeline is null || queue is null)
            {
                return ServiceUnavailable(new { error = "generation pipeline or queue unavailable" });
            }

            var fingerprint = pipeline.ConfigurationFingerprint;
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                return ServiceUnavailable(new { error = "pipeline configuration fingerprint unavailable" });
            }

            var (job, created) = queue.Enqueue(
                new GenerationJobRequest(item.ItemId, null, categories, request.Regenerate == true),
                fingerprint);
            if (job is null)
            {
                // The queue re-checks the enabled gate (defense in depth).
                return BadRequest(new { error = "generation is disabled" });
            }

            // Explicit pick = explicit run: kick the runner scheduled task now
            // instead of waiting up to 15 minutes for its interval trigger. The
            // task goes through its adapter (serialization gate, idle priority,
            // progress registry) exactly as a scheduler-triggered run would.
            // Fail-open: if the task manager can't queue it, the existing
            // Startup/15-minute triggers still pick the job up.
            KickRunner();

            return Ok(new { ok = true, created, jobId = job.JobId, status = job.Status.ToString() });
        }
        catch (Exception ex)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { error = $"unexpected failure ({ex.GetType().Name})" });
        }
    }

    private GenerationJobQueue? ResolveJobQueue() =>
        HttpContext?.RequestServices.GetService(typeof(GenerationJobQueue)) as GenerationJobQueue;

    /// <summary>Lenient form-field boolean: absent/empty is false; "true"/"1"/"on"/"yes" are true.</summary>
    private static bool ParseBool(string? value) => value is not null &&
        (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value == "1"
            || value.Equals("on", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Queues the generation runner scheduled task via Jellyfin's task
    /// manager so an explicitly enqueued job starts immediately. Never throws
    /// — the interval trigger is the fallback.
    /// </summary>
    private void KickRunner()
    {
        try
        {
            var taskManager = HttpContext?.RequestServices
                .GetService(typeof(ITaskManager)) as ITaskManager;
            taskManager?.QueueScheduledTask<GenerationRunnerJellyfinTask>();
        }
        catch (Exception)
        {
            // Fail-open: the 15-minute interval trigger still drains the queue.
        }
    }

    /// <summary>Loaded filter documents (same source as the Filters card).</summary>
    private static List<FilterDocument> LoadFilterDocuments()
    {
        try
        {
            return AngelFinRuntime.Filters?.LoadFromDirectory().Loaded
                .Select(l => l.Document)
                .ToList() ?? new List<FilterDocument>();
        }
        catch
        {
            return new List<FilterDocument>();
        }
    }

    private static ObjectResult ServiceUnavailable(object value) =>
        new(value) { StatusCode = StatusCodes.Status503ServiceUnavailable };
}
