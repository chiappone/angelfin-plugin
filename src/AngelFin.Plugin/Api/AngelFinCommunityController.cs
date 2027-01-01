using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Telemetry;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Api;

/// <summary>Outcome of the dashboard "fetch approved draft" deploy action (PLG-105).</summary>
public sealed record CommunityFetchOutcome(
    bool Ok,
    string Detail,
    string? FilterId = null,
    string? RevisionId = null,
    int? Revision = null,
    string? Status = null,
    string? ETag = null,
    string? WrittenPath = null);

/// <summary>
/// Outcome of the dashboard publish action. <see cref="NeedsConfirmation"/> is
/// the explicit user-approval step: the first call (confirm != yes) returns the
/// draft summary for the confirmation page and performs NO network call.
/// </summary>
public sealed record CommunityPublishOutcome(
    bool Ok,
    string Detail,
    bool NeedsConfirmation = false,
    string? FilterId = null,
    string? RevisionId = null,
    int? Revision = null,
    string? Status = null,
    string? ETag = null,
    bool CanPublishNewAfter404 = false,
    string? PriorChainId = null);

/// <summary>
/// Outcome of the dashboard one-click Community report action (PLG-055).
/// </summary>
public sealed record CommunityReportOutcome(
    bool Ok,
    string Detail,
    string? ReportId = null,
    string? FilterId = null,
    string? RevisionId = null,
    string? Kind = null);

/// <summary>
/// Outcome of the dashboard Community browse/search action (public registry
/// filter listing). <see cref="Items"/> is null unless <see cref="Ok"/>.
/// </summary>
public sealed record CommunityBrowseOutcome(
    bool Ok,
    string Detail,
    int? Total = null,
    int? Page = null,
    int? PageSize = null,
    IReadOnlyList<CommunitySearchItem>? Items = null);

/// <summary>
/// PLG-105 dashboard Community actions:
/// - POST /AngelFin/community/fetch — fetch the APPROVED latest revision of a
///   Community filter and feed it into the existing filter-load path (the
///   document is written to the filter data directory, where the FilterLoader
///   hot-picks it up exactly like any other delivered filter).
/// - POST /AngelFin/community/publish — publish a local completed generation
///   draft to Community as a NEW filter chain (via:"plugin") or a new revision
///   of an existing chain, behind an explicit user approval step. Machine-
///   generated submissions land PENDING_REVIEW server-side; that status is
///   surfaced in the result.
/// All results avoid echoing credential material; the device token only ever
/// rides the Authorization header.
/// </summary>
[Route("AngelFin/community")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinCommunityController : ControllerBase
{
    [HttpPost("fetch")]
    public async Task<IActionResult> Fetch([FromForm] string? filterId, [FromForm] string? etag)
    {
        var inventoryService = HttpContext?.RequestServices?.GetService(typeof(LibraryInventoryService))
            as LibraryInventoryService;
        var outcome = await FetchCore(filterId, etag, inventory: inventoryService?.Current).ConfigureAwait(false);
        return CommunityResultPage("Deploy from Community", outcome.Ok, outcome.Detail, outcome);
    }

    /// <summary>
    /// GET /AngelFin/community/browse — proxy over the PUBLIC registry filter
    /// search for the dashboard "Browse Community" card. Same-origin JSON for
    /// the dashboard JS: hand-picked camelCase field names (PascalCase DTO
    /// serialization would break the dashboard scripts). No credential
    /// material is echoed; the underlying registry request is anonymous.
    /// </summary>
    [HttpGet("browse")]
    public async Task<IActionResult> Browse(string? q, int page = 1)
    {
        var outcome = await BrowseCore(q, page).ConfigureAwait(false);
        if (!outcome.Ok || outcome.Items is null)
        {
            return Ok(new { ok = false, error = outcome.Detail });
        }

        return Ok(new
        {
            ok = true,
            total = outcome.Total,
            page = outcome.Page,
            pageSize = outcome.PageSize,
            items = outcome.Items.Select(i => new
            {
                filterId = i.FilterId,
                title = i.Title,
                year = i.Year,
                editionName = i.EditionName,
                runtimeMs = i.RuntimeMs,
                muteCount = i.MuteCount,
                skipCount = i.SkipCount,
                revisionCount = i.RevisionCount,
                latestRevisionId = i.LatestRevisionId,
                createdAt = i.CreatedAt,
                coverage = i.Coverage
            }).ToList()
        });
    }

    /// <summary>Core browse logic shared by the endpoint and tests. [NonAction] keeps the optional complex-type parameter out of ASP.NET binding inference.</summary>
    [NonAction]
    public async Task<CommunityBrowseOutcome> BrowseCore(string? query, int page, ICommunityDraftClient? client = null)
    {
        using var activity = CommunityActivityScope.User();

        if (page < 1)
        {
            page = 1;
        }

        client ??= AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
        if (client is null)
        {
            return new CommunityBrowseOutcome(false,
                "Community registry is not configured (local-only mode) — set the Community URL and credentials in Settings → Connection first.");
        }

        try
        {
            var result = await client.SearchAsync(query, page).ConfigureAwait(false);
            return new CommunityBrowseOutcome(true, "ok",
                Total: result.Total, Page: result.Page, PageSize: result.PageSize, Items: result.Items);
        }
        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or JsonException)
        {
            return new CommunityBrowseOutcome(false, $"Community browse failed: {ex.Message}");
        }
    }

    [HttpPost("publish")]
    public async Task<IActionResult> Publish(
        [FromForm] string? jobId, [FromForm] string? mode, [FromForm] string? filterId, [FromForm] string? confirm,
        [FromForm] string? confirmNewAfter404 = null)
    {
        // Resolve the item's TMDB provider facts so the draft can be mapped
        // into a registry-schema-valid document (CommunityIngestMapper).
        var provisioner = HttpContext?.RequestServices
            .GetService(typeof(Generation.Pipeline.IGenerationItemProvisioner)) as Generation.Pipeline.IGenerationItemProvisioner;

        var confirmNew = confirmNewAfter404 is not null &&
                         (confirmNewAfter404.Equals("1", StringComparison.Ordinal) ||
                          confirmNewAfter404.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                          confirmNewAfter404.Equals("yes", StringComparison.OrdinalIgnoreCase));
        var (outcome, job, draftSummary) = await PublishCore(
            jobId, mode, filterId, confirm,
            itemResolver: provisioner is null ? null : provisioner.Resolve,
            confirmNewAfter404: confirmNew).ConfigureAwait(false);
        if (outcome.NeedsConfirmation)
        {
            return CommunityConfirmPage(job!, draftSummary!, jobId!, mode ?? "new", filterId ?? string.Empty);
        }

        return CommunityResultPage("Publish to Community", outcome.Ok, outcome.Detail, outcome, jobId);
    }

    /// <summary>Core deploy logic shared by the endpoint and tests. [NonAction] keeps the optional parameters out of ASP.NET binding inference.</summary>
    [NonAction]
    public async Task<CommunityFetchOutcome> FetchCore(string? filterId, string? cachedEtag = null,
        ICommunityDraftClient? client = null, LibraryInventorySnapshot? inventory = null,
        ICommunityPublicationStore? publications = null)
    {
        // User-initiated dashboard action: marks outbound Community calls as
        // X-AngelFin-Activity: user (PLG-073).
        using var activity = CommunityActivityScope.User();

        if (string.IsNullOrWhiteSpace(filterId))
        {
            return new CommunityFetchOutcome(false, "filterId is required.");
        }

        client ??= AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
        if (client is null)
        {
            return new CommunityFetchOutcome(false,
                "Community registry is not configured (local-only mode) — set the Community URL and credentials in Settings → Connection first.");
        }

        CommunityFetchLatestResult latest;
        try
        {
            latest = await client.FetchLatestAsync(filterId, cachedEtag).ConfigureAwait(false);
        }
        catch (RegistryClientException ex)
        {
            return new CommunityFetchOutcome(false, $"Community fetch failed: {ex.Message}", FilterId: filterId);
        }
        catch (HttpRequestException ex)
        {
            return new CommunityFetchOutcome(false, $"Community fetch failed: {ex.Message}", FilterId: filterId);
        }

        if (latest.NotModified)
        {
            return new CommunityFetchOutcome(true,
                $"Filter {filterId} is unchanged (ETag {latest.ETag ?? "-"}); the deployed copy is already current.",
                FilterId: filterId, ETag: latest.ETag);
        }

        if (latest.DocumentJson is null)
        {
            return new CommunityFetchOutcome(false,
                $"Community returned revision {latest.RevisionId ?? "-"} without a document.",
                FilterId: filterId, RevisionId: latest.RevisionId, Status: latest.Status, ETag: latest.ETag);
        }

        // Same validation path as locally delivered documents (spec §3.2):
        // quarantined documents are never deployed.
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var doc = loader.TryParseJson(latest.DocumentJson, $"community:{filterId}");
        if (doc is null)
        {
            return new CommunityFetchOutcome(false,
                "Fetched document failed schema-v1 parsing — not deployed.",
                FilterId: filterId, RevisionId: latest.RevisionId, Status: latest.Status, ETag: latest.ETag);
        }

        var errors = loader.Validate(doc);
        if (errors.Count > 0)
        {
            return new CommunityFetchOutcome(false,
                "Fetched document failed validation and was NOT deployed: " + string.Join("; ", errors),
                FilterId: filterId, RevisionId: latest.RevisionId, Status: latest.Status, ETag: latest.ETag);
        }

        if (!string.IsNullOrWhiteSpace(latest.Status) &&
            !string.Equals(latest.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            return new CommunityFetchOutcome(false,
                $"Revision {latest.RevisionId ?? "-"} is {latest.Status}, not APPROVED — only approved revisions are deployed.",
                FilterId: filterId, RevisionId: latest.RevisionId, Revision: latest.Revision,
                Status: latest.Status, ETag: latest.ETag);
        }

        var targetDirectory = AngelFinRuntime.FilterDataDirectory;
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return new CommunityFetchOutcome(false,
                "Filter data directory unavailable — cannot deploy.",
                FilterId: filterId, RevisionId: latest.RevisionId, Status: latest.Status, ETag: latest.ETag);
        }

        try
        {
            Directory.CreateDirectory(targetDirectory);
            var path = Path.Combine(targetDirectory, SafeFileName(filterId!) + ".json");
            await System.IO.File.WriteAllTextAsync(path, latest.DocumentJson).ConfigureAwait(false);
            var detail = $"Deployed revision {latest.RevisionId ?? "-"} of {filterId} to the filter directory; the loader picks it up within seconds.";

            // Record the fetched registry chain identity so filters installed
            // from Community surface as published in the dashboard. Best
            // effort: a store failure never fails the deploy.
            var store = publications ?? AngelFinRuntime.CommunityPublicationStore;
            if (store is not null)
            {
                try
                {
                    store.Record(new CommunityPublication(
                        filterId!,
                        latest.RevisionId,
                        latest.Revision,
                        latest.ETag,
                        DateTimeOffset.UtcNow,
                        latest.Status));
                }
                catch (Exception)
                {
                    // Publication store is best-effort; deploy already succeeded.
                }
            }

            // A freshly deployed filter can make items ready: best-effort tagline reconcile.
            AngelFinRuntime.ReconcileTaglinesBestEffort();

            // Wave 3: auto-analyze on download (opt-in) — enqueue the deployed
            // filter for its local media candidates, bounded and best-effort.
            EnqueueAutoAnalyzeBestEffort(filterId!, doc, inventory);

            var fitNote = LibraryFitNote(LibraryFitEvaluator.Evaluate(doc, inventory));
            if (fitNote is not null)
            {
                detail = detail + "\n" + fitNote;
            }

            return new CommunityFetchOutcome(true, detail,
                FilterId: filterId, RevisionId: latest.RevisionId, Revision: latest.Revision,
                Status: latest.Status, ETag: latest.ETag, WrittenPath: path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CommunityFetchOutcome(false,
                $"Could not write the fetched document: {ex.Message}",
                FilterId: filterId, RevisionId: latest.RevisionId, Status: latest.Status, ETag: latest.ETag);
        }
    }

    private void EnqueueAutoAnalyzeBestEffort(
        string filterId,
        FilterDocument doc,
        LibraryInventorySnapshot? inventory)
    {
        try
        {
            var settings = AngelFinRuntime.SynchronizationService?.Settings
                ?? AngelFinRuntime.SynchronizationStore?.LoadSettings();
            if (settings is null || !settings.AutoAnalyzeOnDownload)
            {
                return;
            }

            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return;
            }

            var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
            var candidates = SynchronizationMediaCandidates.Resolve(
                doc, inventory, libraryManager, SynchronizationMediaCandidates.MaxCandidates);
            var enqueued = 0;
            foreach (var candidate in candidates)
            {
                var key = new SynchronizationKey(
                    candidate.ItemId,
                    candidate.MediaSourceId ?? string.Empty,
                    candidate.EpisodeKey ?? string.Empty,
                    filterId,
                    doc.RevisionId);
                if (queue.Enqueue(key, "auto-analyze-on-download"))
                {
                    enqueued++;
                }
            }

            if (enqueued > 0)
            {
                try
                {
                    var taskManager = HttpContext?.RequestServices?.GetService(typeof(ITaskManager)) as ITaskManager;
                    taskManager?.QueueScheduledTask<Scheduling.SynchronizationAnalysisJellyfinTask>();
                }
                catch
                {
                    // Fail-open: the task interval trigger picks the queue up later.
                }
            }
        }
        catch
        {
            // Auto-analyze is best-effort — never fail or block a deploy.
        }
    }

    /// <summary>
    /// Core publish logic shared by the endpoint and tests. When
    /// <paramref name="confirm"/> is not "yes", returns the draft summary with
    /// <see cref="CommunityPublishOutcome.NeedsConfirmation"/> and performs no
    /// network call — the explicit approval step.
    /// </summary>
    [NonAction]
    public async Task<(CommunityPublishOutcome Outcome, GenerationJob? Job, string? DraftSummary)> PublishCore(
        string? jobId, string? mode, string? filterId, string? confirm,
        ICommunityDraftClient? client = null, GenerationJobQueue? queue = null,
        Security.DeviceToken? publishToken = null, ICommunityPublicationStore? publications = null,
        Func<string, Generation.Pipeline.GenerationItemInfo?>? itemResolver = null,
        bool confirmNewAfter404 = false)
    {
        using var activity = CommunityActivityScope.User();

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return (new CommunityPublishOutcome(false, "jobId is required."), null, null);
        }

        queue ??= NewDashboardQueue();
        if (queue is null)
        {
            return (new CommunityPublishOutcome(false, "Generation is not configured — no drafts to publish."), null, null);
        }

        var job = queue.Jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
        if (job is null)
        {
            return (new CommunityPublishOutcome(false, $"Unknown generation job {jobId}."), null, null);
        }

        if (job.Status != GenerationJobStatus.Completed || string.IsNullOrWhiteSpace(job.DraftPath))
        {
            return (new CommunityPublishOutcome(false,
                $"Job {jobId} has no completed draft to publish (status {job.Status})."), job, null);
        }

        string documentJson;
        try
        {
            documentJson = await System.IO.File.ReadAllTextAsync(job.DraftPath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (new CommunityPublishOutcome(false, $"Draft file unreadable: {ex.Message}"), job, null);
        }

        // Explicit user approval step: render the summary first; nothing is
        // sent to Community until the admin confirms.
        if (!string.Equals(confirm, "yes", StringComparison.OrdinalIgnoreCase))
        {
            return (new CommunityPublishOutcome(true, "Confirmation required.", NeedsConfirmation: true),
                job, SummarizeDraft(documentJson));
        }

        // PLG-053 fail-closed publish scope: publishing requires a valid,
        // publish-scoped device token (ScopeGate). When a token can be
        // resolved (explicit parameter or the runtime resolver wired by the
        // plugin), the gate runs BEFORE any client is created or request is
        // issued — a revoked, absent or read-only token produces a disclosed
        // failure outcome and ZERO outbound HTTP calls.
        var publishScopeToken = publishToken ?? AngelFinRuntime.PublishTokenResolver?.Invoke();
        if (publishToken is not null || AngelFinRuntime.PublishTokenResolver is not null)
        {
            try
            {
                ScopeGate.Require(publishScopeToken, TokenScope.Publish);
            }
            catch (DeviceTokenUnauthorizedException ex)
            {
                return (new CommunityPublishOutcome(false,
                        $"Publish blocked (fail closed): {ex.Message} — no request was sent.",
                        FilterId: filterId),
                    job, null);
            }
        }

        client ??= AngelFinRuntime.CommunityDraftClientFactory?.Invoke();
        if (client is null)
        {
            return (new CommunityPublishOutcome(false,
                "Community registry is not configured (local-only mode) — set the Community URL and credentials in Settings → Connection first."), job, null);
        }

        // Regenerated movie: an earlier job for the same item AND work with a
        // CommunityFilterId means this publish targets that chain as a REVISION
        // (series already does this via prior batches). First-time movies keep
        // the existing new-chain behavior. If the target chain is missing or
        // belongs to another account the registry rejects the revision and we
        // fail clearly — never silently create a new chain.
        var priorChainId = CommunityRevisionTarget.FindPriorMovieChainId(queue.Jobs, job, documentJson);
        var explicitNewAfter404 = confirmNewAfter404 ||
                                  string.Equals(mode, "new-after-404", StringComparison.OrdinalIgnoreCase);
        var requestedRevision = string.Equals(mode, "revision", StringComparison.OrdinalIgnoreCase);
        var publishTarget = requestedRevision ? filterId : priorChainId;
        if (requestedRevision)
        {
            publishTarget ??= priorChainId;
        }

        var publishMode = !string.IsNullOrWhiteSpace(publishTarget) || requestedRevision ? "revision" : "new";
        var rawDocumentJson = documentJson;
        Generation.Pipeline.GenerationItemInfo? resolvedItem = null;

        // Registry schema-v1 requires filterId, work.tmdbId, work.mediaType and
        // edition.name; the pipeline's draft speaks Jellyfin shapes ("Video",
        // no tmdb, no identity). Map exactly like the ingest hook does — found
        // live 2026-12-14: the raw draft was rejected 400 on those fields.
        // Without a resolver (unit tests) the draft is sent as-is.
        if (itemResolver is not null)
        {
            resolvedItem = itemResolver(job.ItemId);
            if (!CommunityIngestMapper.TryBuildIngestDocument(
                    rawDocumentJson, resolvedItem, out var mappedJson, out var mapError,
                    filterIdOverride: publishMode == "revision" ? publishTarget : null))
            {
                return (new CommunityPublishOutcome(false, $"Publish blocked: {mapError}."), job, null);
            }

            documentJson = mappedJson;
        }

        try
        {
            CommunityPublishResult? result = null;
            var publishedMode = publishMode;
            if (publishMode == "revision")
            {
                try
                {
                    result = await client.PublishRevisionAsync(publishTarget ?? string.Empty, documentJson)
                        .ConfigureAwait(false);
                }
                catch (RegistryClientException ex) when (ex.StatusCode == 404 && explicitNewAfter404)
                {
                    // Explicit, confirmed publish-as-new — allowed ONLY after the
                    // actual registry 404 for the prior chain. Never automatic
                    // (requires confirmNewAfter404 / mode=new-after-404) and
                    // never offered for a 403.
                    if (itemResolver is not null && resolvedItem is not null)
                    {
                        if (!CommunityIngestMapper.TryBuildIngestDocument(
                                rawDocumentJson, resolvedItem, out var mappedNewJson, out var mapError))
                        {
                            return (new CommunityPublishOutcome(false, $"Publish blocked: {mapError}."), job, null);
                        }

                        documentJson = mappedNewJson;
                    }

                    try
                    {
                        result = await client.PublishFilterAsync(documentJson).ConfigureAwait(false);
                    }
                    catch (Exception newEx) when (newEx is RegistryClientException or HttpRequestException or JsonException)
                    {
                        return (new CommunityPublishOutcome(false, $"Publish failed: {newEx.Message}"), job, null);
                    }

                    publishedMode = "new";
                }
            }
            else
            {
                result = await client.PublishFilterAsync(documentJson).ConfigureAwait(false);
            }

            if (result is null)
            {
                return (new CommunityPublishOutcome(false, "Publish failed: registry returned no result."), job, null);
            }

            var statusNote = string.Equals(result.Status, "PENDING_REVIEW", StringComparison.OrdinalIgnoreCase)
                ? " — held PENDING_REVIEW (machine-generated submissions require a Community review)"
                : string.Empty;

            // PLG-053: persist the returned publication identity (filterId,
            // revisionId, revision, etag, status, timestamp) so it survives
            // restarts and is shown in the dashboard Filters section. A
            // persistence failure never fails the publish itself.
            var persistedNote = string.Empty;
            var publicationFilterId = result.FilterId
                ?? (publishedMode == "revision" ? publishTarget : null);
            if (!string.IsNullOrWhiteSpace(publicationFilterId) || !string.IsNullOrWhiteSpace(result.RevisionId))
            {
                var store = publications ?? AngelFinRuntime.CommunityPublicationStore;
                if (store is not null)
                {
                    try
                    {
                        store.Record(new CommunityPublication(
                            publicationFilterId ?? string.Empty,
                            result.RevisionId,
                            result.Revision,
                            result.ETag,
                            DateTimeOffset.UtcNow,
                            result.Status));
                        persistedNote = " Publication identity recorded locally (shown in the Filters section, survives restarts).";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        persistedNote = " Publication identity could not be recorded locally.";
                    }
                }
            }

            // Reviewer evidence frames: same best-effort upload as the runner's
            // auto-publish. The job's work directory sits next to the draft, so
            // a manual retry publish also attaches evidence when the pipeline
            // wrote any. Never fails the publish.
            var evidenceNote = string.Empty;
            if (string.Equals(result.Status, "PENDING_REVIEW", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(publicationFilterId) &&
                !string.IsNullOrWhiteSpace(result.RevisionId) &&
                !string.IsNullOrWhiteSpace(job.DraftPath))
            {
                var (uploaded, evidenceError) = await CommunityEvidenceUploader
                    .TryUploadAsync(client, publicationFilterId, result.RevisionId, Path.GetDirectoryName(job.DraftPath))
                    .ConfigureAwait(false);
                if (evidenceError is not null)
                {
                    evidenceNote = $" Evidence upload failed: {evidenceError}.";
                }
                else if (uploaded is > 0)
                {
                    evidenceNote = $" Uploaded {uploaded.Value} evidence frame(s).";
                }
            }

            return (new CommunityPublishOutcome(true,
                    $"Published {publishedMode} revision {result.RevisionId ?? "-"} (ETag {result.ETag ?? "-"}){statusNote}.{persistedNote}{evidenceNote}",
                    FilterId: result.FilterId ?? (publishedMode == "revision" ? publishTarget : null),
                    RevisionId: result.RevisionId, Revision: result.Revision,
                    Status: result.Status, ETag: result.ETag),
                job, null);
        }
        catch (ArgumentException ex)
        {
            return (new CommunityPublishOutcome(false, ex.Message), job, null);
        }
        catch (RegistryClientException ex) when (publishMode == "revision" && publishTarget is not null)
        {
            var failure = CommunityRevisionTarget.DescribeRevisionFailure(publishTarget, ex.StatusCode, ex.Message, ex.ErrorCode);
            if (ex.StatusCode == 404)
            {
                failure += " To publish this regenerated movie as a NEW chain instead, retry with explicit confirmation: " +
                           "mode='new-after-404' (or confirmNewAfter404=true). The publish-as-new choice is offered only after a 404 " +
                           "for the prior chain; it is never automatic and never allowed for a 403.";
            }

            var canOfferNew = ex.StatusCode == 404;
            return (new CommunityPublishOutcome(
                false,
                failure,
                CanPublishNewAfter404: canOfferNew,
                PriorChainId: canOfferNew ? publishTarget : null),
                job, null);
        }
        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or JsonException)
        {
            return (new CommunityPublishOutcome(false, $"Publish failed: {ex.Message}"), job, null);
        }
    }

    /// <summary>
    /// PLG-055: one-click content-issue report from the dashboard Activity
    /// section — files a wrong-skip / missed-content report against a concrete
    /// revision with the scoped device token. Single attempt, no retry loop;
    /// 401/403 mark the token invalid (fail closed per ScopeGate semantics).
    /// In local-only mode (no Community URL/token) NO request is sent.
    /// </summary>
    [HttpPost("report")]
    public async Task<IActionResult> Report(
        [FromForm] string? filterId, [FromForm] string? revisionId, [FromForm] string? kind,
        [FromForm] string? occurredAt, [FromForm] string? note)
    {
        var outcome = await ReportCore(filterId, revisionId, kind, occurredAt, note).ConfigureAwait(false);
        return CommunityResultPage("Report to Community", outcome.Ok, outcome.Detail, outcome);
    }

    /// <summary>Core report logic shared by the endpoint and tests. [NonAction] keeps the optional parameters out of ASP.NET binding inference.</summary>
    [NonAction]
    public async Task<CommunityReportOutcome> ReportCore(
        string? filterId, string? revisionId, string? kind, string? occurredAt, string? note,
        ICommunityReportClient? client = null)
    {
        using var activity = CommunityActivityScope.User();

        if (string.IsNullOrWhiteSpace(filterId))
        {
            return new CommunityReportOutcome(false, "filterId is required.");
        }

        if (string.IsNullOrWhiteSpace(revisionId))
        {
            return new CommunityReportOutcome(false, "revisionId is required.", FilterId: filterId);
        }

        var normalizedKind = kind?.Trim().ToLowerInvariant();
        if (normalizedKind is null || !CommunityReportKinds.IsValid(normalizedKind))
        {
            return new CommunityReportOutcome(false,
                "kind must be 'wrong-skip' or 'missed-content'.",
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }

        if (!DateTimeOffset.TryParse(
                occurredAt,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var occurredAtUtc))
        {
            return new CommunityReportOutcome(false,
                "occurredAt must be an ISO 8601 timestamp.",
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }

        if (note is { Length: > 500 })
        {
            return new CommunityReportOutcome(false,
                "note must be 500 characters or fewer.",
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }

        client ??= AngelFinRuntime.CommunityReportClientFactory?.Invoke();
        if (client is null)
        {
            // Local-only mode: zero outbound calls, disclosed inline.
            return new CommunityReportOutcome(false,
                "Community reporting is not configured (local-only mode) — no report was sent and no outbound request was made. Set the Community URL and credentials in Settings → Connection first.",
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }

        try
        {
            var result = await client
                .ReportAsync(new CommunityReportRequest(filterId, revisionId, normalizedKind, occurredAtUtc, note))
                .ConfigureAwait(false);
            return new CommunityReportOutcome(
                result.Ok, result.Detail, result.ReportId, result.FilterId, result.RevisionId, result.Kind);
        }
        catch (DeviceTokenUnauthorizedException ex)
        {
            // Fail closed per ScopeGate semantics — invalid/insufficient token,
            // never retried; the admin must replace the token.
            return new CommunityReportOutcome(false, ex.Message,
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }
        catch (ArgumentException ex)
        {
            return new CommunityReportOutcome(false, ex.Message,
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }
        catch (Exception ex) when (ex is RegistryClientException or HttpRequestException or JsonException)
        {
            return new CommunityReportOutcome(false, $"Report failed: {ex.Message}",
                FilterId: filterId, RevisionId: revisionId, Kind: normalizedKind);
        }
    }

    private static GenerationJobQueue? NewDashboardQueue()
    {
        var generationDirectory = AngelFinRuntime.GenerationDirectory;
        if (string.IsNullOrWhiteSpace(generationDirectory))
        {
            return null;
        }

        return new GenerationJobQueue(
            generationDirectory,
            new GenerationConfigStore(generationDirectory, _ => { }),
            warn: _ => { });
    }

    /// <summary>One-line human summary of a draft document for the confirmation page.</summary>
    private static string SummarizeDraft(string documentJson)
    {
        try
        {
            using var payload = JsonDocument.Parse(documentJson);
            var root = payload.RootElement;
            string title = "?";
            long? year = null;
            int entryCount = 0;
            if (root.TryGetProperty("work", out var work) && work.TryGetProperty("title", out var t))
            {
                title = t.GetString() ?? "?";
                if (work.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetInt64(out var yr))
                {
                    year = yr;
                }
            }

            if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                entryCount = entries.GetArrayLength();
            }

            return $"{title} ({year?.ToString() ?? "-"}) — {entryCount} entries";
        }
        catch (JsonException)
        {
            return "document summary unavailable";
        }
    }

    /// <summary>
    /// Human-readable library-compatibility note appended to a successful
    /// Deploy-from-Community outcome. NoWorkId/Unknown produce no line.
    /// </summary>
    private static string? LibraryFitNote(LibraryFitResult fit)
    {
        switch (fit.State)
        {
            case LibraryFitState.Fits:
                return fit.IsSeries
                    ? $"Compatibility: matches {fit.FittingEpisodes} of {fit.TotalEpisodes} library episodes."
                    : $"Compatibility: matches a library file ({LibraryFitEvaluator.FormatRuntime(fit.MatchedRuntimeMs ?? 0)}).";
            case LibraryFitState.RuntimeMismatch:
                if (fit.IsSeries)
                {
                    var seriesDetail = fit.MismatchSummary ?? fit.Detail;
                    return $"Warning: incompatible — {seriesDetail}; mismatched episodes will not enforce until a matching library file is present.";
                }

                var libraryRuntime = fit.ClosestRuntimeMs ?? 0;
                var filterRuntime = fit.FilterRuntimeMs ?? 0;
                var delta = Math.Abs(fit.DeltaMs ?? 0);
                return $"Warning: incompatible — no library file matches this edition runtime (closest library file is "
                    + $"{LibraryFitEvaluator.FormatRuntime(libraryRuntime)} vs filter "
                    + $"{LibraryFitEvaluator.FormatRuntime(filterRuntime)}, "
                    + $"Δ {LibraryFitEvaluator.FormatRuntime(delta)}); the filter will not enforce until a matching file is present.";
            case LibraryFitState.NoLibraryFile:
                return "Note: no library item matches this work in the local library.";
            default:
                return null;
        }
    }

    /// <summary>Filesystem-safe deployment file name for a filter id.</summary>
    private static string SafeFileName(string filterId)
    {
        var builder = new StringBuilder();
        foreach (var c in filterId)
        {
            builder.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_'
                ? c
                : ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }

        return builder.Length == 0 ? "_empty" : builder.ToString();
    }

    internal IActionResult CommunityResultPage(
        string title, bool ok, string detail, object outcome, string? publishJobId = null)
    {
        var (json, jsonError) = TrySerialize(outcome);
        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head><meta charset='utf-8'><title>").Append(WebUtility.HtmlEncode(title)).Append("</title>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("</head><body><div class='content'><div class='card'><div class='card-hd'><h2>")
            .Append(WebUtility.HtmlEncode(title)).Append("</h2></div><div class='card-bd'>")
            .Append("<p><span class='status-pill ").Append(ok ? "ok" : "err").Append("'><span class='dot'></span>")
            .Append(ok ? "done" : "failed").Append("</span></p>")
            .Append("<p style='white-space:pre-line'>").Append(WebUtility.HtmlEncode(detail)).Append("</p>");

        if (outcome is CommunityPublishOutcome publish &&
            publish.CanPublishNewAfter404 &&
            !string.IsNullOrWhiteSpace(publishJobId))
        {
            // Offered ONLY after the registry answered 404 for the prior chain
            // (never for 403 or any other failure). Explicit button + confirm;
            // same HTML escaping as the other server-rendered forms. The form is
            // posted by scripted fetch with the Jellyfin Authorization header
            // (settings JS bindForms in-shell; inline script when standalone),
            // never by a raw no-header native form post.
            var confirmText = WebUtility.HtmlEncode(
                "The existing Community chain was not found (404). Publish this movie as a NEW Community chain? " +
                "This is never automatic.");
            html.Append("<form class='inline' method='post' action='/AngelFin/community/publish' data-confirm='")
                .Append(confirmText).Append("'>")
                .Append("<input type='hidden' name='jobId' value='").Append(WebUtility.HtmlEncode(publishJobId)).Append("'/>")
                .Append("<input type='hidden' name='mode' value='new-after-404'/>")
                .Append("<input type='hidden' name='filterId' value='").Append(WebUtility.HtmlEncode(publish.PriorChainId ?? string.Empty)).Append("'/>")
                .Append("<input type='hidden' name='confirm' value='yes'/>")
                .Append("<input type='hidden' name='confirmNewAfter404' value='true'/>")
                .Append("<button class='btn btn-danger' type='submit' data-publish-new-after-404='true'>Publish as new chain</button>")
                .Append("</form>");
        }

        if (json is not null)
        {
            html.Append("<p class='muted mono' style='word-break:break-all'>").Append(WebUtility.HtmlEncode(json)).Append("</p>");
        }
        else if (jsonError is not null)
        {
            html.Append("<p class='muted'>result payload: ").Append(WebUtility.HtmlEncode(jsonError)).Append("</p>");
        }

        html.Append("<p><a class='settings-link' href='/AngelFin'>&larr; back to dashboard</a></p>");

        html.Append("</div></div></div></body></html>");
        return Content(html.ToString(), "text/html; charset=utf-8");
    }

    private IActionResult CommunityConfirmPage(GenerationJob job, string draftSummary, string jobId, string mode, string filterId)
    {
        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head><meta charset='utf-8'><title>Publish to Community</title>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("</head><body><div class='content'><div class='card'><div class='card-hd'><h2>Publish draft to Community</h2></div><div class='card-bd'>")
            .Append("<p>Draft from generation job <span class='mono'>").Append(WebUtility.HtmlEncode(jobId)).Append("</span>: <strong>")
            .Append(WebUtility.HtmlEncode(draftSummary)).Append("</strong></p>")
            .Append("<p class='muted'>Machine-generated submissions land <span class='status-pill warn'>PENDING_REVIEW</span> on the Community registry until a reviewer approves them. The document is published with this server's scoped registry credential.</p>")
            .Append("<form class='inline' method='post' action='/AngelFin/community/publish'>")
            .Append("<input type='hidden' name='jobId' value='").Append(WebUtility.HtmlEncode(jobId)).Append("'/>")
            .Append("<input type='hidden' name='mode' value='").Append(WebUtility.HtmlEncode(mode)).Append("'/>")
            .Append("<input type='hidden' name='filterId' value='").Append(WebUtility.HtmlEncode(filterId)).Append("'/>")
            .Append("<input type='hidden' name='confirm' value='yes'/>")
            .Append("<button class='btn btn-p' type='submit'>Approve &amp; publish</button></form> ")
            .Append("<a class='settings-link' href='/AngelFin'>Cancel</a>")
            .Append("</div></div></div>");
        html.Append("</body></html>");
        return Content(html.ToString(), "text/html; charset=utf-8");
    }

    private static (string? Json, string? Error) TrySerialize(object outcome)
    {
        try
        {
            return (JsonSerializer.Serialize(outcome), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
