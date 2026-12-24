using System;
using System.Collections.Generic;
using System.Globalization;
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
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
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
/// on the generation configuration (enabled → Community registry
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
[Authorize(Policy = Policies.RequiresElevation)]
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
    /// Picker search: movies AND series, filtered by title term (when given),
    /// limited (default 20, capped at 50). Episodes and other media types are
    /// still excluded from the results.
    /// </summary>
    [HttpGet("generation-search")]
    public IActionResult Search([FromQuery] string? q, [FromQuery] int? limit)
    {
        var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
        if (libraryManager is null)
        {
            return ServiceUnavailable(new { error = "library manager unavailable" });
        }

        try
        {
            var items = libraryManager.GetItemList(BuildGenerationSearchQuery());
            var batches = HttpContext?.RequestServices?.GetService(typeof(SeriesGenerationBatchStore))
                as SeriesGenerationBatchStore;
            return SearchCore(items, q, limit, batches);
        }
        catch (Exception ex)
        {
            return ServiceUnavailable(new { error = $"library query failed ({ex.GetType().Name})" });
        }
    }

    /// <summary>
    /// Library query for the picker search: recursive movie + series lookup.
    /// Deliberately leaves <c>IsFolder</c> unset (null): Jellyfin Series
    /// items are folders (<c>IsFolder == true</c>), so an <c>IsFolder = false</c>
    /// filter silently excluded every series from the results.
    /// </summary>
    public static InternalItemsQuery BuildGenerationSearchQuery() => new()
    {
        Recursive = true,
        IsVirtualItem = false,
        IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }
    };

    /// <summary>
    /// Search mapping core over already-resolved library items (public for
    /// tests; <see cref="Search"/> resolves the items from
    /// <c>ILibraryManager</c> first). <paramref name="batches"/> is optional:
    /// when null series rows carry no <c>seriesBatch</c> summary.
    /// </summary>
    [NonAction]
    public IActionResult SearchCore(
        IReadOnlyList<BaseItem> items,
        string? q,
        int? limit,
        SeriesGenerationBatchStore? batches = null)
    {
        var jobs = ResolveJobQueue()?.Jobs ?? Array.Empty<GenerationJob>();
        var response = BuildSearchResponse(
            MapSearchCandidates(items), q, limit, LoadFilterDocuments(), jobs, batches?.Batches);
        return Ok(new
        {
            items = response.Items.Select(i => new
            {
                itemId = i.ItemId,
                name = i.Name,
                year = i.Year,
                hasFilter = i.HasFilter,
                kind = i.Kind,
                job = i.Job is null ? null : new { jobId = i.Job.JobId, status = i.Job.Status },
                seriesBatch = i.SeriesBatch is null
                    ? null
                    : new { batchId = i.SeriesBatch.BatchId, status = i.SeriesBatch.Status }
            }).ToList()
        });
    }

    /// <summary>One search result row before camelCase shaping.</summary>
    public sealed record GenerationSearchCandidate(
        string ItemId,
        string? Name,
        int? Year,
        string Kind = "movie",
        long? TmdbId = null);

    /// <summary>Search response: movies and series matching the term (bounded by limit).</summary>
    public sealed record GenerationSearchResponse(IReadOnlyList<GenerationSearchItem> Items);

    /// <summary>Search result item: id/year/filter coverage + latest job (movies) or batch summary (series).</summary>
    public sealed record GenerationSearchItem(
        string ItemId,
        string Name,
        int? Year,
        bool HasFilter,
        GenerationSearchJobSummary? Job,
        string Kind = "movie",
        GenerationSearchBatchSummary? SeriesBatch = null);

    /// <summary>Latest generation job for a search result item.</summary>
    public sealed record GenerationSearchJobSummary(string JobId, string Status);

    /// <summary>Latest series generation batch summary for a series search row.</summary>
    public sealed record GenerationSearchBatchSummary(string BatchId, string Status);

    /// <summary>One discovered episode of a series (generation-episodes row / batch scope).</summary>
    public sealed record GenerationEpisodeItem(string ItemId, int SeasonNumber, int EpisodeNumber, string Title);

    /// <summary>
    /// Library items → picker candidates: movies (kind "movie") and series
    /// (kind "series", TMDB id parsed from <c>ProviderIds["Tmdb"]</c> when
    /// numeric), N-form item ids. Episodes and all other media types are
    /// dropped from the picker.
    /// </summary>
    [NonAction]
    public static IReadOnlyList<GenerationSearchCandidate> MapSearchCandidates(IReadOnlyList<BaseItem> items)
    {
        var candidates = new List<GenerationSearchCandidate>();
        foreach (var item in items)
        {
            switch (item)
            {
                case Movie movie:
                    candidates.Add(new GenerationSearchCandidate(
                        movie.Id.ToString("N"), movie.Name, movie.ProductionYear));
                    break;
                case Series series:
                    candidates.Add(new GenerationSearchCandidate(
                        series.Id.ToString("N"),
                        series.Name,
                        series.ProductionYear,
                        Kind: "series",
                        TmdbId: TryParseProviderLong(series.ProviderIds, "Tmdb")));
                    break;
            }
        }

        return candidates;
    }

    /// <summary>
    /// Term filter + limit + filter-coverage flag + latest-job join (movies)
    /// or latest-batch summary (series). Movie filter coverage matches a
    /// loaded filter document's work title against the movie title
    /// (case-insensitive). Series filter coverage matches a loaded series
    /// document (<c>Work.MediaType</c> "series" / schemaVersion 3) by
    /// <c>Work.TmdbId</c>, falling back to title compare when the candidate
    /// has no TMDB id.
    /// </summary>
    [NonAction]
    public static GenerationSearchResponse BuildSearchResponse(
        IReadOnlyList<GenerationSearchCandidate> candidates,
        string? q,
        int? limit,
        IReadOnlyList<FilterDocument> documents,
        IReadOnlyList<GenerationJob> jobs,
        IReadOnlyList<SeriesGenerationBatch>? seriesBatches = null)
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
                var isSeries = string.Equals(c.Kind, "series", StringComparison.OrdinalIgnoreCase);
                var hasFilter = isSeries
                    ? documents.Any(d => IsSeriesFilterDocument(d) &&
                        (c.TmdbId is { } tmdbId
                            ? d.Work.TmdbId == tmdbId
                            : string.Equals(d.Work.Title, c.Name, StringComparison.OrdinalIgnoreCase)))
                    : documents.Any(d =>
                        string.Equals(d.Work.Title, c.Name, StringComparison.OrdinalIgnoreCase));

                GenerationSearchJobSummary? job = null;
                GenerationSearchBatchSummary? seriesBatch = null;
                if (isSeries)
                {
                    var batch = seriesBatches?
                        .Where(b => string.Equals(b.SeriesItemId, c.ItemId, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
                        .FirstOrDefault();
                    if (batch is not null)
                    {
                        seriesBatch = new GenerationSearchBatchSummary(batch.BatchId, batch.Status.ToString());
                    }
                }
                else
                {
                    var latest = jobs
                        .Where(j => string.Equals(j.ItemId, c.ItemId, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
                        .FirstOrDefault();
                    if (latest is not null)
                    {
                        job = new GenerationSearchJobSummary(latest.JobId, latest.Status.ToString());
                    }
                }

                return new GenerationSearchItem(
                    c.ItemId,
                    c.Name ?? string.Empty,
                    c.Year,
                    hasFilter,
                    job,
                    c.Kind,
                    seriesBatch);
            })
            .ToList();
        return new GenerationSearchResponse(items);
    }

    /// <summary>
    /// Discovers a series' library episodes and lists them in playback order
    /// as <c>{ itemId, seasonNumber, episodeNumber, title }</c> rows. Missing
    /// or invalid <paramref name="seriesItemId"/> → 400; a non-series or
    /// unknown item → 404.
    /// </summary>
    [HttpGet("generation-episodes")]
    public IActionResult Episodes([FromQuery] string? seriesItemId)
    {
        if (string.IsNullOrWhiteSpace(seriesItemId) ||
            !Guid.TryParseExact(seriesItemId.Trim(), "N", out var seriesGuid))
        {
            return BadRequest(new { error = "seriesItemId is required (N-form guid)" });
        }

        var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
        if (libraryManager is null)
        {
            return ServiceUnavailable(new { error = "library manager unavailable" });
        }

        try
        {
            if (libraryManager.GetItemById(seriesGuid) is not Series series)
            {
                return NotFound(new { error = "series not found" });
            }

            var items = libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { seriesGuid },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true
            });
            var episodes = BuildEpisodeList(items);
            return Ok(new
            {
                ok = true,
                seriesItemId = series.Id.ToString("N"),
                seriesTitle = series.Name ?? string.Empty,
                episodes = episodes.Select(e => new
                {
                    itemId = e.ItemId,
                    seasonNumber = e.SeasonNumber,
                    episodeNumber = e.EpisodeNumber,
                    title = e.Title
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            return ServiceUnavailable(new { error = $"library query failed ({ex.GetType().Name})" });
        }
    }

    /// <summary>
    /// Pure episode-list mapper (public for tests): filters an item list down
    /// to non-virtual <see cref="Episode"/> items, ordered by
    /// <c>(ParentIndexNumber ?? int.MaxValue, IndexNumber ?? int.MaxValue, Name)</c>
    /// and mapped to <c>{ itemId, seasonNumber, episodeNumber, title }</c>
    /// (missing season/episode numbers default to 0 for specials grouping).
    /// </summary>
    [NonAction]
    public static IReadOnlyList<GenerationEpisodeItem> BuildEpisodeList(IReadOnlyList<BaseItem> items) =>
        items.OfType<Episode>()
            .Where(ep => !ep.IsVirtualItem)
            .OrderBy(ep => ep.ParentIndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.IndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ep => new GenerationEpisodeItem(
                ep.Id.ToString("N"),
                ep.ParentIndexNumber ?? 0,
                ep.IndexNumber ?? 0,
                ep.Name ?? string.Empty))
            .ToList();

    /// <summary>
    /// Applies the season scope to an ordered episode list: null/empty means
    /// all seasons except Specials (season 0); an explicit list narrows to
    /// those seasons (0 allowed when explicitly requested).
    /// </summary>
    [NonAction]
    public static IReadOnlyList<GenerationEpisodeItem> ApplySeasonScope(
        IReadOnlyList<GenerationEpisodeItem> episodes,
        IReadOnlyList<int>? seasons)
    {
        if (seasons is null || seasons.Count == 0)
        {
            return episodes.Where(e => e.SeasonNumber != 0).ToList();
        }

        var allowed = new HashSet<int>(seasons);
        return episodes.Where(e => allowed.Contains(e.SeasonNumber)).ToList();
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

    /// <summary>POST body: the movie (or series batch) to queue a generation filter for.
    /// <c>regenerate: true</c> re-generates a filter that already exists
    /// (bypasses the completed-job dedupe; queued/running still dedupe).
    /// <c>seriesItemId</c> (with optional <c>seasons</c> scope) fans out one
    /// per-episode generation job per in-scope library episode.</summary>
    public sealed record GenerationJobCreateRequest(
        string? ItemId,
        bool? Regenerate = null,
        string? SeriesItemId = null,
        IReadOnlyList<int>? Seasons = null);

    /// <summary>
    /// Enqueue core (public for tests; <see cref="CreateJob"/> binds the
    /// request first). A non-blank <c>seriesItemId</c> routes to
    /// <see cref="CreateSeriesCore"/>; the movie path gates in order: config
    /// store → enabled → Community registry configured (URL + publish-scoped
    /// token, fail closed) → item resolvable → non-empty category scope →
    /// queue enqueue.
    /// </summary>
    [NonAction]
    public IActionResult CreateCore(GenerationJobCreateRequest? request)
    {
        if (request is not null && !string.IsNullOrWhiteSpace(request.SeriesItemId))
        {
            return CreateSeriesCore(request);
        }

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
            // Community publication is NOT optional (open-source flow): every
            // generated filter is auto-published to the Community registry for
            // review when the job completes, so generation requires a device
            // token — fail closed BEFORE the item is resolved or any job is
            // queued. A client factory null means no device token is configured;
            // a read-scoped/absent token fails the ScopeGate the same way the
            // dashboard publish action does.
            var communityClient = AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
            if (communityClient is null)
            {
                return BadRequest(new
                {
                    error = "a Community device token is required to generate filters (generated filters are published to the Community registry automatically) — add it in Settings → Connection"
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

    /// <summary>
    /// Series enqueue core (public for tests; routed from
    /// <see cref="CreateCore"/> when <c>seriesItemId</c> is set). Runs the
    /// SAME gates in the SAME order as the movie path BEFORE persisting
    /// anything, then discovers the series' library episodes, applies the
    /// season scope (default: all seasons except Specials), dedupes against an
    /// active batch covering the same effective episode set, fans out one
    /// per-episode queue job per in-scope episode, persists the batch and
    /// kicks the runner.
    /// </summary>
    [NonAction]
    public IActionResult CreateSeriesCore(GenerationJobCreateRequest? request)
    {
        try
        {
            if (request is null || string.IsNullOrWhiteSpace(request.SeriesItemId))
            {
                return BadRequest(new { error = "seriesItemId is required" });
            }

            if (request.Seasons is not null && request.Seasons.Any(s => s < 0))
            {
                return BadRequest(new { error = "seasons must be >= 0" });
            }

            var configStore = HttpContext?.RequestServices
                ?.GetService(typeof(IGenerationConfigStore)) as IGenerationConfigStore;
            if (configStore is null)
            {
                return ServiceUnavailable(new { error = "generation configuration store unavailable" });
            }

            var config = configStore.Get();
            if (!config.GenerationEnabled)
            {
                return BadRequest(new { error = "generation is disabled" });
            }

            // Same fail-closed Community publish gates as the movie path.
            var communityClient = AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
            if (communityClient is null)
            {
                return BadRequest(new
                {
                    error = "a Community device token is required to generate filters (generated filters are published to the Community registry automatically) — add it in Settings → Connection"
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
                ?.GetService(typeof(IGenerationItemProvisioner)) as IGenerationItemProvisioner;
            var seriesInfo = provisioner?.Resolve(request.SeriesItemId.Trim());
            if (seriesInfo is null)
            {
                return NotFound(new { error = "series not found" });
            }

            if (!string.Equals(seriesInfo.MediaType, "Series", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { error = "seriesItemId must reference a Series item" });
            }

            if (!TryGetTmdbId(seriesInfo.ProviderIds, out var seriesTmdbId))
            {
                return BadRequest(new { error = "series has no TMDB id — Community publishing requires work.tmdbId" });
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
                ?.GetService(typeof(IGenerationPipeline)) as IGenerationPipeline;
            var queue = HttpContext?.RequestServices
                ?.GetService(typeof(GenerationJobQueue)) as GenerationJobQueue;
            if (pipeline is null || queue is null)
            {
                return ServiceUnavailable(new { error = "generation pipeline or queue unavailable" });
            }

            var batchStore = HttpContext?.RequestServices
                ?.GetService(typeof(SeriesGenerationBatchStore)) as SeriesGenerationBatchStore;
            if (batchStore is null)
            {
                return ServiceUnavailable(new { error = "series batch store unavailable" });
            }

            var fingerprint = pipeline.ConfigurationFingerprint;
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                return ServiceUnavailable(new { error = "pipeline configuration fingerprint unavailable" });
            }

            var libraryManager = HttpContext?.RequestServices
                ?.GetService(typeof(ILibraryManager)) as ILibraryManager;
            if (libraryManager is null)
            {
                return ServiceUnavailable(new { error = "library manager unavailable" });
            }

            if (!Guid.TryParse(seriesInfo.ItemId, out var seriesGuid))
            {
                return BadRequest(new { error = "no episodes found for series in the requested season scope" });
            }

            var discovered = BuildEpisodeList(libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { seriesGuid },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true
            }));
            var scopedEpisodes = ApplySeasonScope(discovered, request.Seasons);
            if (scopedEpisodes.Count == 0)
            {
                return BadRequest(new { error = "no episodes found for series in the requested season scope" });
            }

            var seriesItemId = seriesGuid.ToString("N");
            var now = DateTimeOffset.UtcNow;
            var scopeIds = new HashSet<string>(
                scopedEpisodes.Select(e => e.ItemId), StringComparer.OrdinalIgnoreCase);
            var queueJobs = queue.Jobs;

            // Batch dedupe: an existing batch for the same series whose child
            // set matches the effective in-scope episode set AND that still has
            // a Queued/Running child blocks a duplicate fan-out.
            var existingBatch = batchStore.Batches
                .Where(b => string.Equals(b.SeriesItemId, seriesItemId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
                .FirstOrDefault(b =>
                    new HashSet<string>(b.Episodes.Select(e => e.EpisodeItemId), StringComparer.OrdinalIgnoreCase)
                        .SetEquals(scopeIds) &&
                    b.Episodes.Any(e => queueJobs.Any(j =>
                        string.Equals(j.JobId, e.JobId, StringComparison.Ordinal) &&
                        j.Status is GenerationJobStatus.Queued or GenerationJobStatus.Running)));
            if (existingBatch is not null)
            {
                return Ok(new
                {
                    ok = true,
                    created = false,
                    batchId = existingBatch.BatchId,
                    status = existingBatch.Status.ToString(),
                    episodes = existingBatch.Episodes.Select(e => new
                    {
                        itemId = e.EpisodeItemId,
                        seasonNumber = e.SeasonNumber,
                        episodeNumber = e.EpisodeNumber,
                        title = e.EpisodeTitle,
                        jobId = e.JobId,
                        created = false
                    }).ToList()
                });
            }

            var batchEpisodes = new List<SeriesBatchEpisode>(scopedEpisodes.Count);
            foreach (var episode in scopedEpisodes)
            {
                var (job, created) = queue.Enqueue(
                    new GenerationJobRequest(episode.ItemId, null, categories, request.Regenerate == true),
                    fingerprint);
                if (job is null)
                {
                    // The queue re-checks the enabled gate (defense in depth).
                    return BadRequest(new { error = "generation is disabled" });
                }

                batchEpisodes.Add(new SeriesBatchEpisode(
                    episode.ItemId,
                    episode.SeasonNumber,
                    episode.EpisodeNumber,
                    episode.Title,
                    job.JobId,
                    Reused: !created));
            }

            var batchId =
                $"sgb-{seriesGuid.ToString("N").ToLowerInvariant()[..8]}-{now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)}";
            var batch = new SeriesGenerationBatch(
                BatchId: batchId,
                SeriesItemId: seriesItemId,
                SeriesTitle: seriesInfo.Title,
                SeriesTmdbId: seriesTmdbId,
                SeriesYear: seriesInfo.Year,
                SeasonScope: request.Seasons is { Count: > 0 }
                    ? request.Seasons.Distinct().OrderBy(s => s).ToList()
                    : null,
                Status: SeriesBatchStatus.Queued,
                CreatedUtc: now,
                UpdatedUtc: null,
                Episodes: batchEpisodes);

            var jobLookup = queue.Jobs
                .GroupBy(j => j.JobId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var childStatuses = batchEpisodes
                .Select(e => jobLookup.TryGetValue(e.JobId, out var child)
                    ? child.Status
                    : (GenerationJobStatus?)null)
                .ToList();
            SeriesBatchStatus initialStatus;
            if (childStatuses.Any(s => s == GenerationJobStatus.Queued))
            {
                initialStatus = SeriesBatchStatus.Queued;
            }
            else if (childStatuses.Any(s => s == GenerationJobStatus.Running))
            {
                initialStatus = SeriesBatchStatus.Running;
            }
            else
            {
                // All-reused case: compute the terminal roll-up so a Generate
                // click on a fully generated series yields a terminal batch.
                initialStatus = SeriesGenerationBatchStore.RollUp(queue.Jobs, batchEpisodes, batchId);
            }

            batch = batch with { Status = initialStatus };
            batchStore.Upsert(batch);
            KickRunner();

            return Ok(new
            {
                ok = true,
                created = true,
                batchId = batch.BatchId,
                status = batch.Status.ToString(),
                episodes = batch.Episodes.Select(e => new
                {
                    itemId = e.EpisodeItemId,
                    seasonNumber = e.SeasonNumber,
                    episodeNumber = e.EpisodeNumber,
                    title = e.EpisodeTitle,
                    jobId = e.JobId,
                    created = !e.Reused
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { error = $"unexpected failure ({ex.GetType().Name})" });
        }
    }

    private static bool IsSeriesFilterDocument(FilterDocument document) =>
        document.SchemaVersion == 3 ||
        string.Equals(document.Work?.MediaType, "series", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetTmdbId(IReadOnlyDictionary<string, string>? providerIds, out long tmdbId)
    {
        tmdbId = 0;
        var parsed = TryParseProviderLong(providerIds, "Tmdb");
        if (parsed is not > 0)
        {
            return false;
        }

        tmdbId = parsed.Value;
        return true;
    }

    private static long? TryParseProviderLong(IReadOnlyDictionary<string, string>? providerIds, string key)
    {
        if (providerIds is null)
        {
            return null;
        }

        string? value = null;
        foreach (var pair in providerIds)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
               parsed > 0
            ? parsed
            : null;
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
