using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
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

        store.Save(form.UserId, prefs);
        return Redirect("/AngelFin");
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
    }

    private static FilterMode? ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "enforce" => FilterMode.Enforce,
        "notify" => FilterMode.Notify,
        "report-only" or "reportonly" => FilterMode.ReportOnly,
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
        html.Append("""<!DOCTYPE html><html><head><title>AangelFin</title>""".Replace("AangelFin", "AngelFin"));
        html.Append("<style>body{font-family:sans-serif;margin:1.5em;background:#1b1b1f;color:#ddd}h1,h2{color:#9ab}table{border-collapse:collapse;margin:.5em 0}td,th{border:1px solid #444;padding:4px 10px;font-size:.9em}form{display:inline}button,input[type=submit]{background:#3a6;color:#111;border:0;padding:3px 10px;cursor:pointer}button.rej{background:#b55}.ok{color:#7c7}.warn{color:#e95}.muted{color:#888;font-size:.85em}fieldset{border:1px solid #444;margin:.6em 0}</style>");
        html.Append("</head><body><h1>AangelFin plugin</h1>".Replace("AangelFin", "AngelFin"));

        AppendFiltersSection(html);
        AppendBindingsSection(html);
        AppendPreferencesSection(html, serverUserIds);
        AppendActivitySection(html);

        html.Append("</body></html>");
        return html.ToString();
    }

    private void AppendFiltersSection(StringBuilder html)
    {
        html.Append("<h2>Filters</h2>");
        var documents = LoadDocuments();
        if (documents.Count == 0)
        {
            html.Append("<p class='muted'>No filter documents loaded.</p>");
            return;
        }

        var bindings = LoadAllBindings();
        html.Append("<table><tr><th>Filter</th><th>Revision</th><th>Work</th><th>Edition</th><th>Match status</th><th>Bound edition</th><th>Coverage</th></tr>");
        foreach (var doc in documents)
        {
            var binding = bindings.FirstOrDefault(b => string.Equals(b.FilterId, doc.FilterId, StringComparison.Ordinal));
            var status = binding is null
                ? PendingBindingRegistry.Shared.Snapshot().Any(c => c.Revisions.Any(r => string.Equals(r.FilterId, doc.FilterId, StringComparison.Ordinal)))
                    ? "<span class='warn'>unconfirmed (pending)</span>"
                    : "unmatched"
                : binding.MatchOutcome == MatchOutcome.Confirmed
                    ? "<span class='ok'>confirmed</span>"
                    : "<span class='warn'>bound (accepted, unconfirmed)</span>";

            var coverage = _coverage.Evaluate(doc, mode: "enforce");
            var coverageHtml = string.Join(" ", coverage.Categories.Select(c =>
                $"<span class='{(c.State == CoverageStatusService.CoverageState.Complete ? "ok" : c.State == CoverageStatusService.CoverageState.Partial ? "warn" : "muted")}'>{WebUtility.HtmlEncode(c.Category)}={c.State}</span>"));

            html.Append("<tr>")
                .Append("<td>").Append(WebUtility.HtmlEncode(doc.FilterId)).Append("</td>")
                .Append("<td>").Append(WebUtility.HtmlEncode(doc.RevisionId ?? "-")).Append("</td>")
                .Append("<td>").Append(WebUtility.HtmlEncode($"{doc.Work.Title ?? "?"} ({doc.Work.Year?.ToString() ?? "-"})")).Append("</td>")
                .Append("<td>").Append(WebUtility.HtmlEncode(doc.Edition?.Name ?? "-")).Append("</td>")
                .Append("<td>").Append(status).Append("</td>")
                .Append("<td>").Append(WebUtility.HtmlEncode(
                    binding?.Edition?.Label ?? (binding is null ? "-" : $"runtime {binding.Edition?.ItemRuntimeMs?.ToString() ?? "?"} ms"))).Append("</td>")
                .Append("<td>").Append(coverageHtml).Append("</td>")
                .Append("</tr>");
        }

        html.Append("</table>");
    }

    private void AppendBindingsSection(StringBuilder html)
    {
        html.Append("<h2>Bindings — pending unconfirmed matches</h2>");
        var pending = PendingBindingRegistry.Shared.Snapshot();
        if (pending.Count == 0)
        {
            html.Append("<p class='muted'>No pending unconfirmed matches.</p>");
            return;
        }

        html.Append("<table><tr><th>Item</th><th>Detected</th><th>Candidate revisions</th><th>Action</th></tr>");
        foreach (var candidate in pending)
        {
            var detected = WebUtility.HtmlEncode(
                $"tmdb={candidate.DetectedTmdbId ?? "-"} imdb={candidate.DetectedImdbId ?? "-"} runtime={candidate.DetectedRuntimeMs?.ToString() ?? "-"} ms");
            var revisions = WebUtility.HtmlEncode(string.Join(
                "; ", candidate.Revisions.Select(r => $"{r.FilterId}@{r.RevisionId ?? "-"} ({r.EditionLabel ?? "-"}, {r.EditionRuntimeMs?.ToString() ?? "-"} ms)")));
            html.Append("<tr><td>").Append(WebUtility.HtmlEncode(candidate.ItemId.ToString("D")))
                .Append("</td><td>").Append(detected)
                .Append("</td><td>").Append(revisions)
                .Append("</td><td>")
                .Append("<form method='post' action='/AngelFin/bindings/accept'>")
                .Append("<input type='hidden' name='itemId' value='").Append(candidate.ItemId.ToString("D")).Append("'/>")
                .Append("<input type='hidden' name='filterId' value='").Append(WebUtility.HtmlEncode(candidate.Revisions.FirstOrDefault()?.FilterId ?? "")).Append("'/>")
                .Append("<input type='submit' value='Accept'/></form> ")
                .Append("<form method='post' action='/AngelFin/bindings/reject'>")
                .Append("<input type='hidden' name='itemId' value='").Append(candidate.ItemId.ToString("D")).Append("'/>")
                .Append("<button class='rej' type='submit'>Reject</button></form>")
                .Append("</td></tr>");
        }

        html.Append("</table>");
        html.Append("<p class='muted'>The forms post JSON-equivalent fields to the PLG-024 REST endpoints (bindings/accept, bindings/reject).</p>");
    }

    private void AppendPreferencesSection(StringBuilder html, IReadOnlyList<string> serverUserIds)
    {
        html.Append("<h2>Preferences</h2>");
        if (AngelFinRuntime.PreferencesStore is null)
        {
            html.Append("<p class='muted'>Preferences store unavailable (enforcement disabled).</p>");
            return;
        }

        foreach (var userId in serverUserIds)
        {
            AppendPreferencesEditor(html, userId, "user");
        }

        // Manual entry for a user id not returned by the server listing.
        AppendPreferencesEditor(html, string.Empty, "manual");
    }

    private void AppendPreferencesEditor(StringBuilder html, string userId, string kind)
    {
        var store = AngelFinRuntime.PreferencesStore!;
        var prefs = string.IsNullOrEmpty(userId) ? store.ServerDefault : store.Get(userId);
        var label = kind == "user" ? userId : "<new user id>";
        html.Append("<fieldset><legend>").Append(WebUtility.HtmlEncode(label)).Append("</legend>")
            .Append("<form method='post' action='/AngelFin/prefs/save'>")
            .Append("<input type='hidden' name='userId' value='").Append(WebUtility.HtmlEncode(userId)).Append("'/>")
            .Append(kind == "manual" ? "userId: <input name='userIdManual'/> " : "")
            .Append("mode: <select name='mode'>");
        foreach (var (value, text, selected) in new[]
                 {
                     ("inherit", "inherit (server default)", prefs.Mode is null),
                     ("enforce", "enforce", prefs.Mode == FilterMode.Enforce),
                     ("report-only", "report-only", prefs.Mode == FilterMode.ReportOnly),
                     ("notify", "notify", prefs.Mode == FilterMode.Notify)
                 })
        {
            html.Append("<option value='").Append(value).Append('\'')
                .Append(selected ? " selected" : "").Append('>').Append(text).Append("</option>");
        }

        html.Append("</select> ");
        foreach (var category in Categories)
        {
            var enabled = prefs.Categories.TryGetValue(category, out var on) ? on : true;
            html.Append("<label><input type='checkbox' name='").Append(category).Append('\'')
                .Append(enabled ? " checked" : "").Append("/> ").Append(category).Append("</label> ");
        }

        html.Append(" severity floor: <input type='number' name='minSeverity' min='0' max='5' value='")
            .Append(prefs.MinSeverity).Append("'/> seek grace ms: <input type='number' name='userSeekGraceMs' min='0' max='60000' value='")
            .Append(prefs.UserSeekGraceMs).Append("'/> ")
            .Append("<input type='submit' value='Save'/></form></fieldset>");
    }

    private void AppendActivitySection(StringBuilder html)
    {
        html.Append("<h2>Activity</h2>");
        var events = ActivityLog.Shared.Recent(50);
        if (events.Count == 0)
        {
            html.Append("<p class='muted'>No enforcement events recorded yet.</p>");
            return;
        }

        html.Append("<table><tr><th>Time (UTC)</th><th>Event</th><th>Session</th><th>Title</th><th>Position ms</th><th></th></tr>");
        foreach (var @event in events.Reverse())
        {
            html.Append("<tr><td>").Append(@event.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss"))
                .Append("</td><td>").Append(@event.EventType)
                .Append("</td><td>").Append(WebUtility.HtmlEncode(@event.SessionId))
                .Append("</td><td>").Append(WebUtility.HtmlEncode(@event.ItemTitle ?? "-"))
                .Append("</td><td>").Append(@event.PositionMs?.ToString() ?? "-")
                .Append("</td><td>").Append(@event.ReportOnly ? "<span class='warn'>report-only</span>" : "executed")
                .Append("</td></tr>");
        }

        html.Append("</table>");
    }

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
