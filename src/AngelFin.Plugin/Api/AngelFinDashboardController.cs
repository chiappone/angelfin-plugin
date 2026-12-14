using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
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

    [HttpGet("")]
    [HttpGet("dashboard")]
    public IActionResult Index()
    {
        return Content(BuildHtml(ResolveUserNames()), "text/html; charset=utf-8");
    }

    /// <summary>
    /// PLG-111: dedicated "Generate Filters" page — the explicit movie picker
    /// (search + Generate + the generation job queue) as its own surface,
    /// linked from Jellyfin's main menu via the redirect config page
    /// AngelFinGeneratePage.html. Same chrome and stylesheet as the dashboard;
    /// only the Generation card is rendered.
    /// </summary>
    [HttpGet("generate")]
    public IActionResult Generate()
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
        AppendGenerationSection(html);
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
    private IReadOnlyList<string> ResolveUserNames()
    {
        try
        {
            var userManager = HttpContext?.RequestServices.GetService(typeof(IUserManager)) as IUserManager;
            return userManager?.GetUsersIds().Select(id => id.ToString("D")).ToList() ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private string BuildHtml(IReadOnlyList<string> serverUserIds)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><head><meta charset='utf-8'><title>AngelFin</title>")
            .Append("<meta name='viewport' content='width=device-width,initial-scale=1'>")
            .Append("<link rel='stylesheet' href='/AngelFin/styles.css'>")
            .Append("</head><body>");

        // Topbar: logo + status pills (enforcement mode, filters loaded).
        var documents = LoadDocuments();
        var pendingCount = PendingBindingRegistry.Shared.Snapshot().Count;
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
            .Append("<span class='status-pill").Append(pendingCount > 0 ? " warn" : " ok")
            .Append("'>pending: ").Append(pendingCount).Append("</span>")
            .Append("<a class='settings-link' href='/web/configurationpage?name=AngelFinSettings'>settings</a>")
            .Append("</div>");

        html.Append("<div class='content'>");
        AppendFiltersSection(html, documents);
        AppendBindingsSection(html);
        AppendPreferencesSection(html, serverUserIds);
        AppendGenerationSection(html);
        AppendActivitySection(html);
        html.Append("</div>")
            .Append("<footer class='foot'>AngelFin plugin — community-powered content filtering</footer>")
            .Append("</body></html>");
        return html.ToString();
    }

    private void AppendFiltersSection(StringBuilder html, List<FilterDocument> documents)
    {
        // PLG-053: locally recorded Community publication identities (the
        // registry's response to a successful publish/revision POST).
        var publications = TryGetPublications();

        html.Append("<div class='card'><div class='card-hd'>")
            .Append(FilterIconSvg())
            .Append("<h2>Filters</h2>")
            .Append("<span class='count'>").Append(documents.Count).Append("</span></div><div class='card-bd'>");

        if (documents.Count == 0)
        {
            html.Append("<p class='muted'>No filter documents loaded.</p>");
        }
        else
        {
            var bindings = LoadAllBindings();
            var publishable = CommunityConfigured() ? ListPublishableDrafts() : [];
            var publishableByWork = PublishableByWork(publishable);
            html.Append("<table><tr><th>Filter</th><th>Revision</th><th>Work</th><th>Edition</th><th>Match status</th><th>Bound edition</th><th>Coverage</th><th>Published</th><th>Publish</th></tr>");
            foreach (var doc in documents)
            {
                var binding = bindings.FirstOrDefault(b => string.Equals(b.FilterId, doc.FilterId, StringComparison.Ordinal));
                var status = binding is null
                    ? PendingBindingRegistry.Shared.Snapshot().Any(c => c.Revisions.Any(r => string.Equals(r.FilterId, doc.FilterId, StringComparison.Ordinal)))
                        ? "<span class='status-pill warn'>pending</span>"
                        : "<span class='status-pill'>unmatched</span>"
                    : binding.MatchOutcome == MatchOutcome.Confirmed
                        ? "<span class='status-pill ok'>confirmed</span>"
                        : "<span class='status-pill warn'>accepted, unconfirmed</span>";

                var coverage = _coverage.Evaluate(doc, mode: "enforce");
                var coverageHtml = string.Join(" ", coverage.Categories.Select(c =>
                    $"<span class='cov'><span class='status-pill {(c.State == CoverageStatusService.CoverageState.Complete ? "ok" : c.State == CoverageStatusService.CoverageState.Partial ? "warn" : string.Empty)}'>{WebUtility.HtmlEncode(c.Category)}={c.State}</span></span>"));

                var publication = publications.FirstOrDefault(p => string.Equals(p.FilterId, doc.FilterId, StringComparison.Ordinal));
                var workKey = (doc.Work.Title ?? string.Empty, doc.Work.Year);
                var publishableJob =
                    publishable.FirstOrDefault(j =>
                        string.Equals(j.LocalFilterId, doc.FilterId, StringComparison.Ordinal) ||
                        string.Equals(j.CommunityFilterId, doc.FilterId, StringComparison.Ordinal))
                    ?? publishableByWork.GetValueOrDefault(workKey);

                html.Append("<tr>")
                    .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(doc.FilterId)).Append("</td>")
                    .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(doc.RevisionId ?? "-")).Append("</td>")
                    .Append("<td>").Append(WebUtility.HtmlEncode($"{doc.Work.Title ?? "?"} ({doc.Work.Year?.ToString() ?? "-"})")).Append("</td>")
                    .Append("<td>").Append(WebUtility.HtmlEncode(doc.Edition?.Name ?? "-")).Append("</td>")
                    .Append("<td>").Append(status).Append("</td>")
                    .Append("<td>").Append(WebUtility.HtmlEncode(
                        binding?.Edition?.Label ?? (binding is null ? "-" : $"runtime {binding.Edition?.ItemRuntimeMs?.ToString() ?? "?"} ms"))).Append("</td>")
                    .Append("<td>").Append(coverageHtml).Append("</td>")
                    .Append("<td>").Append(PublicationCell(publication)).Append("</td>")
                    .Append("<td>").Append(PublishCell(publishableJob)).Append("</td>")
                    .Append("</tr>");
            }

            html.Append("</table>");
        }

        AppendUnloadedPublications(html, documents, publications);
        html.Append("</div></div>");
    }

    /// <summary>
    /// PLG-053: the "Published" cell of the Filters table — persisted
    /// publication revision id + status (PENDING_REVIEW for machine-generated
    /// submissions) + ETag, or a muted "not published".
    /// </summary>
    private static string PublicationCell(CommunityPublication? publication)
    {
        if (publication is null)
        {
            return "<span class='muted'>not published</span>";
        }

        var revision = $"<span class='mono'>{WebUtility.HtmlEncode(publication.RevisionId ?? "-")}</span>";
        var etag = string.IsNullOrEmpty(publication.ETag)
            ? string.Empty
            : $" <span class='muted mono'>{WebUtility.HtmlEncode(publication.ETag)}</span>";
        return $"{revision} {PublicationStatusPill(publication.Status)}{etag}";
    }

    /// <summary>PLG-053: status pill for a publication state (ok/warn/err).</summary>
    private static string PublicationStatusPill(string? status) => status?.Trim().ToUpperInvariant() switch
    {
        "APPROVED" => "<span class='status-pill ok'>APPROVED</span>",
        "PENDING_REVIEW" => "<span class='status-pill warn'>PENDING_REVIEW</span>",
        null or "" or "-" => "<span class='status-pill'>unknown</span>",
        _ => $"<span class='status-pill err'>{WebUtility.HtmlEncode(status)}</span>"
    };

    /// <summary>
    /// PLG-053: publications whose filter chain is NOT among the loaded
    /// documents (e.g. a machine-generated draft published as a new chain that
    /// has not been deployed locally yet) get their own table so the returned
    /// identity stays visible across restarts.
    /// </summary>
    private static void AppendUnloadedPublications(
        StringBuilder html, List<FilterDocument> documents, IReadOnlyList<CommunityPublication> publications)
    {
        var unloaded = publications
            .Where(p => !documents.Any(d => string.Equals(d.FilterId, p.FilterId, StringComparison.Ordinal)))
            .ToList();
        if (unloaded.Count == 0)
        {
            return;
        }

        html.Append("<h3 style='margin-top:14px'>Published to Community — not loaded locally</h3>")
            .Append("<table><tr><th>Filter</th><th>Revision</th><th>ETag</th><th>Status</th><th>Published (UTC)</th></tr>");
        foreach (var publication in unloaded)
        {
            html.Append("<tr>")
                .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(publication.FilterId)).Append("</td>")
                .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(publication.RevisionId ?? "-"))
                .Append(publication.Revision is null ? string.Empty : $" (r{publication.Revision})").Append("</td>")
                .Append("<td class='mono'>").Append(WebUtility.HtmlEncode(publication.ETag ?? "-")).Append("</td>")
                .Append("<td>").Append(PublicationStatusPill(publication.Status)).Append("</td>")
                .Append("<td class='mono'>").Append(publication.PublishedAtUtc.ToString("yyyy-MM-dd HH:mm:ss")).Append("</td>")
                .Append("</tr>");
        }

        html.Append("</table>")
            .Append("<p class='muted'>Identity recorded when the draft was published (explicit approval, publish-scoped token). Machine-generated submissions stay PENDING_REVIEW until a Community reviewer approves them.</p>");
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

    private void AppendBindingsSection(StringBuilder html)
    {
        var pending = PendingBindingRegistry.Shared.Snapshot();
        html.Append("<div class='card'><div class='card-hd'>")
            .Append(LinkIconSvg())
            .Append("<h2>Bindings — pending unconfirmed matches</h2>")
            .Append("<span class='count'>").Append(pending.Count).Append("</span></div><div class='card-bd'>");

        if (pending.Count == 0)
        {
            html.Append("<p class='muted'>No pending unconfirmed matches.</p></div></div>");
            return;
        }

        html.Append("<table><tr><th>Item</th><th>Detected</th><th>Candidate revisions</th><th>Action</th></tr>");
        foreach (var candidate in pending)
        {
            var detected = WebUtility.HtmlEncode(
                $"tmdb={candidate.DetectedTmdbId ?? "-"} imdb={candidate.DetectedImdbId ?? "-"} runtime={candidate.DetectedRuntimeMs?.ToString() ?? "-"} ms");
            var revisions = WebUtility.HtmlEncode(string.Join(
                "; ", candidate.Revisions.Select(r => $"{r.FilterId}@{r.RevisionId ?? "-"} ({r.EditionLabel ?? "-"}, {r.EditionRuntimeMs?.ToString() ?? "-"} ms)")));
            html.Append("<tr><td class='mono'>").Append(WebUtility.HtmlEncode(candidate.ItemId.ToString("D")))
                .Append("</td><td class='mono'>").Append(detected)
                .Append("</td><td>").Append(revisions)
                .Append("</td><td>")
                .Append("<form class='inline' method='post' action='/AngelFin/bindings/accept'>")
                .Append("<input type='hidden' name='itemId' value='").Append(candidate.ItemId.ToString("D")).Append("'/>");
            if (candidate.Revisions.Count > 1)
            {
                // Multiple candidate revisions: let the admin pick which filter
                // revision to bind instead of silently binding the first one.
                html.Append("<select name='filterId'>");
                foreach (var revision in candidate.Revisions)
                {
                    html.Append("<option value='").Append(WebUtility.HtmlEncode(revision.FilterId)).Append("'>")
                        .Append(WebUtility.HtmlEncode(
                            $"{revision.FilterId}{(string.IsNullOrEmpty(revision.EditionLabel) ? string.Empty : $" — {revision.EditionLabel}")}"))
                        .Append("</option>");
                }

                html.Append("</select> ");
            }
            else
            {
                html.Append("<input type='hidden' name='filterId' value='").Append(WebUtility.HtmlEncode(candidate.Revisions.FirstOrDefault()?.FilterId ?? "")).Append("'/>");
            }

            html.Append("<button class='btn btn-p' type='submit'>Accept</button></form> ")
                .Append("<form class='inline' method='post' action='/AngelFin/bindings/reject'>")
                .Append("<input type='hidden' name='itemId' value='").Append(candidate.ItemId.ToString("D")).Append("'/>")
                .Append("<button class='btn btn-danger' type='submit'>Reject</button></form>")
                .Append("</td></tr>");
        }

        html.Append("</table>")
            .Append("<p class='muted'>The forms post JSON-equivalent fields to the PLG-024 REST endpoints (bindings/accept, bindings/reject).</p>")
            .Append("</div></div>");
    }

    private void AppendPreferencesSection(StringBuilder html, IReadOnlyList<string> serverUserIds)
    {
        html.Append("<div class='card'><div class='card-hd'>")
            .Append(PrefsIconSvg())
            .Append("<h2>Preferences</h2></div><div class='card-bd'>");

        if (AngelFinRuntime.PreferencesStore is null)
        {
            html.Append("<p class='muted'>Preferences store unavailable (enforcement disabled).</p></div></div>");
            return;
        }

        foreach (var userId in serverUserIds)
        {
            AppendPreferencesEditor(html, userId, "user");
        }

        // Manual entry for a user id not returned by the server listing.
        AppendPreferencesEditor(html, string.Empty, "manual");
        html.Append("</div></div>");
    }

    private void AppendPreferencesEditor(StringBuilder html, string userId, string kind)
    {
        var store = AngelFinRuntime.PreferencesStore!;
        var prefs = string.IsNullOrEmpty(userId) ? store.ServerDefault : store.Get(userId);
        var label = kind == "user" ? userId : "<new user id>";
        html.Append("<fieldset><legend>").Append(WebUtility.HtmlEncode(label)).Append("</legend>")
            .Append("<form class='inline-wrap' method='post' action='/AngelFin/prefs/save'>")
            .Append("<input type='hidden' name='userId' value='").Append(WebUtility.HtmlEncode(userId)).Append("'/>")
            .Append(kind == "manual" ? "<span class='flabel'>userId:</span><input type='text' name='userIdManual'/> " : "")
            .Append("<span class='flabel'>filtering:</span><select name='mode'>");
        foreach (var (value, text, selected) in new[]
                 {
                     ("inherit", "server default", prefs.Mode is null),
                     ("enforce", "On — filter playback", prefs.Mode == FilterMode.Enforce),
                     ("report-only", "Off — log only, never execute", prefs.Mode is FilterMode.ReportOnly or FilterMode.Notify)
                 })
        {
            html.Append("<option value='").Append(value).Append('\'')
                .Append(selected ? " selected" : "").Append('>').Append(text).Append("</option>");
        }

        html.Append("</select> ");
        foreach (var category in Categories)
        {
            var enabled = prefs.Categories.TryGetValue(category, out var on) ? on : true;
            html.Append("<label class='check'><input type='checkbox' name='").Append(category).Append('\'')
                .Append(enabled ? " checked" : "").Append("/> ").Append(category).Append("</label> ");
        }

        html.Append(" <span class='flabel'>severity floor:</span><input type='number' name='minSeverity' min='0' max='5' value='")
            .Append(prefs.MinSeverity).Append("'/> <span class='flabel'>seek grace ms:</span><input type='number' name='userSeekGraceMs' min='0' max='60000' value='")
            .Append(prefs.UserSeekGraceMs).Append("'/> ")
            .Append("<button class='btn btn-p' type='submit'>Save</button></form></fieldset>");
    }

    /// <summary>
    /// PLG-100: Generation section — persisted generation job queue with
    /// per-stage progress. Read-only view over jobs.json (the queue file the
    /// PLG-106 runner checkpoints); stage detail comes from the job's stage
    /// list and the running job's latest outcome detail.
    /// </summary>
    private void AppendGenerationSection(StringBuilder html)
    {
        html.Append("<div class='card'><div class='card-hd'>")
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

        if (jobs.Count == 0)
        {
            html.Append("<p class='muted'>No generation jobs yet. Search for a movie above and press Generate to queue a filter.</p></div></div>");
            return;
        }

        html.Append("<table><tr><th>Job</th><th>Title</th><th>Item</th><th>Status</th><th>Stages</th><th>Community</th><th>Updated (UTC)</th></tr>");
        foreach (var job in jobs.OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc))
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

            // Community auto-publish outcome recorded by the runner. Legacy
            // jobs persisted before the flow change still carry only the old
            // CommunityDraftId — shown as "ingested" for those rows.
            string communityCell;
            if (job.CommunityIngestError is not null)
            {
                communityCell = $"<span class='status-pill err' title='{WebUtility.HtmlEncode(job.CommunityIngestError)}'><span class='dot'></span>publish failed</span>";
            }
            else if (job.CommunityFilterId is not null)
            {
                var communityPillClass = string.Equals(job.CommunityStatus, "PENDING_REVIEW", StringComparison.OrdinalIgnoreCase)
                    ? "warn"
                    : "ok";
                var communityPillLabel = WebUtility.HtmlEncode(job.CommunityStatus ?? "published");
                var communityId = job.CommunityRevisionId ?? job.CommunityFilterId;
                var communityIdCell = communityId.Length > 14 ? communityId[..14] + "…" : communityId;
                communityCell = $"<span class='status-pill {communityPillClass}'><span class='dot'></span>{communityPillLabel}</span> <span class='mono'>{WebUtility.HtmlEncode(communityIdCell)}</span>";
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
        html.Append("<h3>Generate a filter for a movie</h3>")
            .Append("<div class='gen-search'>")
            .Append("<input type='text' id='gen-search-input' placeholder='search movies by title…' aria-label='movie title search'/>")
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

  function render(items) {
    if (!items.length) {
      results.innerHTML = ""<p class='muted'>No movies matched.</p>"";
      return;
    }
    var html = ""<table><tr><th>Title</th><th>Year</th><th>Filter</th><th>Latest job</th><th></th></tr>"";
    items.forEach(function (it) {
      html += ""<tr><td>"" + esc(it.name) + ""</td><td class='mono'>"" + esc(it.year === null || it.year === undefined ? '-' : it.year) + ""</td>""
        + ""<td>"" + (it.hasFilter ? pill('filter loaded', 'ok') : ""<span class='muted'>no filter</span>"") + ""</td>""
        + ""<td>"" + jobCell(it.job) + ""</td>""
        + ""<td><button class='btn btn-p gen-generate' type='button' data-item-id='"" + esc(it.itemId) + ""'>Generate</button></td></tr>"";
    });
    results.innerHTML = html + ""</table>"";
    Array.prototype.forEach.call(results.querySelectorAll('.gen-generate'), function (b) {
      b.addEventListener('click', function () { generate(b.getAttribute('data-item-id')); });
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

  function generate(itemId) {
    statusEl.textContent = 'Queueing generation…';
    fetch('/AngelFin/generation-jobs', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ itemId: itemId })
    })
      .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
      .then(function (res) {
        if (!res.ok) {
          statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
          return;
        }
        if (res.body.created) {
          statusEl.textContent = 'Generation job queued — refreshing…';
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

    /// <summary>True when a Community registry client is configured (URL + credentials).</summary>
    private static bool CommunityConfigured() => AngelFinRuntime.CommunityDraftClientFactory?.Invoke() is not null;

    /// <summary>
    /// The Filters-table Publish cell: an inline publish form for a row whose
    /// filter came from a completed generation draft (matched via the job's
    /// LocalFilterId/CommunityFilterId). Publishing asks for explicit approval
    /// before anything is sent; machine-generated submissions land
    /// PENDING_REVIEW on the Community registry.
    /// </summary>
    private static string PublishCell(GenerationJob? job)
    {
        if (job is null)
        {
            return "<span class='muted'>—</span>";
        }

        return "<form class='inline' method='post' action='/AngelFin/community/publish'>"
            + "<input type='hidden' name='jobId' value='" + WebUtility.HtmlEncode(job.JobId) + "'/>"
            + "<select name='mode'><option value='new'>new chain</option><option value='revision'>revision of…</option></select> "
            + "<input type='text' name='filterId' placeholder='filter id (revision)'/> "
            + "<button class='btn btn-p' type='submit'>Publish…</button></form>";
    }

    /// <summary>PLG-105 disclosure notes (local-only default, consent-gated ingest).</summary>
    private static void AppendCommunityNotes(StringBuilder html)
    {
        html.Append("<p class='muted'>Local-only by default: nothing is sent to the Community registry unless a Community URL and its credentials are configured (Settings → Connection). ")
            .Append("Finished generation drafts are ingested to Community only when external-inference consent is granted — external ingest is OFF by default, and ingest failure never fails a generation job.</p>");
    }

    private static List<GenerationJob> ListPublishableDrafts()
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
                .Where(j => j.Status == GenerationJobStatus.Completed && !string.IsNullOrWhiteSpace(j.DraftPath))
                .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Maps publishable draft jobs to loaded filters. Jobs written before the
    /// LocalFilterId field existed have it null, so fall back to matching the
    /// draft document's work title/year against the loaded filter's work.
    /// Key is (title, year); null key = draft unreadable/unmatched.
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
            return string.IsNullOrWhiteSpace(title) ? null : (title.Trim(), year);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<(string Title, int? Year), GenerationJob> PublishableByWork(List<GenerationJob> publishable)
    {
        var map = new Dictionary<(string, int?), GenerationJob>();
        foreach (var job in publishable)
        {
            var key = DraftWorkKey(job.DraftPath);
            if (key is not null && !map.ContainsKey(key.Value))
            {
                map[key.Value] = job;
            }
        }

        return map;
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
    private void AppendActivitySection(StringBuilder html)
    {
        var events = ActivityLog.Shared.Recent(50);
        html.Append("<div class='card'><div class='card-hd'>")
            .Append(ActivityIconSvg())
            .Append("<h2>Activity</h2>")
            .Append("<span class='count'>").Append(events.Count).Append("</span></div><div class='card-bd'>");

        // PLG-055: report actions resolve their client from live configuration;
        // a null client (or factory) means local-only mode.
        var reportsConfigured = AngelFinRuntime.CommunityReportClientFactory?.Invoke() is not null;
        var documents = reportsConfigured ? LoadDocuments() : new List<FilterDocument>();

        if (!reportsConfigured)
        {
            html.Append("<p class='muted'>Community reporting not configured (local-only mode) — events stay local and nothing is sent.</p>");
        }

        if (events.Count == 0)
        {
            html.Append("<p class='muted'>No enforcement events recorded yet.</p></div></div>");
            return;
        }

        html.Append(reportsConfigured
            ? "<table><tr><th>Time (UTC)</th><th>Event</th><th>Session</th><th>Title</th><th>Position ms</th><th></th><th>Report</th></tr>"
            : "<table><tr><th>Time (UTC)</th><th>Event</th><th>Session</th><th>Title</th><th>Position ms</th><th></th></tr>");

        foreach (var @event in events.Reverse())
        {
            html.Append("<tr><td class='mono'>").Append(@event.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss"))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(@event.EventType))
                .Append("</td><td class='mono'>").Append(WebUtility.HtmlEncode(@event.SessionId))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(@event.ItemTitle ?? "-"))
                .Append("</td><td class='mono'>").Append(@event.PositionMs?.ToString() ?? "-")
                .Append("</td><td>").Append(@event.ReportOnly
                    ? "<span class='status-pill warn'>report-only</span>"
                    : "<span class='status-pill ok'>executed</span>")
                .Append("</td>");

            if (reportsConfigured)
            {
                AppendActivityReportAction(html, documents, @event);
            }

            html.Append("</tr>");
        }

        html.Append("</table>");
        if (reportsConfigured)
        {
            html.Append("<p class='muted'>Report files a wrong-skip / missed-content issue against the revision that fired (§7: content-issue descriptions only — no media, subtitle, frame or credential data). Report-only events report the intent that would have fired.</p>");
        }

        html.Append("</div></div>");
    }

    /// <summary>
    /// PLG-055: per-event report form for the Activity table. The action is
    /// tied to the matching loaded document's filterId + revisionId (matched by
    /// work title) and the event's timestamp; the edition is shown inline.
    /// Events without a matching loaded revision get no report form.
    /// </summary>
    private static void AppendActivityReportAction(StringBuilder html, List<FilterDocument> documents, Enforcement.ActivityEvent @event)
    {
        html.Append("<td class='report-cell'>");
        var document = documents.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(d.RevisionId) &&
            string.Equals(d.Work.Title, @event.ItemTitle, StringComparison.Ordinal));
        if (document is null)
        {
            html.Append("<span class='muted'>no revision</span></td>");
            return;
        }

        var edition = document.Edition?.Name;
        html.Append("<form class='inline report-form' method='post' action='/AngelFin/community/report' title='")
            .Append(WebUtility.HtmlEncode(
                $"filter {document.FilterId} · revision {document.RevisionId}{(string.IsNullOrEmpty(edition) ? string.Empty : $" · edition {edition}")} · {@event.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC'"))
            .Append("'>")
            .Append("<input type='hidden' name='filterId' value='").Append(WebUtility.HtmlEncode(document.FilterId)).Append("'/>")
            .Append("<input type='hidden' name='revisionId' value='").Append(WebUtility.HtmlEncode(document.RevisionId!)).Append("'/>")
            .Append("<input type='hidden' name='occurredAt' value='").Append(WebUtility.HtmlEncode(@event.TimestampUtc.ToString("O"))).Append("'/>")
            .Append("<select name='kind' aria-label='report kind'>")
            .Append("<option value='wrong-skip'>wrong skip</option>")
            .Append("<option value='missed-content'>missed content</option>")
            .Append("</select> ")
            .Append("<button class='btn btn-s' type='submit'>Report</button></form>");
        if (!string.IsNullOrEmpty(edition))
        {
            html.Append("<span class='muted'> ").Append(WebUtility.HtmlEncode(edition!)).Append("</span>");
        }

        html.Append("</td>");
    }

    /// <summary>Inline SVG icon (scanning aid); avoids external icon-font deps.</summary>
    private static string FilterIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><polygon points='22 3 2 3 10 12.46 10 19 14 21 14 12.46 22 3'/></svg>";

    private static string GenerationIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><path d='M12 2v4M12 18v4M4.93 4.93l2.83 2.83M16.24 16.24l2.83 2.83M2 12h4M18 12h4M4.93 19.07l2.83-2.83M16.24 7.76l2.83-2.83'/></svg>";

    private static string LinkIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><path d='M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71'/><path d='M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71'/></svg>";

    private static string PrefsIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><line x1='4' y1='21' x2='4' y2='14'/><line x1='4' y1='10' x2='4' y2='3'/><line x1='12' y1='21' x2='12' y2='12'/><line x1='12' y1='8' x2='12' y2='3'/><line x1='20' y1='21' x2='20' y2='16'/><line x1='20' y1='12' x2='20' y2='3'/><line x1='1' y1='14' x2='7' y2='14'/><line x1='9' y1='8' x2='15' y2='8'/><line x1='17' y1='16' x2='23' y2='16'/></svg>";

    private static string ActivityIconSvg() =>
        "<svg class='icon' viewBox='0 0 24 24'><polyline points='22 12 18 12 15 21 9 3 6 12 2 12'/></svg>";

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
