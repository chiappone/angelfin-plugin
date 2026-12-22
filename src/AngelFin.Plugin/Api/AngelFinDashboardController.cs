using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
using AngelFin.Plugin.Registry;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace AngelFin.Plugin.Api;

/// <summary>
/// PLG-025: plugin management dashboard, server-rendered HTML at
/// <c>GET /AngelFin</c>. Four sections from live plugin state:
/// (1) FILTERS — active filter documents with coverage per category (PLG-033
/// display half); (2) BINDINGS — pending unconfirmed matches with
/// accept/reject forms posting to the PLG-024 endpoints; (3) PREFERENCES —
/// per-user editor saving through the PLG-030 store; (4) ACTIVITY — recent
/// enforcement events from the in-memory ring buffer.
///
/// Server-rendered HTML with minimal JS; no keys/tokens are displayed.
/// Authorization follows the same convention as the plugin's other AngelFin
/// MVC surface (claims endpoint): served inside Jellyfin's authenticated
/// plugin API scope.
/// </summary>
[Route("AngelFin")]
public sealed class AngelFinDashboardController : ControllerBase
{
    private static readonly string[] Categories =
    {
        "language", "sexNudity", "violence", "substances", "misc"
    };

    private readonly CoverageStatusService _coverage = new();

    /// <summary>Rows per page for the Filters and Generation dashboard tables.</summary>
    private const int PageSize = 25;

    [HttpGet("")]
    [HttpGet("dashboard")]
    public IActionResult Index([FromQuery] int? filtersPage = null, [FromQuery] int? jobsPage = null,
        [FromQuery] string? filtersQ = null)
    {
        return Content(BuildHtml(filtersPage ?? 1, jobsPage ?? 1, filtersQ), "text/html; charset=utf-8");
    }

    /// <summary>
    /// PLG-111: dedicated "Generate Filters" page — the explicit movie picker
    /// (search + Generate + the generation job queue) as its own surface,
    /// linked from Jellyfin's main menu via the redirect config page
    /// AngelFinGeneratePage.html. Same chrome and stylesheet as the dashboard;
    /// only the Generation card is rendered.
    /// </summary>
    [HttpGet("generate")]
    public IActionResult Generate([FromQuery] int? jobsPage = null)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><head><meta charset='utf-8'><title>AngelFin — Generate Filters</title>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("<link rel='stylesheet' href='/AngelFin/styles.css'>")
            .Append("</head><body>");

        var documents = LoadDocuments();
        var filteringOn = (AngelFinRuntime.PreferencesStore?.ServerDefault.Mode ?? FilterMode.Enforce) == FilterMode.Enforce;
        html.Append("<div class='topbar'>")
            .Append("<span class='topbar-logo'><span class='logo-mark'></span>AngelFin</span>")
            .Append("<span class='topbar-sep'></span>")
            .Append("<span class='status-pill").Append(filteringOn ? " ok" : " warn")
            .Append("'><span class='dot'></span>").Append(filteringOn ? "filtering: on" : "filtering: off").Append("</span>")
            .Append("<span class='status-pill").Append(documents.Count > 0 ? " ok" : " warn")
            .Append("'>filters: ").Append(documents.Count).Append("</span>")
            .Append("<a class='settings-link' href='/AngelFin'>full dashboard</a>")
            .Append("<a class='settings-link' href='/web/configurationpage?name=AngelFinSettings'>settings</a>")
            .Append("</div>");

        html.Append("<div class='content'>");
        AppendGenerationSection(html, "/AngelFin/generate", filtersPage: 1, jobsPage: jobsPage ?? 1);
        html.Append("</div>")
            .Append("<footer class='foot'>AngelFin plugin — community-powered content filtering</footer>")
            .Append("</body></html>");
        return Content(html.ToString(), "text/html; charset=utf-8");
    }

    /// <summary>
    /// Settings-page Users section: Jellyfin user list as <c>[{id, name}]</c>.
    /// Empty when the user manager is unavailable (e.g. tests).
    /// </summary>
    [HttpGet("users")]
    public IActionResult GetUsers() => Ok(ListUsers());

    /// <summary>Settings-page Users section: effective preferences for one user.</summary>
    [HttpGet("prefs/{userId}")]
    public IActionResult GetUserPreferences(string userId)
    {
        var store = AngelFinRuntime.PreferencesStore;
        if (store is null || string.IsNullOrWhiteSpace(userId))
        {
            return BadRequest("preferences store unavailable or userId missing");
        }

        return Ok(new UserPreferencesDto(store.IsCustomized(userId), store.Get(userId)));
    }

    /// <summary>Settings-page Users section payload: effective prefs + customization flag.</summary>
    public sealed record UserPreferencesDto(bool Customized, FilterPreferences Preferences);

    /// <summary>Settings-page Users section user entry.</summary>
    public sealed record AngelFinUserDto(string Id, string Name);

    private IReadOnlyList<AngelFinUserDto> ListUsers()
    {
        try
        {
            var userManager = HttpContext?.RequestServices.GetService(typeof(IUserManager)) as IUserManager;
            if (userManager is null)
            {
                return Array.Empty<AngelFinUserDto>();
            }

            return userManager.GetUsers()
                .Select(u => new AngelFinUserDto(u.Id.ToString("D"), u.Username))
                .ToList();
        }
        catch
        {
            return Array.Empty<AngelFinUserDto>();
        }
    }

    /// <summary>
    /// PLG-025: the dashboard stylesheet (Moonbase design tokens), served as a
    /// static file from the plugin's embedded resources.
    /// </summary>
    [HttpGet("styles.css")]
    public IActionResult Styles()
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        using var stream = assembly.GetManifestResourceStream(
            "AngelFin.Plugin.Api.AngelFinDashboard.css");
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "text/css; charset=utf-8");
    }

    /// <summary>PLG-030/PLG-025: persist a user's preferences from the dashboard form.</summary>
    [HttpPost("prefs/save")]
    public IActionResult SavePreferences([FromForm] PreferencesForm form)
    {
        var store = AngelFinRuntime.PreferencesStore;
        if (store is null || form is null || string.IsNullOrWhiteSpace(form.UserId))
        {
            return BadRequest("preferences store unavailable or userId missing");
        }

        var prefs = store.Get(form.UserId);
        prefs.Mode = ParseMode(form.Mode);
        prefs.Categories["language"] = form.Language == "on";
        prefs.Categories["sexNudity"] = form.SexNudity == "on";
        prefs.Categories["violence"] = form.Violence == "on";
        prefs.Categories["substances"] = form.Substances == "on";
        prefs.Categories["misc"] = form.Misc == "on";
        if (int.TryParse(form.MinSeverity, out var severity))
        {
            prefs.MinSeverity = Math.Clamp(severity, 0, 5);
        }

        if (int.TryParse(form.UserSeekGraceMs, out var grace))
        {
            prefs.UserSeekGraceMs = grace;
        }

        // Settings-page Users section: per-category action overrides
        // (default → clear the override so the plan default applies).
        ApplyOverride(prefs.ActionOverrides, "language", form.OvrLanguage);
        ApplyOverride(prefs.ActionOverrides, "sexNudity", form.OvrSexNudity);
        ApplyOverride(prefs.ActionOverrides, "violence", form.OvrViolence);
        ApplyOverride(prefs.ActionOverrides, "substances", form.OvrSubstances);
        ApplyOverride(prefs.ActionOverrides, "misc", form.OvrMisc);

        store.Save(form.UserId, prefs);
        return Redirect("/AngelFin");
    }

    private static void ApplyOverride(Dictionary<string, string> overrides, string category, string? raw)
    {
        var value = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value == "default")
        {
            overrides.Remove(category);
        }
        else if (value is "mute" or "skip" or "none")
        {
            overrides[category] = value;
        }
    }

    public sealed class PreferencesForm
    {
        [FromForm(Name = "userId")]
        public string UserId { get; set; } = string.Empty;

        [FromForm(Name = "mode")]
        public string? Mode { get; set; }

        [FromForm(Name = "language")]
        public string? Language { get; set; }

        [FromForm(Name = "sexNudity")]
        public string? SexNudity { get; set; }

        [FromForm(Name = "violence")]
        public string? Violence { get; set; }

        [FromForm(Name = "substances")]
        public string? Substances { get; set; }

        [FromForm(Name = "misc")]
        public string? Misc { get; set; }

        [FromForm(Name = "minSeverity")]
        public string? MinSeverity { get; set; }

        [FromForm(Name = "userSeekGraceMs")]
        public string? UserSeekGraceMs { get; set; }

        [FromForm(Name = "ovr_language")]
        public string? OvrLanguage { get; set; }

        [FromForm(Name = "ovr_sexNudity")]
        public string? OvrSexNudity { get; set; }

        [FromForm(Name = "ovr_violence")]
        public string? OvrViolence { get; set; }

        [FromForm(Name = "ovr_substances")]
        public string? OvrSubstances { get; set; }

        [FromForm(Name = "ovr_misc")]
        public string? OvrMisc { get; set; }
    }

    private static FilterMode? ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "enforce" or "on" => FilterMode.Enforce,
        "notify" => FilterMode.Notify, // legacy value; behaved as report-only
        "report-only" or "reportonly" or "off" => FilterMode.ReportOnly,
        _ => null // "inherit" / unknown → server default
    };

    /// <summary>User ids from the Jellyfin server (empty when unavailable, e.g. tests).</summary>
    private string BuildHtml(int filtersPage, int jobsPage, string? filtersQ = null)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><head><meta charset='utf-8'><title>AngelFin</title>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("<link rel='stylesheet' href='/AngelFin/styles.css'>")
            .Append("</head><body>");

        // Topbar: logo + status pills (enforcement mode, filters loaded).
        var documents = LoadDocuments();
        var serverMode = AngelFinRuntime.PreferencesStore?.ServerDefault.Mode;
        var filteringOn = (serverMode ?? FilterMode.Enforce) == FilterMode.Enforce;
        var modeLabel = filteringOn ? "filtering: on" : "filtering: off";
        html.Append("<div class='topbar'>")
            .Append("<span class='topbar-logo'><span class='logo-mark'></span>AngelFin</span>")
            .Append("<span class='topbar-sep'></span>")
            .Append("<span class='status-pill").Append(filteringOn ? " ok" : " warn")
            .Append("'><span class='dot'></span>").Append(WebUtility.HtmlEncode(modeLabel)).Append("</span>")
            .Append("<span class='status-pill").Append(documents.Count > 0 ? " ok" : " warn")
            .Append("'>filters: ").Append(documents.Count).Append("</span>")
            .Append("<a class='settings-link' href='/web/configurationpage?name=AngelFinSettings'>settings</a>")
            .Append("</div>");

        html.Append("<div class='content'>");
        AppendFiltersSection(html, documents, filtersPage, jobsPage, filtersQ);
        AppendBrowseSection(html);
        AppendGenerationSection(html, "/AngelFin", filtersPage, jobsPage);
        AppendFilterDeleteScript(html);
        html.Append("</div>")
            .Append("<footer class='foot'>AngelFin plugin — community-powered content filtering</footer>")
            .Append("</body></html>");
        return html.ToString();
    }

    private void AppendFiltersSection(
        StringBuilder html,
        List<FilterDocument> documents,
        int filtersPage,
        int jobsPage,
        string? filtersQ = null)
    {
        // PLG-053: locally recorded Community publication identities (the
        // registry's response to a successful publish/revision POST).
        var publications = TryGetPublications();

        // Series filters wave 4: persisted series generation batches bridge
        // v3 series documents to their registry publication identity.
        var seriesBatches = ListSeriesBatches();

        // Deterministic order across requests: FilterLoader enumerates the filter
        // directory in filesystem order (stable only while the fingerprint cache
        // holds), so sort Ordinal by FilterId before slicing pages.
        var ordered = documents
            .OrderBy(d => d.FilterId ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        var totalAll = ordered.Count;
        var q = filtersQ?.Trim();
        var hasQuery = !string.IsNullOrWhiteSpace(q);
        var matched = hasQuery
            ? ordered.Where(d => FilterMatchesQuery(d, q!)).ToList()
            : ordered;
        var total = matched.Count;
        var (page, pages, skip, take) = Paginate(total, filtersPage);

        // Pre-flight library fit: evaluate every search-matched document once
        // against the local inventory snapshot (null-safe RequestServices —
        // controller unit tests resolve no inventory → Unknown, summary omitted).
        var inventoryService = HttpContext?.RequestServices?.GetService(typeof(LibraryInventoryService))
            as LibraryInventoryService;
        var inventory = inventoryService?.Current;
        var inventoryAvailable = inventory is not null && inventory.Items is { Count: > 0 };
        var fitResults = new Dictionary<FilterDocument, LibraryFitResult>();
        foreach (var fitDoc in matched)
        {
            fitResults[fitDoc] = LibraryFitEvaluator.Evaluate(fitDoc, inventory);
        }

        html.Append("<div class='card' id='filters'><div class='card-hd'>")
            .Append(FilterIconSvg())
            .Append("<h2>Filters</h2>")
            .Append("<span class='count'>").Append(total).Append("</span></div><div class='card-bd'>");

        if (inventoryService is not null && totalAll > 0)
        {
            html.Append(LibraryFitSummaryHtml(inventoryAvailable, fitResults.Values));
        }

        // Server-side search over the loaded filter documents. A plain GET
        // form: works natively on the standalone /AngelFin page; the settings
        // shell intercepts submits and Clear clicks in-shell (bindFilterSearch).
        html.Append("<form method='get' action='/AngelFin' class='af-filter-search' role='search'>")
            .Append("<input type='text' name='filtersQ' value='")
            .Append(WebUtility.HtmlEncode(q ?? string.Empty))
            .Append("' placeholder='Search loaded filters — title, filter ID, edition…' aria-label='Search loaded filters'/>")
            .Append("<button class='btn btn-s' type='submit'>Search</button>");
        if (hasQuery)
        {
            html.Append("<a class='btn btn-s af-filter-search-clear' href='/AngelFin?filtersPage=1#filters'>Clear</a>");
        }

        html.Append("</form>");

        if (totalAll == 0)
        {
            html.Append("<p class='muted'>No filter documents loaded.</p>");
        }
        else if (hasQuery && total == 0)
        {
            html.Append("<p class='muted af-filter-search-summary'>No loaded filters match \"")
                .Append(WebUtility.HtmlEncode(q!)).Append("\".</p>");
        }
        else
        {
            if (hasQuery)
            {
                html.Append("<p class='muted af-filter-search-summary'>")
                    .Append(total).Append(" of ").Append(totalAll).Append(" loaded filters match \"")
                    .Append(WebUtility.HtmlEncode(q!)).Append("\".</p>");
            }

            // Performance: load jobs and precompute each job's draft work key
            // ONCE per render (same UpdatedUtc ?? CreatedUtc desc ordering) —
            // no jobs.json / draft.json reads inside the per-filter loop.
            var jobsWithWorkKeys = new List<(GenerationJob Job, (string Title, int? Year)? WorkKey)>();
            foreach (var j in ListGenerationJobs())
            {
                jobsWithWorkKeys.Add((j, DraftWorkKey(j.DraftPath)));
            }

            // First-occurrence-wins FilterId → binding map (preserves the
            // per-row bindings.FirstOrDefault semantics).
            var bindingsById = new Dictionary<string, EditionBinding>(StringComparer.Ordinal);
            foreach (var b in LoadAllBindings())
            {
                if (b.FilterId is not null && !bindingsById.ContainsKey(b.FilterId))
                {
                    bindingsById[b.FilterId] = b;
                }
            }

            // Snapshot pending-binding revisions once per render instead of
            // re-snapshotting for every unmatched row.
            var pendingFilterIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in PendingBindingRegistry.Shared.Snapshot())
            {
                foreach (var revision in change.Revisions)
                {
                    if (revision.FilterId is not null)
                    {
                        pendingFilterIds.Add(revision.FilterId);
                    }
                }
            }

            // Slice first: only the rendered page's rows do per-row work
            // (binding lookup, pending check, coverage evaluation, publication
            // matching).
            html.Append("<table><tr><th>Filter</th><th>Revision</th><th>Work</th><th>Edition</th><th>Library fit</th><th>Match status</th><th>Bound edition</th><th>Coverage</th><th>Published</th><th>Actions</th></tr>");
            foreach (var doc in matched.Skip(skip).Take(take))
            {
                var filterId = doc.FilterId ?? string.Empty;
                var isSeriesDoc = doc.SchemaVersion == 3;
                bindingsById.TryGetValue(filterId, out var binding);
                var status = binding is null
                    ? pendingFilterIds.Contains(filterId)
                        ? "<span class='status-pill warn'>pending</span>"
                        : "<span class='status-pill'>unmatched</span>"
                    : binding.MatchOutcome == MatchOutcome.Confirmed
                        ? "<span class='status-pill ok'>confirmed</span>"
                        : "<span class='status-pill warn'>accepted, unconfirmed</span>";

                // Publication identity: the registry keys records by its OWN
                // chain id, which rarely equals the local filter id. Bridge
                // via the generation job (draft → local id + community id);
                // fall back to work title/year for legacy jobs whose
                // LocalFilterId was wiped by the pre-0.4.48 stale-update bug.
                // Title comparison is normalized (the subtitlecat pipeline has
                // produced draft titles with embedded quote characters).
                // Series (schema v3) documents bridge through their series
                // generation batch instead; no batch → movie behaviour.
                SeriesGenerationBatch? seriesBatch = isSeriesDoc
                    ? FindSeriesBatch(seriesBatches, doc)
                    : null;
                GenerationJob? job = null;
                if (!isSeriesDoc || seriesBatch is null)
                {
                    var workKey = (NormalizeTitle(doc.Work.Title), doc.Work.Year);
                    foreach (var (candidate, candidateKey) in jobsWithWorkKeys)
                    {
                        if (string.Equals(candidate.LocalFilterId, doc.FilterId, StringComparison.Ordinal) ||
                            candidateKey == workKey)
                        {
                            job = candidate;
                            break;
                        }
                    }
                }

                var communityId = seriesBatch is not null ? seriesBatch.CommunityFilterId : job?.CommunityFilterId;
                var ingestError = seriesBatch is not null ? seriesBatch.CommunityIngestError : job?.CommunityIngestError;
                var publication =
                    publications.FirstOrDefault(p => string.Equals(p.FilterId, communityId, StringComparison.Ordinal)) ??
                    publications.FirstOrDefault(p => string.Equals(p.FilterId, doc.FilterId, StringComparison.Ordinal));

                string workCell;
                string editionCell;
                string matchCell;
                string boundEditionCell;
                string coverageHtml;
                var libraryFit = fitResults.TryGetValue(doc, out var computedFit)
                    ? computedFit
                    : LibraryFitEvaluator.Evaluate(doc, inventory);
                var libraryFitCell = LibraryFitCell(libraryFit);
                if (isSeriesDoc)
                {
                    var episodeCount = doc.Episodes?.Count ?? 0;
                    workCell = WebUtility.HtmlEncode($"{doc.Work.Title ?? "?"} ({doc.Work.Year?.ToString() ?? "-"})")
                        + $" <span class='mono muted'>{episodeCount} episodes</span>";
                    editionCell = WebUtility.HtmlEncode("series");
                    matchCell = "<span class='muted'>per episode</span>";
                    boundEditionCell = "<span class='muted'>per episode</span>";
                    coverageHtml = SeriesCoverageHtml(doc.Episodes);
                }
                else
                {
                    var coverage = _coverage.Evaluate(doc, mode: "enforce");
                    coverageHtml = string.Join(" ", coverage.Categories.Select(c =>
                        $"<span class='cov'><span class='status-pill {(c.State == CoverageStatusService.CoverageState.Complete ? "ok" : c.State == CoverageStatusService.CoverageState.Partial ? "warn" : string.Empty)}'>{WebUtility.HtmlEncode(c.Category)}={c.State}</span></span>"));
                    workCell = WebUtility.HtmlEncode($"{doc.Work.Title ?? "?"} ({doc.Work.Year?.ToString() ?? "-"})");
                    editionCell = WebUtility.HtmlEncode(doc.Edition?.Name ?? "-");
                    matchCell = status;
                    boundEditionCell = WebUtility.HtmlEncode(
                        binding?.Edition?.Label ?? (binding is null ? "-" : $"runtime {binding.Edition?.ItemRuntimeMs?.ToString() ?? "?"} ms"));
                }

                html.Append("<tr>")
                    .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(doc.FilterId)).Append("</td>")
                    .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(doc.RevisionId ?? "-")).Append("</td>")
                    .Append("<td>").Append(workCell).Append("</td>")
                    .Append("<td>").Append(editionCell).Append("</td>")
                    .Append("<td>").Append(libraryFitCell).Append("</td>")
                    .Append("<td>").Append(matchCell).Append("</td>")
                    .Append("<td>").Append(boundEditionCell).Append("</td>")
                    .Append("<td>").Append(coverageHtml).Append("</td>")
                    .Append("<td>").Append(PublicationCell(publication, communityId, ingestError)).Append("</td>")
                    .Append(FilterDeleteCell(doc))
                    .Append("</tr>");
            }

            html.Append("</table>");
            var queryParam = hasQuery ? $"filtersQ={Uri.EscapeDataString(q!)}&" : string.Empty;
            AppendPager(
                html,
                pager: "filters",
                noun: "filters",
                page: page,
                pages: pages,
                total: total,
                prevHref: page > 1
                    ? $"/AngelFin?{queryParam}filtersPage={page - 1}&jobsPage={jobsPage}#filters"
                    : null,
                nextHref: page < pages
                    ? $"/AngelFin?{queryParam}filtersPage={page + 1}&jobsPage={jobsPage}#filters"
                    : null);
        }

        html.Append("</div></div>");
    }

    /// <summary>
    /// Compact pre-flight library-fit summary rendered above the Filters search
    /// box. Counts cover all search-filtered documents (not just the current
    /// page); Unknown/NoWorkId rows are skipped from the three counters.
    /// </summary>
    private static string LibraryFitSummaryHtml(bool inventoryAvailable, IEnumerable<LibraryFitResult> fits)
    {
        if (!inventoryAvailable)
        {
            return "<p class='muted af-library-fit-summary'>Library fit: library inventory not scanned yet</p>";
        }

        var list = fits as IReadOnlyCollection<LibraryFitResult> ?? fits.ToList();
        var fitCount = list.Count(f => f.State == LibraryFitState.Fits);
        var mismatchCount = list.Count(f => f.State == LibraryFitState.RuntimeMismatch);
        var noFileCount = list.Count(f => f.State == LibraryFitState.NoLibraryFile);
        return "<p class='muted af-library-fit-summary'>Library fit: "
            + $"{fitCount} fit · {mismatchCount} won't match · {noFileCount} no library file</p>";
    }

    /// <summary>Per-row Library fit cell (state pill + optional muted detail).</summary>
    private static string LibraryFitCell(LibraryFitResult fit) => fit.State switch
    {
        LibraryFitState.Fits => fit.IsSeries
            ? $"<span class='status-pill ok'>fits {fit.FittingEpisodes} of {fit.TotalEpisodes} episodes</span>"
            : $"<span class='status-pill ok'>fits</span> <span class='muted'>{WebUtility.HtmlEncode(fit.Detail)}</span>",
        LibraryFitState.RuntimeMismatch => fit.IsSeries
            ? $"<span class='status-pill warn'>fits {fit.FittingEpisodes} of {fit.TotalEpisodes} episodes</span>"
                + (string.IsNullOrEmpty(fit.MismatchSummary)
                    ? string.Empty
                    : $" <span class='muted'>{WebUtility.HtmlEncode(fit.MismatchSummary)}</span>")
            : $"<span class='status-pill warn'>won't match</span> <span class='muted'>{WebUtility.HtmlEncode(fit.Detail)}</span>",
        LibraryFitState.NoLibraryFile => "<span class='status-pill'>no library file</span>",
        LibraryFitState.NoWorkId => "<span class='status-pill'>no TMDB id</span>",
        _ => "<span class='muted'>-</span>"
    };

    /// <summary>
    /// Case-insensitive substring match for the Filters tab search box:
    /// matches the filter id, revision id, work title, year, the combined
    /// "Title (Year)" label, edition name, and — for schema-v3 series
    /// documents — every episode block's episode title.
    /// </summary>
    private static bool FilterMatchesQuery(FilterDocument doc, string q)
    {
        var comparison = StringComparison.OrdinalIgnoreCase;

        bool Contains(string? candidate) =>
            !string.IsNullOrEmpty(candidate) && candidate.IndexOf(q, comparison) >= 0;

        if (Contains(doc.FilterId) || Contains(doc.RevisionId) || Contains(doc.Work?.Title))
        {
            return true;
        }

        if (doc.Work?.Year is int year)
        {
            if (Contains(year.ToString()) || Contains($"{doc.Work.Title} ({year})"))
            {
                return true;
            }
        }

        if (Contains(doc.Edition?.Name))
        {
            return true;
        }

        if (doc.SchemaVersion == 3 && doc.Episodes is not null)
        {
            foreach (var episode in doc.Episodes)
            {
                if (Contains(episode.EpisodeTitle))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Clamps a requested page to the valid 1..pages range (values below 1 →
    /// page 1, values beyond the last page → last page; empty list → page 1
    /// with no rows).
    /// </summary>
    private static (int Page, int Pages, int Skip, int Take) Paginate(int total, int requested)
    {
        if (total <= 0)
        {
            return (1, 1, 0, 0);
        }

        var pages = (total + PageSize - 1) / PageSize;
        var page = Math.Clamp(requested < 1 ? 1 : requested, 1, pages);
        var skip = (page - 1) * PageSize;
        return (page, pages, skip, Math.Min(PageSize, total - skip));
    }

    /// <summary>
    /// Server-rendered pager under a dashboard table: plain links so the
    /// standalone pages work with no JavaScript (the settings module
    /// intercepts clicks in-shell).
    /// </summary>
    private static void AppendPager(
        StringBuilder html,
        string pager,
        string noun,
        int page,
        int pages,
        int total,
        string? prevHref,
        string? nextHref)
    {
        var first = ((page - 1) * PageSize) + 1;
        var last = Math.Min(page * PageSize, total);
        html.Append("<div class='pager' data-pager='").Append(pager)
            .Append("' data-page='").Append(page)
            .Append("' data-pages='").Append(pages).Append("'>")
            .Append("<span class='pager-info'>Showing ").Append(first).Append('\u2013').Append(last)
            .Append(" of ").Append(total).Append(' ').Append(noun).Append("</span>");
        if (prevHref is not null)
        {
            html.Append("<a class='btn btn-s pager-prev' href='")
                .Append(WebUtility.HtmlEncode(prevHref)).Append("'>Prev</a>");
        }

        html.Append("<span class='pager-page'>Page ").Append(page)
            .Append(" of ").Append(pages).Append("</span>");
        if (nextHref is not null)
        {
            html.Append("<a class='btn btn-s pager-next' href='")
                .Append(WebUtility.HtmlEncode(nextHref)).Append("'>Next</a>");
        }

        html.Append("</div>");
    }

    /// <summary>
    /// Delete action cell for a Filters table row: a confirm-protected form
    /// posting filterId to POST /AngelFin/filters/delete. The confirmation
    /// copy states that the Community publication (if any) is not deleted.
    /// </summary>
    private static string FilterDeleteCell(FilterDocument doc)
    {
        var title = string.IsNullOrWhiteSpace(doc.Work?.Title) ? "?" : doc.Work!.Title!;
        var year = doc.Work?.Year is int y ? $" ({y})" : string.Empty;
        var confirm = $"Delete the local filter for \"{title}{year}\" from this Jellyfin server? New playback sessions will stop using it. The Community publication (if any) is not deleted.";
        var encodedConfirm = WebUtility.HtmlEncode(confirm);
        var encodedId = WebUtility.HtmlEncode(doc.FilterId ?? string.Empty);
        return $"<td><form method='post' action='/AngelFin/filters/delete' class='af-filter-delete' data-confirm='{encodedConfirm}'>"
            + $"<input type='hidden' name='filterId' value='{encodedId}'/>"
            + $"<button type='submit' class='btn btn-s btn-danger' data-filter-delete='{encodedId}'>Delete</button>"
            + "</form></td>";
    }

    /// <summary>
    /// Standalone /AngelFin page inline script: confirmation handling for
    /// confirm-protected forms (form[data-confirm]) — ask window.confirm,
    /// POST via fetch with Accept: application/json, reload on success and
    /// alert on failure. Inline scripts never run in the Jellyfin settings
    /// shell (fetchDoc strips them); the settings module's bindForms hook
    /// covers that path.
    /// </summary>
    private static void AppendFilterDeleteScript(StringBuilder html)
    {
        html.Append(@"<script>
(function () {
  // Confirm-protected forms (form[data-confirm]): ask before posting and
  // reload this standalone page on success.
  document.addEventListener('submit', function (ev) {
    var form = ev.target;
    if (!form || form.tagName !== 'FORM') { return; }
    var msg = form.getAttribute('data-confirm');
    if (!msg) { return; }
    ev.preventDefault();
    if (!window.confirm(msg)) { return; }
    window.fetch(form.action, {
      method: 'POST',
      body: new FormData(form),
      headers: { 'Accept': 'application/json' }
    }).then(function (res) {
      if (res.ok) {
        window.location.reload();
        return;
      }
      return res.text().then(function (text) {
        window.alert('Delete failed: ' + (text || ('HTTP ' + res.status)));
      });
    }).catch(function (err) {
      window.alert('Delete failed: ' + (err && err.message ? err.message : err));
    });
  });
})();
</script>");
    }

    /// <summary>
    /// PLG-053: the "Published" cell of the Filters table — the registry's
    /// publication identity (revision id + ETag) with a plain "published"
    /// pill when known, the registry chain id recorded on the generation job
    /// (legacy rows without a publication-store record), a "publish failed"
    /// pill when the job recorded an ingest error, or a muted "not published".
    /// Review state (PENDING_REVIEW/APPROVED) is intentionally NOT shown —
    /// the community site owns review status (user decision 2026-12-14).
    /// </summary>
    private static string PublicationCell(CommunityPublication? publication, string? communityId, string? publishError)
    {
        if (publication is not null)
        {
            var revision = $"<span class='mono'>{WebUtility.HtmlEncode(publication.RevisionId ?? "-")}</span>";
            var etag = string.IsNullOrEmpty(publication.ETag)
                ? string.Empty
                : $" <span class='muted mono'>{WebUtility.HtmlEncode(publication.ETag)}</span>";
            return $"{revision} <span class='status-pill ok'>published</span>{etag}";
        }

        if (!string.IsNullOrWhiteSpace(publishError))
        {
            return $"<span class='status-pill err' title='{WebUtility.HtmlEncode(publishError)}'><span class='dot'></span>publish failed</span>";
        }

        if (!string.IsNullOrWhiteSpace(communityId))
        {
            // Registry chain id known (job record) but no store entry — still
            // disclose it rather than claiming "not published".
            return $"<span class='mono'>{WebUtility.HtmlEncode(communityId)}</span> <span class='status-pill ok'>published</span>";
        }

        return "<span class='muted'>not published</span>";
    }

    /// <summary>PLG-053: persisted publication identities (empty when unavailable/corrupt).</summary>
    private static List<CommunityPublication> TryGetPublications()
    {
        try
        {
            return AngelFinRuntime.CommunityPublicationStore?.All().ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Persisted generation jobs (empty when generation is unavailable/corrupt).</summary>
    private static List<GenerationJob> ListGenerationJobs()
    {
        var generationDirectory = AngelFinRuntime.GenerationDirectory;
        if (string.IsNullOrWhiteSpace(generationDirectory) || !Directory.Exists(generationDirectory))
        {
            return [];
        }

        try
        {
            var queue = new GenerationJobQueue(
                generationDirectory,
                new GenerationConfigStore(generationDirectory, _ => { }),
                warn: _ => { });
            return queue.Jobs
                .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Maps a generation job to its work via the draft document's
    /// title/year (jobs written before the LocalFilterId field existed — or
    /// whose LocalFilterId was wiped by the pre-0.4.48 stale-update bug —
    /// have it null). Titles are normalized (letter/digits only, lowercase)
    /// because subtitlecat-derived drafts can carry embedded quote characters
    /// in the title. Null = draft unreadable/unmatched.
    /// </summary>
    private static (string Title, int? Year)? DraftWorkKey(string? draftPath)
    {
        if (string.IsNullOrWhiteSpace(draftPath) || !System.IO.File.Exists(draftPath))
        {
            return null;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(draftPath));
            var root = doc.RootElement;
            var title = root.TryGetProperty("work", out var work) && work.TryGetProperty("title", out var t)
                ? t.GetString()
                : null;
            int? year = root.TryGetProperty("work", out var w2) && w2.TryGetProperty("year", out var y) && y.ValueKind == System.Text.Json.JsonValueKind.Number
                ? y.GetInt32()
                : null;
            var normalized = NormalizeTitle(title);
            return normalized.Length == 0 ? null : (normalized, year);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Lowercase letters+digits only — robust to punctuation/quote noise in titles.</summary>
    private static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        return new string(title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    /// <summary>
    /// Series filters wave 4: persisted series generation batches (empty when
    /// generation is unavailable/corrupt — never throws). Mirrors how
    /// <see cref="ListGenerationJobs"/> resolves the generation directory.
    /// </summary>
    private static List<SeriesGenerationBatch> ListSeriesBatches()
    {
        var generationDirectory = AngelFinRuntime.GenerationDirectory;
        if (string.IsNullOrWhiteSpace(generationDirectory) || !Directory.Exists(generationDirectory))
        {
            return [];
        }

        try
        {
            return new SeriesGenerationBatchStore(generationDirectory).Batches.ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Series filters wave 4: bridges a schema-v3 series document to its
    /// series generation batch — primary match on LocalFilterId == doc
    /// FilterId, fallback on normalized (SeriesTitle, SeriesYear). Latest
    /// batch wins when several match.
    /// </summary>
    private static SeriesGenerationBatch? FindSeriesBatch(
        IReadOnlyList<SeriesGenerationBatch> batches,
        FilterDocument doc)
    {
        if (batches.Count == 0)
        {
            return null;
        }

        var byFilter = batches
            .Where(b => !string.IsNullOrEmpty(b.LocalFilterId) &&
                string.Equals(b.LocalFilterId, doc.FilterId, StringComparison.Ordinal))
            .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
            .FirstOrDefault();
        if (byFilter is not null)
        {
            return byFilter;
        }

        var titleKey = NormalizeTitle(doc.Work.Title);
        if (titleKey.Length == 0)
        {
            return null;
        }

        return batches
            .Where(b => string.Equals(NormalizeTitle(b.SeriesTitle), titleKey, StringComparison.Ordinal) &&
                b.SeriesYear == doc.Work.Year)
            .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// Series filters wave 4: aggregate episode coverage per category —
    /// Complete only when there is at least one episode and every episode's
    /// state is Complete; Partial when any episode is Complete or Partial
    /// (but not all Complete); else NotAnalyzed.
    /// </summary>
    private static CoverageStatusService.CoverageState AggregateCoverageState(
        IReadOnlyList<FilterEpisode>? episodes,
        string category)
    {
        if (episodes is null || episodes.Count == 0)
        {
            return CoverageStatusService.CoverageState.NotAnalyzed;
        }

        var complete = 0;
        var partial = 0;
        foreach (var episode in episodes)
        {
            var state = EpisodeCategoryState(episode.Coverage, category);
            if (state == CoverageStatusService.CoverageState.Complete)
            {
                complete++;
            }
            else if (state == CoverageStatusService.CoverageState.Partial)
            {
                partial++;
            }
        }

        if (complete == episodes.Count)
        {
            return CoverageStatusService.CoverageState.Complete;
        }

        return complete > 0 || partial > 0
            ? CoverageStatusService.CoverageState.Partial
            : CoverageStatusService.CoverageState.NotAnalyzed;
    }

    /// <summary>Parses one episode block's coverage state for a category.</summary>
    private static CoverageStatusService.CoverageState EpisodeCategoryState(
        CoverageInfo? coverage,
        string category)
    {
        var raw = category switch
        {
            "language" => coverage?.Language,
            "sexNudity" => coverage?.SexNudity,
            "violence" => coverage?.Violence,
            "substances" => coverage?.Substances,
            "misc" => coverage?.Misc,
            _ => null
        };

        return (raw?.Trim().ToLowerInvariant()) switch
        {
            "complete" or "full" => CoverageStatusService.CoverageState.Complete,
            "partial" => CoverageStatusService.CoverageState.Partial,
            _ => CoverageStatusService.CoverageState.NotAnalyzed
        };
    }

    /// <summary>Coverage cell markup for a v3 series document (same pills as movie rows).</summary>
    private static string SeriesCoverageHtml(IReadOnlyList<FilterEpisode>? episodes)
    {
        return string.Join(" ", Categories.Select(category =>
        {
            var state = AggregateCoverageState(episodes, category);
            var pillClass = state == CoverageStatusService.CoverageState.Complete ? "ok"
                : state == CoverageStatusService.CoverageState.Partial ? "warn"
                : string.Empty;
            return $"<span class='cov'><span class='status-pill {pillClass}'>{WebUtility.HtmlEncode(category)}={state}</span></span>";
        }));
    }

    /// <summary>
    /// Series filters wave 4: "Series batches" table rendered above the jobs
    /// table in the Generation card only when at least one batch exists.
    /// Latest 25 by UpdatedUtc ?? CreatedUtc descending.
    /// </summary>
    private static void AppendSeriesBatchesTable(StringBuilder html, List<SeriesGenerationBatch> batches)
    {
        if (batches.Count == 0)
        {
            return;
        }

        var ordered = batches
            .OrderByDescending(b => b.UpdatedUtc ?? b.CreatedUtc)
            .ToList();
        var total = ordered.Count;
        var shown = ordered.Take(PageSize).ToList();

        html.Append("<h3>Series batches</h3>");
        if (total > PageSize)
        {
            html.Append($"<p class='muted'>showing the latest {PageSize} of {total}</p>");
        }

        html.Append("<table><tr><th>Batch</th><th>Series</th><th>Episodes</th><th>Status</th><th>Deployed</th><th>Community</th><th>Updated (UTC)</th></tr>");
        foreach (var batch in shown)
        {
            var batchId = batch.BatchId ?? string.Empty;
            var batchCell = batchId.Length > 12 ? batchId[..12] + "…" : batchId;
            var episodeCount = batch.Episodes?.Count ?? 0;

            var (statusClass, statusLabel) = batch.Status switch
            {
                SeriesBatchStatus.Queued => ("warn", "queued"),
                SeriesBatchStatus.Running => ("ok", "running"),
                SeriesBatchStatus.Completed => ("ok", "completed"),
                SeriesBatchStatus.Partial => ("warn", "partial"),
                SeriesBatchStatus.Failed => ("err", "failed"),
                _ => ("warn", batch.Status.ToString())
            };
            var statusCell = $"<span class='status-pill {statusClass}'><span class='dot'></span>{statusLabel}</span>";
            if (batch.AssemblyError is not null)
            {
                statusCell += $" <span class='status-pill err' title='{WebUtility.HtmlEncode(batch.AssemblyError)}'>assembly failed</span>";
            }

            string deployedCell;
            if (!string.IsNullOrEmpty(batch.LocalFilterId))
            {
                deployedCell = $"<span class='status-pill ok'>deployed</span> <span class='mono'>{WebUtility.HtmlEncode(batch.LocalFilterId)}</span>";
            }
            else if (batch.LocalDeployError is not null)
            {
                deployedCell = $"<span class='status-pill warn' title='{WebUtility.HtmlEncode(batch.LocalDeployError)}'>deploy failed</span>";
            }
            else
            {
                deployedCell = "<span class='muted'>not deployed</span>";
            }

            string communityCell;
            if (batch.CommunityIngestError is not null)
            {
                communityCell = $"<span class='status-pill err' title='{WebUtility.HtmlEncode(batch.CommunityIngestError)}'><span class='dot'></span>publish failed</span>";
            }
            else if (!string.IsNullOrEmpty(batch.CommunityFilterId))
            {
                var communityId = batch.CommunityRevisionId ?? batch.CommunityFilterId;
                var communityIdCell = communityId.Length > 14 ? communityId[..14] + "…" : communityId;
                communityCell = $"<span class='status-pill ok'><span class='dot'></span>published</span> <span class='mono'>{WebUtility.HtmlEncode(communityIdCell)}</span>";
            }
            else
            {
                communityCell = "<span class='muted'>not published</span>";
            }

            html.Append("<tr><td class='mono'>").Append(WebUtility.HtmlEncode(batchCell))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(batch.SeriesTitle ?? string.Empty))
                .Append("</td><td>").Append(episodeCount)
                .Append(episodeCount == 1 ? " episode" : " episodes")
                .Append("</td><td>").Append(statusCell)
                .Append("</td><td>").Append(deployedCell)
                .Append("</td><td>").Append(communityCell)
                .Append("</td><td class='mono'>").Append((batch.UpdatedUtc ?? batch.CreatedUtc).ToString("yyyy-MM-dd HH:mm:ss"))
                .Append("</td></tr>");
        }

        html.Append("</table>");
    }

    /// <summary>
    /// PLG-100: Generation section — persisted generation job queue with
    /// per-stage progress. Read-only view over jobs.json (the queue file the
    /// PLG-106 runner checkpoints); stage detail comes from the job's stage
    /// list and the running job's latest outcome detail.
    /// </summary>
    private void AppendGenerationSection(StringBuilder html, string basePath, int filtersPage, int jobsPage)
    {
        html.Append("<div class='card' id='generation'><div class='card-hd'>")
            .Append(GenerationIconSvg())
            .Append("<h2>Generation</h2>");

        var generationDir = AngelFinRuntime.GenerationDirectory;
        if (string.IsNullOrWhiteSpace(generationDir) || !Directory.Exists(generationDir))
        {
            html.Append("</div><div class='card-bd'><p class='muted'>Generation not configured.</p></div></div>");
            return;
        }

        var queue = new GenerationJobQueue(
            generationDir,
            new GenerationConfigStore(generationDir, _ => { }),
            warn: _ => { });
        var jobs = queue.Jobs;

        // Resolve each job's item title from the library so the queue shows
        // the movie/show name (falling back to the raw id when the item has
        // since been removed from the library).
        var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
        string ItemTitle(string itemId)
        {
            if (libraryManager is not null
                && Guid.TryParseExact(itemId, "N", out var guid))
            {
                var name = libraryManager.GetItemById(guid)?.Name;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            return itemId;
        }

        html.Append("<span class='count'>").Append(jobs.Count).Append("</span></div><div class='card-bd'>");

        // PLG-111: explicit movie picker — the only way jobs are queued
        // (playback never enqueues; the auto-queue was removed by design).
        AppendGenerationPicker(html);

        // Series filters wave 4: series batches table above the jobs table,
        // rendered only when at least one batch exists.
        AppendSeriesBatchesTable(html, ListSeriesBatches());

        if (jobs.Count == 0)
        {
            html.Append("<p class='muted'>No generation jobs yet. Search for a movie or series above and press Generate to queue a filter.</p></div></div>");
            return;
        }

        // Order and slice BEFORE per-job work: only the rendered page's jobs
        // call ItemTitle(...).
        var orderedJobs = jobs
            .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
            .ToList();
        var (page, pages, skip, take) = Paginate(orderedJobs.Count, jobsPage);

        html.Append("<table><tr><th>Job</th><th>Title</th><th>Item</th><th>Status</th><th>Stages</th><th>Community</th><th>Updated (UTC)</th></tr>");
        foreach (var job in orderedJobs.Skip(skip).Take(take))
        {
            var completed = job.Stages.Count(s => s.Status == GenerationStageStatus.Completed);
            var current = job.Stages.FirstOrDefault(s => s.Status == GenerationStageStatus.Pending);
            // Stage rows are created by the runner when the job starts; a
            // queued job that has never run carries none yet.
            var stageCell = job.Stages.Count == 0
                ? "not started"
                : current is not null
                    ? $"{completed}/{job.Stages.Count} — {WebUtility.HtmlEncode(current.Detail ?? current.StageId)}"
                    : $"{completed}/{job.Stages.Count}";

            var (pillClass, pillLabel) = job.Status switch
            {
                GenerationJobStatus.Completed => ("ok", "completed"),
                GenerationJobStatus.Running => ("ok", "running"),
                GenerationJobStatus.Queued => ("warn", "queued"),
                GenerationJobStatus.Cancelled => ("err", "cancelled"),
                GenerationJobStatus.Failed => ("err", "failed"),
                _ => ("warn", job.Status.ToString())
            };

            // Community auto-publish outcome recorded by the runner. The pill
            // is binary (published / publish failed) — review state lives on
            // the community site (user decision 2026-12-14). Legacy jobs
            // persisted before the flow change still carry only the old
            // CommunityDraftId — shown as "ingested" for those rows.
            string communityCell;
            if (job.CommunityIngestError is not null)
            {
                communityCell = $"<span class='status-pill err' title='{WebUtility.HtmlEncode(job.CommunityIngestError)}'><span class='dot'></span>publish failed</span>";
            }
            else if (job.CommunityFilterId is not null)
            {
                var communityId = job.CommunityRevisionId ?? job.CommunityFilterId;
                var communityIdCell = communityId.Length > 14 ? communityId[..14] + "…" : communityId;
                communityCell = $"<span class='status-pill ok'><span class='dot'></span>published</span> <span class='mono'>{WebUtility.HtmlEncode(communityIdCell)}</span>";
            }
            else if (job.CommunityDraftId is not null)
            {
                var draftIdCell = job.CommunityDraftId.Length > 14 ? job.CommunityDraftId[..14] + "…" : job.CommunityDraftId;
                communityCell = $"<span class='status-pill ok'><span class='dot'></span>ingested</span> <span class='mono'>{WebUtility.HtmlEncode(draftIdCell)}</span>";
            }
            else
            {
                communityCell = "<span class='muted'>not published</span>";
            }

            // Local auto-deploy: the filterId of the filter document written
            // into the filter data directory on completion (small mono line
            // under the title), plus a warn pill when the deploy failed.
            var titleCell = WebUtility.HtmlEncode(ItemTitle(job.ItemId));
            if (!string.IsNullOrEmpty(job.LocalFilterId))
            {
                titleCell += $"<br><span class='mono muted'>{WebUtility.HtmlEncode(job.LocalFilterId)}</span>";
            }

            var statusCell = $"<span class='status-pill {pillClass}'><span class='dot'></span>{pillLabel}</span>";
            if (!string.IsNullOrEmpty(job.LocalDeployError))
            {
                statusCell += $" <span class='status-pill warn' title='{WebUtility.HtmlEncode(job.LocalDeployError)}'><span class='dot'></span>deploy failed</span>";
            }

            html.Append("<tr><td class='mono'>").Append(WebUtility.HtmlEncode(job.JobId.Length > 12 ? job.JobId[..12] + "…" : job.JobId))
                .Append("</td><td class='title'>").Append(titleCell)
                .Append("</td><td class='mono'>").Append(WebUtility.HtmlEncode(job.ItemId))
                .Append("</td><td>").Append(statusCell)
                .Append("</td><td class='mono'>").Append(stageCell)
                .Append("</td><td>").Append(communityCell)
                .Append("</td><td class='mono'>").Append((job.UpdatedUtc ?? job.CreatedUtc).ToString("yyyy-MM-dd HH:mm:ss"))
                .Append("</td></tr>");
        }

        html.Append("</table>");
        var pagerBase = string.Equals(basePath, "/AngelFin/generate", StringComparison.Ordinal)
            ? $"{basePath}?jobsPage="
            : $"{basePath}?filtersPage={filtersPage}&jobsPage=";
        AppendPager(
            html,
            pager: "jobs",
            noun: "jobs",
            page: page,
            pages: pages,
            total: orderedJobs.Count,
            prevHref: page > 1 ? $"{pagerBase}{page - 1}#generation" : null,
            nextHref: page < pages ? $"{pagerBase}{page + 1}#generation" : null);
        AppendCommunityNotes(html);
        html.Append("</div></div>");
    }

    /// <summary>
    /// PLG-111: movie picker inside the Generation card — title search box
    /// plus a results table (title, year, filter badge, latest job pill,
    /// Generate button per row). The Generate button POSTs JSON to
    /// <c>/AngelFin/generation-jobs</c>; success reloads the page so the queue
    /// table below picks the job up. Errors show inline. Inline script is
    /// fine here: the /AngelFin dashboard is a standalone full document, not
    /// a Jellyfin config-page fragment.
    /// </summary>
    private static void AppendGenerationPicker(StringBuilder html)
    {
        html.Append("<h3>Generate a filter for a movie or series</h3>")
            .Append("<div class='gen-search'>")
            .Append("<input type='text' id='gen-search-input' placeholder='search movies & series by title…' aria-label='title search'/>")
            .Append("<button class='btn btn-s' id='gen-search-btn' type='button'>Search</button>")
            .Append("</div>")
            .Append("<div id='gen-search-status' class='muted' role='status'></div>")
            .Append("<div id='gen-search-results'></div>")
            .Append(@"<script>
(function () {
  var input = document.getElementById('gen-search-input');
  var btn = document.getElementById('gen-search-btn');
  var statusEl = document.getElementById('gen-search-status');
  var results = document.getElementById('gen-search-results');
  if (!input || !btn || !statusEl || !results) { return; }

  function esc(s) {
    var d = document.createElement('div');
    d.textContent = s === null || s === undefined ? '' : String(s);
    return d.innerHTML;
  }

  function pill(label, cls) {
    return ""<span class='status-pill "" + cls + ""'><span class='dot'></span>"" + esc(label) + ""</span>"";
  }

  function jobCell(job) {
    if (!job) { return ""<span class='muted'>no job</span>""; }
    var cls = { completed: 'ok', running: 'ok', queued: 'warn', cancelled: 'err', failed: 'err' }[job.status] || 'warn';
    return pill(job.status, cls);
  }

  function pad2(n) {
    n = Number(n);
    return (n < 10 ? '0' : '') + n;
  }

  function seriesBatchCell(batch) {
    if (!batch) { return ""<span class='muted'>no job</span>""; }
    var st = String(batch.status || '').toLowerCase();
    var cls = { completed: 'ok', running: 'ok', queued: 'warn', partial: 'warn', failed: 'err', cancelled: 'err' }[st] || 'warn';
    return pill(st, cls);
  }

  function submitSeries(seriesId, regenerate, panel) {
    var seasons = [];
    Array.prototype.forEach.call(panel.querySelectorAll('.gen-season-cb'), function (cb) {
      if (cb.checked) { seasons.push(parseInt(cb.value, 10)); }
    });
    if (!seasons.length) {
      statusEl.textContent = 'select at least one season';
      return;
    }
    statusEl.textContent = 'Queueing generation…';
    var payload = { seriesItemId: seriesId, seasons: seasons };
    if (regenerate) { payload.regenerate = true; }
    fetch('/AngelFin/generation-jobs', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    })
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok || !res.body || res.body.error) {
          statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
          return;
        }
        if (res.body.created) {
          statusEl.textContent = 'Series generation queued — refreshing…';
          setTimeout(function () { window.location.reload(); }, 800);
        } else {
          statusEl.textContent = 'Already queued/running — duplicate request, nothing new queued.';
        }
      })
      .catch(function () { statusEl.textContent = 'Queueing failed.'; });
  }

  function openSeasonPanel(buttonEl, seriesId, regenerate) {
    var row = buttonEl && buttonEl.closest ? buttonEl.closest('tr') : null;
    Array.prototype.forEach.call(results.querySelectorAll('.gen-series-panel'), function (el) { el.remove(); });
    statusEl.textContent = 'Loading episodes…';
    fetch('/AngelFin/generation-episodes?seriesItemId=' + encodeURIComponent(seriesId))
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok || !res.body || res.body.ok === false || res.body.error) {
          statusEl.textContent = (res.body && res.body.error) || 'Failed to load episodes.';
          return;
        }
        statusEl.textContent = '';
        var episodes = res.body.episodes || [];
        var seasons = [];
        episodes.forEach(function (ep) {
          if (seasons.indexOf(ep.seasonNumber) === -1) { seasons.push(ep.seasonNumber); }
        });
        seasons.sort(function (a, b) { return a - b; });
        var html = """";
        seasons.forEach(function (season) {
          var label = season === 0 ? 'Season 0 (Specials)' : 'Season ' + season;
          var checked = season === 0 ? '' : ' checked';
          html += ""<div class='gen-season'><label><input type='checkbox' class='gen-season-cb' value='"" + esc(season) + ""'"" + checked + ""/> "" + esc(label) + ""</label>"";
          episodes.forEach(function (ep) {
            if (ep.seasonNumber !== season) { return; }
            html += ""<div class='gen-ep'><span class='mono'>S"" + pad2(ep.seasonNumber) + ""E"" + pad2(ep.episodeNumber) + ""</span> "" + esc(ep.title) + ""</div>"";
          });
          html += ""</div>"";
        });
        html += ""<div class='gen-series-actions'><button class='btn btn-p gen-series-confirm' type='button'>"" + (regenerate ? 'Regenerate selected' : 'Generate selected') + ""</button> <a class='gen-series-cancel' href='#'>Cancel</a></div>"";
        var panel = document.createElement('tr');
        panel.className = 'gen-series-panel';
        panel.innerHTML = ""<td colspan='6'>"" + html + ""</td>"";
        if (row && row.parentNode) { row.parentNode.insertBefore(panel, row.nextSibling); }
        var cancel = panel.querySelector('.gen-series-cancel');
        if (cancel) {
          cancel.addEventListener('click', function (e) {
            e.preventDefault();
            panel.remove();
            statusEl.textContent = '';
          });
        }
        var confirm = panel.querySelector('.gen-series-confirm');
        if (confirm) {
          confirm.addEventListener('click', function () { submitSeries(seriesId, regenerate, panel); });
        }
      })
      .catch(function () { statusEl.textContent = 'Failed to load episodes.'; });
  }

  function render(items) {
    if (!items.length) {
      results.innerHTML = ""<p class='muted'>No movies or series matched.</p>"";
      return;
    }
    var html = ""<table><tr><th>Title</th><th>Year</th><th>Type</th><th>Filter</th><th>Latest job</th><th></th></tr>"";
    items.forEach(function (it) {
      var isSeries = String(it.kind || 'movie').toLowerCase() === 'series';
      var actions;
      var latestCell;
      var typeCell;
      if (isSeries) {
        actions = ""<button class='btn btn-p gen-series-generate' type='button' data-series-id='"" + esc(it.itemId) + ""'>Generate series</button>"";
        var sbStatus = it.seriesBatch ? String(it.seriesBatch.status || '').toLowerCase() : '';
        if (it.hasFilter || sbStatus === 'completed' || sbStatus === 'partial') {
          actions += "" <button class='btn gen-series-regenerate' type='button' data-series-id='"" + esc(it.itemId) + ""'>Regenerate series</button>"";
        }
        latestCell = seriesBatchCell(it.seriesBatch);
        typeCell = pill('series', 'ok');
      } else {
        actions = ""<button class='btn btn-p gen-generate' type='button' data-item-id='"" + esc(it.itemId) + ""'>Generate</button>"";
        // Show Regenerate when a filter is already loaded OR the latest job
        // completed: plain Generate dedupes against the completed job and
        // would be a no-op either way.
        if (it.hasFilter || (it.job && String(it.job.status).toLowerCase() === 'completed')) {
          actions += "" <button class='btn gen-regenerate' type='button' data-item-id='"" + esc(it.itemId) + ""'>Regenerate</button>"";
        }
        latestCell = jobCell(it.job);
        typeCell = ""<span class='muted'>movie</span>"";
      }
      html += ""<tr><td>"" + esc(it.name) + ""</td><td class='mono'>"" + esc(it.year === null || it.year === undefined ? '-' : it.year) + ""</td>""
        + ""<td>"" + typeCell + ""</td>""
        + ""<td>"" + (it.hasFilter ? pill('filter loaded', 'ok') : ""<span class='muted'>no filter</span>"") + ""</td>""
        + ""<td>"" + latestCell + ""</td>""
        + ""<td>"" + actions + ""</td></tr>"";
    });
    results.innerHTML = html + ""</table>"";
    Array.prototype.forEach.call(results.querySelectorAll('.gen-generate'), function (b) {
      b.addEventListener('click', function () { generate(b.getAttribute('data-item-id')); });
    });
    Array.prototype.forEach.call(results.querySelectorAll('.gen-regenerate'), function (b) {
      b.addEventListener('click', function () { generate(b.getAttribute('data-item-id'), true); });
    });
    Array.prototype.forEach.call(results.querySelectorAll('.gen-series-generate'), function (b) {
      b.addEventListener('click', function () { openSeasonPanel(b, b.getAttribute('data-series-id'), false); });
    });
    Array.prototype.forEach.call(results.querySelectorAll('.gen-series-regenerate'), function (b) {
      b.addEventListener('click', function () { openSeasonPanel(b, b.getAttribute('data-series-id'), true); });
    });
  }

  function search() {
    statusEl.textContent = 'Searching…';
    fetch('/AngelFin/generation-search?limit=20&q=' + encodeURIComponent(input.value.trim()))
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok) {
          statusEl.textContent = (res.body && res.body.error) || 'Search failed.';
          results.innerHTML = '';
          return;
        }
        statusEl.textContent = '';
        render(res.body.items || []);
      })
      .catch(function () { statusEl.textContent = 'Search failed.'; });
  }

  function generate(itemId, regenerate) {
    statusEl.textContent = 'Queueing generation…';
    fetch('/AngelFin/generation-jobs', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(regenerate ? { itemId: itemId, regenerate: true } : { itemId: itemId })
    })
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok) {
          statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
          return;
        }
        if (res.body.created) {
          statusEl.textContent = (regenerate ? 'Regeneration' : 'Generation') + ' job queued — refreshing…';
          setTimeout(function () { window.location.reload(); }, 800);
        } else {
          statusEl.textContent = 'Already ' + (res.body.status || 'queued') + ' — duplicate request, nothing new queued.';
        }
      })
      .catch(function () { statusEl.textContent = 'Queueing failed.'; });
  }

  btn.addEventListener('click', search);
  input.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); search(); }
  });
})();
</script>");
    }

    /// <summary>
    /// "Browse Community" card (dedicated inner "Browse" tab on the settings
    /// surface): search the PUBLIC Community registry filter listing via
    /// GET /AngelFin/community/browse and install a result with the per-row
    /// form POSTing to the existing /AngelFin/community/fetch deploy endpoint.
    /// A paste-install row lets an admin install a filter by its ID straight
    /// from the Community site — a real form, so the standalone page works
    /// natively and the settings embed routes it through its form interceptor
    /// with zero custom JS. When the Community registry is not configured the
    /// card degrades to a plain note (local-only mode).
    /// Inline script is fine here: /AngelFin is a standalone full document;
    /// the settings fragment strips scripts and re-wires this card in its JS
    /// module (see AngelFinSettingsPage.js bindBrowse).
    /// </summary>
    private static void AppendBrowseSection(StringBuilder html)
    {
        html.Append("<div class='card'><div class='card-hd'>")
            .Append(BrowseIconSvg())
            .Append("<h2>Browse Community</h2></div><div class='card-bd'>");

        if (AngelFinRuntime.CommunityDraftClientFactory is null)
        {
            html.Append("<p class='muted'>Community browse is not configured — set the Community URL and its credentials in Settings → Connection to search and install shared filters.</p>")
                .Append("</div></div>");
            return;
        }

        html.Append("<p class='muted'>Search public filters published by the Community registry and install them directly.</p>")
            .Append("<div class='gen-search'>")
            .Append("<input type='text' id='afBrowseQ' placeholder='search Community filters by title or edition…' aria-label='Community filter search'/>")
            .Append("<button class='btn btn-s' id='afBrowseGo' type='button'>Search</button>")
            .Append("</div>")
            .Append("<div class='af-browse-paste'>")
            .Append("<span class='muted'>Have an ID?</span>")
            .Append("<form class='inline' method='post' action='/AngelFin/community/fetch'>")
            .Append("<input type='text' name='filterId' id='afBrowsePasteId' placeholder='Paste a filter ID from the Community site…' aria-label='Community filter ID to install'/>")
            .Append("<button class='btn btn-s' type='submit'>Install</button>")
            .Append("</form></div>")
            .Append("<div id='afBrowseResults' class='muted' role='status'></div>")
            .Append(@"<script>
(function () {
  var input = document.getElementById('afBrowseQ');
  var btn = document.getElementById('afBrowseGo');
  var results = document.getElementById('afBrowseResults');
  if (!input || !btn || !results) { return; }

  function esc(s) {
    var d = document.createElement('div');
    d.textContent = s === null || s === undefined ? '' : String(s);
    return d.innerHTML;
  }

  function render(data) {
    var items = data.items || [];
    if (!items.length) {
      results.innerHTML = ""<p class='muted'>No Community filters matched.</p>"";
      return;
    }
    var html = ""<p class='muted'>showing "" + items.length + "" of "" + esc(data.total === null || data.total === undefined ? '?' : data.total) + "" published filters</p>"";
    html += ""<table><tr><th>Title</th><th>Edition</th><th>Mute</th><th>Skip</th><th></th></tr>"";
    items.forEach(function (it, i) {
      var title = esc(it.title || 'Unknown') + "" ("" + esc(it.year === null || it.year === undefined ? '-' : it.year) + "")"";
      var install = ""<form class='inline' id='afBrowseInstall"" + i + ""' method='post' action='/AngelFin/community/fetch'>""
        + ""<input type='hidden' name='filterId' value='"" + esc(it.filterId || '') + ""'/>""
        + ""<button class='btn btn-p' type='submit'>Install</button></form>"";
      html += ""<tr><td>"" + title + ""</td><td>"" + esc(it.editionName || '-') + ""</td>""
        + ""<td class='mono'>"" + esc(it.muteCount === null || it.muteCount === undefined ? '-' : it.muteCount) + ""</td>""
        + ""<td class='mono'>"" + esc(it.skipCount === null || it.skipCount === undefined ? '-' : it.skipCount) + ""</td>""
        + ""<td>"" + install + ""</td></tr>"";
    });
    results.innerHTML = html + ""</table>"";
  }

  function search() {
    results.innerHTML = ""<p class='muted'>Searching…</p>"";
    fetch('/AngelFin/community/browse?page=1&q=' + encodeURIComponent(input.value.trim()))
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok || !res.body || !res.body.ok) {
          results.innerHTML = ""<p class='muted'>"" + esc((res.body && res.body.error) || 'Browse failed.') + ""</p>"";
          return;
        }
        render(res.body);
      })
      .catch(function () { results.innerHTML = ""<p class='muted'>Browse failed.</p>""; });
  }

  btn.addEventListener('click', search);
  input.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); search(); }
  });
})();
</script>")
            .Append("</div></div>");
    }

    /// <summary>Inline SVG icon (magnifier) for the Browse Community card.</summary>
    private static string BrowseIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><circle cx='11' cy='11' r='7'/><line x1='21' y1='21' x2='16' y2='16'/></svg>";

    /// <summary>PLG-105 disclosure notes (local-only default, auto-publish on completion).</summary>
    private static void AppendCommunityNotes(StringBuilder html)
    {
        html.Append("<p class='muted'>Local-only by default: nothing is sent to the Community registry unless a Community URL and its credentials are configured (Settings → Connection). ")
            .Append("Finished generation drafts are published to Community automatically — publication failure never fails a generation job.</p>");
    }

    /// <summary>
    /// PLG-025 Activity section, extended by PLG-055 with a per-event one-click
    /// Community report action (wrong-skip / missed-content) tied to the
    /// event's revisionId, edition and timestamp. Reports work in report-only
    /// mode (report-only events are exactly the intents that would have
    /// fired). In local-only mode (no Community endpoint/token) there are NO
    /// report forms and ZERO outbound calls — an inline "not configured" note
    /// is shown instead.
    /// </summary>
    /// <summary>
    /// PLG-055: per-event report form for the Activity table. The action is
    /// tied to the matching loaded document's filterId + revisionId (matched by
    /// work title) and the event's timestamp; the edition is shown inline.
    /// Events without a matching loaded revision get no report form.
    /// </summary>
    /// <summary>Inline SVG icon (scanning aid); avoids external icon-font deps.</summary>
    private static string FilterIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><polygon points='22 3 2 3 10 12.46 10 19 14 21 14 12.46 22 3'/></svg>";

    private static string GenerationIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><path d='M12 2v4M12 18v4M4.93 4.93l2.83 2.83M16.24 16.24l2.83 2.83M2 12h4M18 12h4M4.93 19.07l2.83-2.83M16.24 7.76l2.83-2.83'/></svg>";

                private static List<FilterDocument> LoadDocuments()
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

    private static List<EditionBinding> LoadAllBindings()
    {
        try
        {
            return (AngelFinRuntime.BindingStore as JsonBindingStore)?.LoadAll().ToList() ?? new List<EditionBinding>();
        }
        catch
        {
            return new List<EditionBinding>();
        }
    }
}
