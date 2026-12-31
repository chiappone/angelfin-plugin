using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>PLG-024/PLG-025: bindings REST handlers + dashboard HTML, against fakes.</summary>
public class AngelFinEndpointsTests : IDisposable
{
    private static readonly Guid ItemId = Guid.NewGuid();

    private readonly string _tempDir;
    private readonly string _bindingDir;
    private readonly string _prefsDir;
    private readonly JsonBindingStore _bindings;
    private readonly JsonUserPreferencesStore _prefs;

    public AngelFinEndpointsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _bindingDir = Path.Combine(_tempDir, "bindings");
        _prefsDir = Path.Combine(_tempDir, "prefs");
        _bindings = new JsonBindingStore(_bindingDir);
        _prefs = new JsonUserPreferencesStore(_prefsDir);
        PendingBindingRegistry.Shared.Reset();
        PendingBindingRegistry.Shared.Configure(true);
        AngelFinRuntime.BindingStore = _bindings;
        AngelFinRuntime.PreferencesStore = _prefs;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
    }

    public void Dispose()
    {
        PendingBindingRegistry.Shared.Reset();
        AngelFinRuntime.BindingStore = null;
        AngelFinRuntime.PreferencesStore = null;
        AngelFinRuntime.Filters = null;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private void SurfaceCandidate()
    {
        PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 7_200_500, "12345", null,
            new[]
            {
                new CandidateRevision { FilterId = "f1", RevisionId = "rev-1", EditionLabel = "theatrical", EditionRuntimeMs = 7_200_000 }
            },
            DateTimeOffset.UtcNow);
    }

    // ---- PLG-024: bindings endpoints ----

    [Fact]
    public void GetPending_ReturnsSurfacedCandidates()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.GetPending() as OkObjectResult;

        Assert.NotNull(result);
        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        Assert.Contains(ItemId.ToString("D"), json);
        Assert.Contains("f1", json);
    }

    [Fact]
    public void Accept_PersistsBinding_ViaBindingStore_AndClearsPending()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.AcceptCore(new AngelFinBindingsController.BindingDecisionRequest(ItemId, "f1"));

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains("accepted", ok.Value?.ToString() ?? string.Empty);
        Assert.Null(PendingBindingRegistry.Shared.Find(ItemId));

        var binding = _bindings.Get(ItemId, "ms-1");
        Assert.NotNull(binding);
        Assert.Equal("f1", binding!.FilterId);
        Assert.Equal(MatchOutcome.Unconfirmed, binding.MatchOutcome); // user-accepted despite mismatch
        Assert.Equal(7_200_000, binding.Edition?.RuntimeMs);
        Assert.Equal(7_200_500, binding.Edition?.ItemRuntimeMs);
        Assert.Equal("12345", binding.Edition?.TmdbId);
    }

    [Fact]
    public void Accept_PersistsDetectedTmdbId_SoBindingRevalidates()
    {
        // Regression: AcceptCore used to omit edition.tmdbId, so IsBindingValid's
        // tmdb comparison (null vs document work.tmdbId) made the accepted binding
        // look STALE on the very next session and enforcement stayed report-only.
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        Assert.IsType<OkObjectResult>(controller.AcceptCore(
            new AngelFinBindingsController.BindingDecisionRequest(ItemId, "f1")));

        var binding = _bindings.Get(ItemId, "ms-1");
        Assert.NotNull(binding);
        Assert.Equal("12345", binding!.Edition?.TmdbId);

        var document = new AngelFin.Plugin.Filters.FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "f1",
            RevisionId = "rev-1",
            Work = new AngelFin.Plugin.Filters.WorkInfo { TmdbId = 12345, Title = "Test Movie", Year = 2026 },
            Edition = new AngelFin.Plugin.Filters.EditionInfo { Name = "theatrical", RuntimeMs = 7_200_000 }
        };
        Assert.True(AngelFin.Plugin.Matching.EditionMatchService.IsBindingValid(
            binding, document, "12345", 7_200_500));
    }

    [Fact]
    public void Accept_UnknownItem_Returns404()
    {
        var controller = new AngelFinBindingsController();
        Assert.IsType<NotFoundObjectResult>(controller.AcceptCore(
            new AngelFinBindingsController.BindingDecisionRequest(Guid.NewGuid(), null)));
    }

    [Fact]
    public void Reject_RemembersRejection_SoCandidateIsNotReSurfaced()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.RejectCore(new AngelFinBindingsController.BindingDecisionRequest(ItemId, null));

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(PendingBindingRegistry.Shared.Find(ItemId));
        Assert.True(PendingBindingRegistry.Shared.IsRejected(ItemId, "ms-1"));

        // Same signature → not re-surfaced (stays report-only); new runtime → re-surfaced.
        Assert.Null(PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 7_200_500, "12345", null,
            new[] { new CandidateRevision { FilterId = "f1" } }, DateTimeOffset.UtcNow));
        Assert.NotNull(PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 9_000_000, "12345", null,
            new[] { new CandidateRevision { FilterId = "f1" } }, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async System.Threading.Tasks.Task AcceptFormPost_ParsesFormFields_AndPersistsBinding()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Form = new Microsoft.AspNetCore.Http.FormCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["itemId"] = ItemId.ToString("D"),
                ["filterId"] = "f1"
            });
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var result = await controller.Accept();

        Assert.IsType<OkObjectResult>(result);
        var saved = _bindings.LoadAll().Single(b => b.ItemGuid == ItemId);
        Assert.Equal("f1", saved.FilterId);
        Assert.Null(PendingBindingRegistry.Shared.Find(ItemId));
    }

    [Fact]
    public void Accept_MultipleRevisions_PersistsTheSelectedRevision()
    {
        // PLG-024: a candidate can carry several candidate revisions; accepting
        // with a specific filterId must bind THAT revision's edition metadata.
        var second = Guid.NewGuid();
        PendingBindingRegistry.Shared.Surface(
            second, "ms-2", 8_000_500, "999", null,
            new[]
            {
                new CandidateRevision { FilterId = "fa", RevisionId = "rev-a", EditionLabel = "theatrical", EditionRuntimeMs = 8_000_000 },
                new CandidateRevision { FilterId = "fb", RevisionId = "rev-b", EditionLabel = "extended", EditionRuntimeMs = 8_500_000 }
            },
            DateTimeOffset.UtcNow);

        var controller = new AngelFinBindingsController();
        var result = controller.AcceptCore(new AngelFinBindingsController.BindingDecisionRequest(second, "fb"));

        Assert.IsType<OkObjectResult>(result);
        var binding = _bindings.Get(second, "ms-2");
        Assert.NotNull(binding);
        Assert.Equal("fb", binding!.FilterId);
        Assert.Equal("rev-b", binding.RevisionId);
        Assert.Equal("extended", binding.Edition?.Label);
        Assert.Equal(8_500_000, binding.Edition?.RuntimeMs);
    }

    [Fact]
    public void Reject_UnknownItem_Returns404()
    {
        var controller = new AngelFinBindingsController();
        Assert.IsType<NotFoundObjectResult>(controller.RejectCore(
            new AngelFinBindingsController.BindingDecisionRequest(Guid.NewGuid(), null)));
    }

    // ---- PLG-025: dashboard ----

    [Fact]
    public void Dashboard_RendersFiltersAndGeneration_AndNoToken()
    {
        var controller = new AngelFinDashboardController();
        var result = controller.Index() as ContentResult;

        Assert.NotNull(result);
        Assert.Contains("text/html", result!.ContentType);
        var html = result.Content ?? string.Empty;
        Assert.Contains("<h2>Filters</h2>", html);
        Assert.Contains("<h2>Generation</h2>", html);
        // Bindings, preferences and activity were removed from the dashboard
        // (2026-12-14, user decision) — the cards must not render.
        Assert.DoesNotContain("<h2>Bindings", html);
        Assert.DoesNotContain("<h2>Preferences</h2>", html);
        Assert.DoesNotContain("<h2>Activity</h2>", html);
        Assert.DoesNotContain("bindings/accept", html);
        Assert.DoesNotContain("prefs/save", html);
        Assert.DoesNotContain("DeviceToken", html);
        Assert.DoesNotContain("JellyfinApiKey", html); // no credential fields/values in markup
        Assert.DoesNotContain("Authorization: Bearer", html); // header is built at request time, never embedded

        // Moonbase design language: topbar + token-driven classes (styles.css
        // is admin-only and no longer linked by the settings-shell HTML).
        Assert.DoesNotContain("/AngelFin/styles.css", html);
        Assert.Contains("topbar-logo", html);
        Assert.Contains("status-pill", html);
    }

    [Fact]
    public void Dashboard_GenerationSection_RendersPersistedJobs()
    {
        // PLG-100: Generation section reads the persisted job queue (jobs.json).
        var genDir = Path.Combine(Path.GetTempPath(), "af-gen-dash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(genDir);
        try
        {
            // Generation must be enabled or the queue refuses to enqueue
            // (PLG-106 gate).
            File.WriteAllText(Path.Combine(genDir, "generation-config.json"),
                "{ \"generationEnabled\": true }");
            var queue = new GenerationJobQueue(genDir, new GenerationConfigStore(genDir, _ => { }));
            queue.Enqueue(
                new GenerationJobRequest("abc123", null, new[] { "language" }),
                GenerationJobQueue.ComputeDedupeKey(
                    new GenerationJobRequest("abc123", null, new[] { "language" }), "fp"));
            AngelFinRuntime.GenerationDirectory = genDir;

            var html = (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

            Assert.Contains("<h2>Generation</h2>", html);
            Assert.Contains("abc123", html); // item id rendered
            Assert.Contains("queued", html);    // status pill
            Assert.Contains("not started", html); // stage progress (runner fills rows on start)
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = null;
            Directory.Delete(genDir, recursive: true);
        }
    }

    [Fact]
    public void StylesEndpoint_ServesMoonbaseTokenCss()
    {
        var controller = new AngelFinDashboardController();
        var result = controller.Styles() as ContentResult;

        Assert.NotNull(result);
        Assert.Contains("text/css", result!.ContentType);
        var css = result.Content ?? string.Empty;
        Assert.Contains("#0f1117", css); // Moonbase bg token
        Assert.Contains("#00a4dc", css); // Moonbase accent token
        Assert.Contains(".status-pill.ok", css);
        Assert.Contains(".btn-p", css);
        Assert.Contains(".pager{", css);
        Assert.Contains(".pager-info", css);
    }

    [Fact]
    public void SettingsJs_InShellPaging_InterceptsPagerLinks_AndPreservesJobsPageOnPoll()
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settings = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        // Pager clicks inside embedded dashboard tabs are intercepted (no
        // navigation out of the Jellyfin shell) with an idempotence guard on
        // the persistent embed scope.
        Assert.Contains("bindPager", settingsJs);
        Assert.Contains("data-pager-bound", settingsJs);
        Assert.Contains(".pager a.pager-prev, .pager a.pager-next", settingsJs);
        Assert.Contains("ev.preventDefault()", settingsJs);

        // The 15s queue poll preserves the live jobs page: reads the live
        // pager's data-page and fetches /AngelFin/generate?jobsPage=<live>.
        Assert.Contains("liveJobsPage", settingsJs);
        Assert.Contains("data-page", settingsJs);
        Assert.Contains("?jobsPage=", settingsJs);

        // Pager styling present in the settings fragment's embed scope.
        Assert.Contains(".af-embed .pager", settings);
        Assert.Contains(".af-embed .pager-info", settings);
    }

    [Fact]
    public void EmbeddedConfigurationPages_ContainSettingsFields_AndDashboardRedirect()
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settings = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        // Every PluginConfiguration property is represented on the settings page.
        foreach (var field in new[]
                 {
                     "DeviceToken", "EnablePlaybackEnforcement",
                     "EnforcementMode", "ClaimSessions", "MuteLeadMs", "MuteTailMs", "SkipLeadMs",
                     "SkipLandingMs", "ClusterSkipGapMs", "UserSeekGraceMs", "SeekStrategy",
                     "SeekHttpBaseUrl", "JellyfinApiKey", "EnableLanguage", "EnableSexNudity",
                     "EnableViolence", "EnableSubstances", "EnableMisc"
                 })
        {
            Assert.Contains($"id=\"{field}\"", settings);
        }

        // The Community registry URL is hardcoded to the production app — it is
        // NOT a configurable PluginConfiguration field anymore; the Connection
        // section shows it as a link and the test-connection button still works
        // with the device token.
        Assert.Null(typeof(global::AngelFin.Plugin.PluginConfiguration).GetProperty("RegistryBaseUrl"));
        Assert.DoesNotContain("id=\"RegistryBaseUrl\"", settings);
        Assert.DoesNotContain("RegistryBaseUrl", settingsJs);
        Assert.Contains("id=\"afCommunityUrl\"", settings);
        Assert.Contains(AngelFinPlugin.CommunityRegistryBaseUrl, settings);
        Assert.Contains("communityRegistryUrl", settingsJs);
        Assert.Contains("data-test-target=\"registry\"", settings);
        Assert.DoesNotContain("data-test-input=\"RegistryBaseUrl\"", settings);
        Assert.Contains("data-test-input=\"SeekHttpBaseUrl\"", settings);

        // The settings page must be a DASHBOARD FRAGMENT, not a full HTML document:
        // Jellyfin 12.x injects configuration pages into the dashboard shell via
        // innerHTML, so inline <script> never executes and a full document breaks
        // the shell (blank page). Behavior must live in the separate JS module.
        Assert.DoesNotContain("<!doctype", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("getPluginConfiguration", settings);
        Assert.DoesNotContain("updatePluginConfiguration", settings);
        Assert.Contains("data-role=\"page\"", settings);
        Assert.Contains("pluginConfigurationPage", settings);
        Assert.Contains("data-controller=\"__plugin/angelfinsettingsjs\"", settings);
        Assert.Contains("<style", settings);
        Assert.Contains("<form id=\"AfCfgForm\"", settings);

        // Icons must be inline SVG — Material Icons ligature text / emoji glyphs
        // render as raw broken text inside the Jellyfin dashboard shell.
        Assert.Contains("<svg", settings);
        Assert.DoesNotContain("class=\"nav-icon\"> plug", settings);
        Assert.DoesNotContain("🔍", settings);

        // Save starts disabled until dirty tracking detects a change.
        Assert.Contains("id=\"afSaveBtn\" disabled", settings);

        // Users section: nav item, per-user card container, dedicated save bar.
        Assert.Contains("data-section=\"users\"", settings);
        Assert.Contains("id=\"afSec-users\"", settings);
        Assert.Contains("id=\"afUsersContainer\"", settings);
        Assert.Contains("id=\"afUsersSaveBtn\" disabled", settings);
        Assert.Contains("af-user-tag", settings); // per-user collapsible card styling

        // The JS module carries the config round-trip logic and lifecycle hook.
        Assert.Contains("getPluginConfiguration", settingsJs);
        Assert.Contains("updatePluginConfiguration", settingsJs);
        Assert.Contains(AngelFinPlugin.PluginGuid, settingsJs);
        Assert.Contains("viewshow", settingsJs);
        Assert.Contains("export default function", settingsJs);

        // Users section behavior: user list, per-user prefs read, per-user save via
        // the shared prefs/save form endpoint, collapse-first cards.
        Assert.Contains("/AngelFin/users", settingsJs);
        Assert.Contains("/AngelFin/prefs/", settingsJs);
        Assert.Contains("/AngelFin/prefs/save", settingsJs);
        Assert.Contains("data-u-mode", settingsJs);
        Assert.Contains("details", settingsJs);

        // Merged Dashboard + Generate sections: the former standalone menu items
        // are now nav sections of the settings page. The Dashboard section is
        // split into INNER TABS (overview / filters / browse / generation)
        // whose containers are filled by the JS module at runtime,
        // so the fragment carries the tab bar and the loading shells, not the
        // cards.
        Assert.Contains("data-section=\"dashboard\"", settings);
        Assert.Contains("id=\"afSec-dashboard\"", settings);
        Assert.Contains("id=\"afDashPills\"", settings);
        Assert.Contains("id=\"afDashContent\"", settings);
        Assert.Contains("data-section=\"generation\"", settings);
        Assert.DoesNotContain("afSec-generate", settings); // merged into the Dashboard tabs
        Assert.Contains("id=\"afGenEmbed\"", settings);
        // Connection section is FIRST in the nav and active by default: the
        // page fail-closes onto Connection until the registry probe passes.
        Assert.True(settings.IndexOf("data-section=\"connection\"", StringComparison.Ordinal)
            < settings.IndexOf("data-section=\"dashboard\"", StringComparison.Ordinal),
            "connection nav entry must precede dashboard");
        Assert.Contains("data-section=\"connection\" class=\"active\"", settings);
        Assert.DoesNotContain("data-section=\"dashboard\" class=\"active\"", settings);

        // Sign-up guidance + connection gate live in the Connection section;
        // the JS fail-closes every other nav entry until the probe passes.
        Assert.Contains("af-signup-steps", settings);
        Assert.Contains("device token", settings);
        Assert.Contains("id=\"afConnGate\"", settings);
        Assert.Contains("checkConnectionGate", settingsJs);
        Assert.Contains("applyConnectionGate", settingsJs);
        Assert.Contains("btn.disabled", settingsJs); // locked nav entries are real disabled buttons
        Assert.Contains("afNav button:disabled", settings); // locked nav styling

        // Dashboard inner tab bar: same nav-button idiom (inline SVG icons, no
        // icon-font ligatures), one tab per sub-page. Tab-bar order:
        // overview / filters / browse / generation.
        Assert.Contains("id=\"afDashTabs\"", settings);
        foreach (var tab in new[] { "overview", "filters", "browse", "generation" })
        {
            Assert.Contains($"data-tab=\"{tab}\"", settings);
            Assert.Contains($"id=\"afTab-{tab}\"", settings);
            Assert.Contains($"data-tab-panel=\"{tab}\"", settings);
        }
        // The Browse tab sits between Filters and Generation.
        Assert.True(settings.IndexOf("data-tab=\"filters\"", StringComparison.Ordinal)
            < settings.IndexOf("data-tab=\"browse\"", StringComparison.Ordinal), "filters tab must precede browse");
        Assert.True(settings.IndexOf("data-tab=\"browse\"", StringComparison.Ordinal)
            < settings.IndexOf("data-tab=\"generation\"", StringComparison.Ordinal), "browse tab must precede generation");

        // The Generation tab hosts the generation card (movie picker + job
        // queue) — no separate Generate Filters section or gen tab bar.
        Assert.DoesNotContain("afGenTabs", settings);
        Assert.DoesNotContain("afGenHead", settings);
        Assert.DoesNotContain("afGenTab-pick", settings);
        Assert.DoesNotContain("afGenTab-queue", settings);
        Assert.Contains("data-tab=\"overview\" class=\"active\"", settings); // overview first/active by default
        Assert.DoesNotContain("material-icons", settings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tab-icon\"><svg", settings); // tab icons are inline SVG
    }

    [Fact]
    public void GetPages_RegistersSettingsPageOnly_AfterDashboardMerge()
    {
        // GetPages is instance-level but touches no instance state; build the
        // type without running its constructor (which needs server services).
        var plugin = (AngelFinPlugin)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(AngelFinPlugin));
        var pages = plugin.GetPages().ToList();

        // User decision (menu consolidation): exactly ONE menu page — AngelFin
        // Settings — plus its behavior module. The AngelFin Dashboard,
        // Generate Filters and their shared JS entries are gone.
        Assert.Equal(2, pages.Count());
        Assert.Equal(
            new[] { "AngelFinSettings", "angelfinsettingsjs" },
            pages.Select(p => p.Name).ToArray());
        var settingsPage = pages.Single(p => p.Name == "AngelFinSettings");
        Assert.True(settingsPage.EnableInMainMenu);
        Assert.Equal(typeof(AngelFinPlugin).Namespace + ".Configuration.AngelFinSettingsPage.html",
            settingsPage.EmbeddedResourcePath);
        Assert.DoesNotContain(pages, p => p.Name == "AngelFinDashboard");
        Assert.DoesNotContain(pages, p => p.Name == "AngelFinDashboardjs");
        Assert.DoesNotContain(pages, p => p.Name == "AngelFinGenerate");

        var assembly = typeof(AngelFinDashboardController).Assembly;
        Assert.NotNull(ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html"));
        Assert.NotNull(ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js"));

        // The retired fragments and their controller module are gone entirely.
        Assert.Null(assembly.GetManifestResourceStream("AngelFin.Plugin.Configuration.AngelFinDashboardPage.html"));
        Assert.Null(assembly.GetManifestResourceStream("AngelFin.Plugin.Configuration.AngelFinGeneratePage.html"));
        Assert.Null(assembly.GetManifestResourceStream("AngelFin.Plugin.Configuration.AngelFinDashboardPage.js"));

        // The settings JS module absorbed the dashboard controller's behavior:
        // card fetch + strip, movie picker wiring, queue polling, plugin form
        // posts, and lifecycle cleanup.
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");
        Assert.Contains("export default function", settingsJs);
        Assert.Contains("gen-search-input", settingsJs);
        Assert.Contains("/AngelFin/generation-search", settingsJs);
        Assert.Contains("/AngelFin/generation-jobs", settingsJs);
        Assert.Contains("/AngelFin/generate", settingsJs);
        Assert.Contains("AF_QUEUE_POLL_MS", settingsJs);
        Assert.Contains("viewshow", settingsJs);
        Assert.Contains("viewhide", settingsJs);
        Assert.Contains("stopPolling", settingsJs);

        // Dashboard inner tabs: each /AngelFin card lands in its tab's
        // container, lazy-loaded on first activation from one cached
        // document; reactivating a tab shows the cached nodes.
        Assert.Contains("AF_DASH_TABS", settingsJs);
        Assert.Contains("/AngelFin", settingsJs); // the dashboard tab fetch source
        Assert.Contains("selectDashTab", settingsJs);
        Assert.Contains("renderDashTab", settingsJs);
        Assert.Contains("bindDashTabs", settingsJs);
        Assert.Contains("data-loaded", settingsJs);   // per-tab lazy-load marker
        Assert.Contains("data-loading", settingsJs);  // in-flight guard
        Assert.Contains("reloadDashTabs", settingsJs); // in-tab form posts re-render the tabs
        Assert.Contains("dashTabOfCard", settingsJs);  // card → tab routing

        // Generation tab: the /AngelFin generation card (movie picker + job
        // queue) renders inside the Generation tab from the cached dashboard
        // document; the queue poll refreshes the queue part and never the
        // picker. No separate gen tab bar remains.
        Assert.Contains("AF_GEN_URL", settingsJs);
        Assert.Contains("/AngelFin/generate", settingsJs); // the queue-poll fetch source
        Assert.Contains("afGenEmbed", settingsJs);         // the Generation tab's embed
        Assert.Contains("generation", settingsJs);         // tab routing includes generation
        Assert.DoesNotContain("selectGenTab", settingsJs);
        Assert.DoesNotContain("splitGenerationCard", settingsJs);
        Assert.DoesNotContain("AF_GEN_TABS", settingsJs);
    }

    [Fact]
    public void SettingsFragment_CarriesMergedDashboardCss_RescopedToSettingsPalette()
    {
        // The merged dashboard/generate card markup arrives from /AngelFin at
        // runtime; the settings fragment must style it natively: rescoped
        // selectors under the fragment root id, the settings palette tokens,
        // and the shell's form max-width cap override — no dashboard-shell
        // surface tokens left behind.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settings = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        Assert.Contains(".af-embed .card", settings);
        Assert.Contains(".af-embed .card-hd", settings);
        Assert.Contains(".af-embed .status-pill", settings);
        Assert.Contains(".af-dash-pills", settings);
        Assert.Contains(".af-embed .btn-danger", settings);
        Assert.Contains(".af-embed .gen-search", settings);
        Assert.Contains("#gen-search-results", settings);
        Assert.Contains("max-width: none !important", settings);

        // Dashboard inner tab bar styles are scoped under the fragment root id
        // (shell CSS wins specificity ties otherwise), and the Overview
        // compact summary reuses the cards' own header markup.
        Assert.Contains("#AngelFinSettingsPage #afDashTabs", settings);
        Assert.Contains("#AngelFinSettingsPage .af-dash-tab", settings);
        Assert.Contains("#AngelFinSettingsPage .af-dash-summary .card-hd", settings);

        // No doctype / inline script (injected-fragment rules), no Material
        // Icons ligatures or emoji — inline SVG only.
        Assert.DoesNotContain("<!doctype", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("class=\"material-icons\"", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("🔍", settings);
    }

    [Fact]
    public void GeneratePage_RendersPickerGenerationCard()
    {
        // The picker only renders when a generation directory exists; point
        // the runtime at a temp dir for this test and restore afterwards.
        var prevDir = AngelFinRuntime.GenerationDirectory;
        var tempDir = System.IO.Directory.CreateTempSubdirectory("af-gen-test").FullName;
        AngelFinRuntime.GenerationDirectory = tempDir;
        try
        {
            var controller = new AngelFinDashboardController
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                    {
                        User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                            new[]
                            {
                                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin"),
                                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Administrator")
                            }, "test"))
                    }
                }
            };
            var result = controller.Generate();
            var ok = Assert.IsType<ContentResult>(result);
            Assert.Contains("gen-search-input", ok.Content);
            Assert.Contains("Generate a filter for a movie or series", ok.Content);
            Assert.Contains("<h2>Generation</h2>", ok.Content);
        }
        finally
        {
            AngelFinRuntime.GenerationDirectory = prevDir;
            System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string ReadEmbedded(System.Reflection.Assembly assembly, string resourcePath)
    {
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void PrefsSave_PersistsUserPreferencesFile()
    {
        var controller = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var result = controller.SavePreferences(new AngelFinDashboardController.PreferencesForm
        {
            UserId = "user-x",
            Mode = "report-only",
            Language = "on",
            SexNudity = "on",
            Violence = "on",
            Substances = "on",
            Misc = null,
            MinSeverity = "3",
            UserSeekGraceMs = "20000"
        });

        Assert.IsType<RedirectResult>(result);
        var saved = _prefs.Get("user-x");
        Assert.Equal(AngelFin.Plugin.Preferences.FilterMode.ReportOnly, saved.Mode);
        Assert.False(saved.Categories["misc"]);
        Assert.True(saved.Categories["substances"]);
        Assert.Equal(3, saved.MinSeverity);
        Assert.Equal(20_000, saved.UserSeekGraceMs);
        Assert.True(File.Exists(Path.Combine(_prefsDir, "users", "user-x.json")));
    }

    [Fact]
    public void UsersEndpoint_ReturnsEmptyList_WithoutUserManager()
    {
        var controller = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var result = controller.GetUsers() as OkObjectResult;

        Assert.NotNull(result);
        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        Assert.Equal("[]", json);
    }

    [Fact]
    public void PrefsRead_ReturnsInheritDefaults_ForUntouchedUser()
    {
        var controller = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var result = controller.GetUserPreferences("untouched-user") as OkObjectResult;

        Assert.NotNull(result);
        var dto = Assert.IsType<AngelFinDashboardController.UserPreferencesDto>(result!.Value);
        Assert.False(dto.Customized); // no file written for an untouched user
        Assert.Null(dto.Preferences.Mode); // inherit the server default
    }

    [Fact]
    public void PrefsReadRoundTrip_ReflectsSavedOverrides()
    {
        var save = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        save.SavePreferences(new AngelFinDashboardController.PreferencesForm
        {
            UserId = "user-rt",
            Mode = "report-only",
            Language = "on",
            SexNudity = "on",
            Violence = "on",
            Substances = "on",
            Misc = "on",
            MinSeverity = "2",
            OvrViolence = "mute"
        });

        var read = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var result = read.GetUserPreferences("user-rt") as OkObjectResult;

        Assert.NotNull(result);
        var dto = Assert.IsType<AngelFinDashboardController.UserPreferencesDto>(result!.Value);
        Assert.True(dto.Customized);
        Assert.Equal(AngelFin.Plugin.Preferences.FilterMode.ReportOnly, dto.Preferences.Mode);
        Assert.Equal(2, dto.Preferences.MinSeverity);
        Assert.Equal("mute", dto.Preferences.ActionOverrides["violence"]);
        Assert.False(dto.Preferences.ActionOverrides.ContainsKey("language")); // default clears overrides

        // And a subsequent default override clears the key again.
        save.SavePreferences(new AngelFinDashboardController.PreferencesForm
        {
            UserId = "user-rt",
            Mode = "report-only",
            OvrViolence = "default"
        });
        Assert.False(_prefs.Get("user-rt").ActionOverrides.ContainsKey("violence"));
    }

    [Fact]
    public void PrefsRead_MissingUserId_ReturnsBadRequest()
    {
        var controller = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        Assert.IsType<BadRequestObjectResult>(controller.GetUserPreferences(" "));
    }
}
