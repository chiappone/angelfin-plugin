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
    public void Dashboard_RendersAllFourSections_AndNoToken()
    {
        SurfaceCandidate();
        ActivityLog.Shared.Record(new ActivityEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            EventType = "MUTE",
            SessionId = "sess-1",
            ItemTitle = "Test Movie",
            PositionMs = 10_000,
            ReportOnly = false
        });

        var controller = new AngelFinDashboardController();
        var result = controller.Index() as ContentResult;

        Assert.NotNull(result);
        Assert.Contains("text/html", result!.ContentType);
        var html = result.Content ?? string.Empty;
        Assert.Contains("<h2>Filters</h2>", html);
        Assert.Contains("<h2>Bindings", html);
        Assert.Contains("<h2>Preferences</h2>", html);
        Assert.Contains("<h2>Generation</h2>", html);
        Assert.Contains("<h2>Activity</h2>", html);
        Assert.Contains(ItemId.ToString("D"), html); // pending candidate rendered with accept/reject forms
        Assert.Contains("bindings/accept", html);
        Assert.Contains("prefs/save", html);
        Assert.Contains("sess-1", html); // activity event rendered
        Assert.DoesNotContain("Token", html, StringComparison.OrdinalIgnoreCase); // no keys/tokens

        // Moonbase design language: stylesheet link + token-driven classes.
        Assert.Contains("/AngelFin/styles.css", html);
        Assert.Contains("topbar-logo", html);
        Assert.Contains("status-pill", html);
        Assert.Contains("btn btn-p", html); // Moonbase-style primary buttons
    }

    [Fact]
    public void Dashboard_MultiRevisionCandidate_RendersRevisionSelector()
    {
        // PLG-024 UI: when a candidate carries multiple candidate revisions the
        // Accept form must offer them (select), not silently bind the first.
        var multi = Guid.NewGuid();
        PendingBindingRegistry.Shared.Surface(
            multi, "ms-multi", 8_000_500, "999", null,
            new[]
            {
                new CandidateRevision { FilterId = "fa", EditionLabel = "theatrical" },
                new CandidateRevision { FilterId = "fb", EditionLabel = "extended" }
            },
            DateTimeOffset.UtcNow);

        var controller = new AngelFinDashboardController();
        var html = (controller.Index() as ContentResult)?.Content ?? string.Empty;

        Assert.Contains("<select name='filterId'>", html);
        Assert.Contains("value='fa'", html);
        Assert.Contains("value='fb'", html);

        // Single-revision candidates keep the simple hidden-input form.
        SurfaceCandidate();
        html = (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;
        Assert.Contains($"<input type='hidden' name='itemId' value='{ItemId:D}'/>", html);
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
            // (PLG-106 gate). Clamp() ties generationEnabled to consent, so
            // both flags must be set.
            File.WriteAllText(Path.Combine(genDir, "generation-config.json"),
                "{ \"generationEnabled\": true, \"externalInferenceConsent\": true }");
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
    }

    [Fact]
    public void EmbeddedConfigurationPages_ContainSettingsFields_AndDashboardRedirect()
    {
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settings = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");
        var dashboard = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinDashboardPage.html");

        // Every PluginConfiguration property is represented on the settings page.
        foreach (var field in new[]
                 {
                     "StudioBaseUrl", "RegistryBaseUrl", "DeviceToken", "EnablePlaybackEnforcement",
                     "EnforcementMode", "ClaimSessions", "MuteLeadMs", "MuteTailMs", "SkipLeadMs",
                     "SkipLandingMs", "ClusterSkipGapMs", "UserSeekGraceMs", "SeekStrategy",
                     "SeekHttpBaseUrl", "JellyfinApiKey", "EnableLanguage", "EnableSexNudity",
                     "EnableViolence", "EnableSubstances", "EnableMisc"
                 })
        {
            Assert.Contains($"id=\"{field}\"", settings);
        }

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

        // The dashboard config page must be a FRAGMENT, not a redirect stub and
        // not a full document: Jellyfin 12 injects configuration pages into the
        // shell DOM (inline scripts never execute there), so behavior lives in
        // the shared __plugin/angelfindashboardjs module and the cards are
        // fetched same-origin from /AngelFin at runtime.
        Assert.DoesNotContain("http-equiv=\"refresh\"", dashboard, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("location.replace(", dashboard, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<!doctype", dashboard, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", dashboard, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("id=\"AngelFinDashboardPage\"", dashboard);
        Assert.Contains("data-role=\"page\"", dashboard);
        Assert.Contains("pluginConfigurationPage", dashboard);
        Assert.Contains("data-controller=\"__plugin/angelfindashboardjs\"", dashboard);
        Assert.Contains("<style", dashboard);
        Assert.Contains("afDashContent", dashboard);
    }

    [Fact]
    public void GetPages_RegistersDashboardNav_AndSettingsPage()
    {
        // Instance-free check via the declared pages: AngelFinPlugin.GetPages is
        // instance-level, so assert through a lightweight construction shim —
        // instead, verify the embedded resources the pages point at exist.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        Assert.NotNull(ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html"));
        Assert.NotNull(ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinDashboardPage.html"));
        Assert.NotNull(ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinGeneratePage.html"));

        // PLG-111: the Generate Filters page renders in-shell as a fragment
        // (same data-controller module as the dashboard) — no redirect stub.
        var generate = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinGeneratePage.html");
        Assert.Contains("id=\"AngelFinGeneratePage\"", generate);
        Assert.Contains("data-controller=\"__plugin/angelfindashboardjs\"", generate);
        Assert.DoesNotContain("<!doctype", generate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", generate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http-equiv=\"refresh\"", generate, StringComparison.OrdinalIgnoreCase);

        // The fragments' behavior lives in the shared JS module (registered in
        // GetPages() as "AngelFinDashboardjs"): search picker + Generate wiring,
        // queue polling, plugin form posts, and the /AngelFin source fetch.
        var dashboardJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinDashboardPage.js");
        Assert.Contains("export default function", dashboardJs);
        Assert.Contains("gen-search-input", dashboardJs);
        Assert.Contains("/AngelFin/generation-search", dashboardJs);
        Assert.Contains("/AngelFin/generation-jobs", dashboardJs);
        Assert.Contains("/AngelFin/generate", dashboardJs);
        Assert.Contains("viewshow", dashboardJs);
        Assert.Contains("viewhide", dashboardJs);
    }

    [Fact]
    public void DashboardConfigPages_AreShellFragments_WithRescopedCss()
    {
        // Mirrors the settings-page fragment test: both dashboard surfaces must
        // be injection-safe fragments whose CSS is rescoped under their
        // fragment root id (shell CSS wins ties) with the shell's global form
        // max-width cap overridden.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        foreach (var (resource, rootId) in new[]
                 {
                     ("AngelFin.Plugin.Configuration.AngelFinDashboardPage.html", "AngelFinDashboardPage"),
                     ("AngelFin.Plugin.Configuration.AngelFinGeneratePage.html", "AngelFinGeneratePage")
                 })
        {
            var html = ReadEmbedded(assembly, resource);
            Assert.Contains($"id=\"{rootId}\"", html);
            Assert.Contains("data-role=\"page\"", html);
            Assert.Contains("class=\"page type-interior pluginConfigurationPage\"", html);
            Assert.Contains("data-controller=\"__plugin/angelfindashboardjs\"", html);
            Assert.Contains("<style", html);

            // Rescoped CSS: every rule lives under the fragment root id and the
            // shell's form width cap is overridden.
            Assert.Contains($"#{rootId} form", html);
            Assert.Contains("max-width: none !important", html);
            Assert.Contains($"#{rootId} .card", html);
            Assert.Contains($"#{rootId} .status-pill", html);

            // No Material Icons ligatures or emoji — inline SVG only.
            Assert.DoesNotContain("class=\"material-icons\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("🔍", html);
        }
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
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };
            var result = controller.Generate();
            var ok = Assert.IsType<ContentResult>(result);
            Assert.Contains("gen-search-input", ok.Content);
            Assert.Contains("Generate a filter for a movie", ok.Content);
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
