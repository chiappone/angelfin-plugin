using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Registry;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Dashboard "Browse Community" (public registry filter search): the
/// /AngelFin/community/browse proxy — camelCase same-origin JSON for the
/// dashboard JS, disclosed failure outcomes, no credential echo — and the
/// underlying JellyfinCommunityDraftClient.SearchAsync public-request shape.
/// </summary>
public sealed class CommunityBrowseControllerTests : IDisposable
{
    private const string Envelope = """
        {"items":[{"filterId":"flt-1","work":{"tmdbId":550,"title":"Fight Club","year":1999},"edition":{"name":"theatrical","runtimeMs":8160000},"coverage":{"language":"complete","sexNudity":"partial","violence":"complete","substances":"complete","misc":"notAnalyzed"},"counts":{"mute":12,"skip":3},"revisionCount":4,"latestRevisionId":"rev-9","createdAt":"2026-12-01T10:00:00Z"}],"total":57,"page":2,"pageSize":20}
        """;

    private readonly StubCommunityHandler _handler = new();

    public void Dispose()
    {
        AngelFinRuntime.CommunityDraftClientFactory = null;
    }

    /// <summary>Client built exactly like the live factory: default credential header attached, so the browse request must suppress it.</summary>
    private JellyfinCommunityDraftClient NewClient()
    {
        var http = new HttpClient(_handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-credential" });
        return new JellyfinCommunityDraftClient(http);
    }

    // ---- endpoint: happy path ----

    [Fact]
    public async Task Browse_HappyPath_ParsesRegistryEnvelope_IntoCamelCaseJson()
    {
        _handler.Responder = _ => (HttpStatusCode.OK, Envelope);
        AngelFinRuntime.CommunityDraftClientFactory = () => NewClient();

        var result = await new AngelFinCommunityController().Browse("fight", 2);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        // Hand-picked camelCase fields — PascalCase DTO serialization would
        // break the dashboard JS.
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"filterId\":\"flt-1\"", json);
        Assert.Contains("\"title\":\"Fight Club\"", json);
        Assert.Contains("\"year\":1999", json);
        Assert.Contains("\"editionName\":\"theatrical\"", json);
        Assert.Contains("\"runtimeMs\":8160000", json);
        Assert.Contains("\"muteCount\":12", json);
        Assert.Contains("\"skipCount\":3", json);
        Assert.Contains("\"revisionCount\":4", json);
        Assert.Contains("\"latestRevisionId\":\"rev-9\"", json);
        Assert.Contains("\"createdAt\":\"2026-12-01T10:00:00Z\"", json);
        // Coverage: the 5 schema-v1 category strings, canonical order.
        Assert.Contains("\"coverage\":[\"complete\",\"partial\",\"complete\",\"complete\",\"notAnalyzed\"]", json);
        Assert.Contains("\"total\":57", json);
        Assert.Contains("\"page\":2", json);
        Assert.Contains("\"pageSize\":20", json);

        // PUBLIC endpoint: the registry credential must never ride the request.
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("/api/registry/v1/filters?page=2&pageSize=20&q=fight", request.Path);
        Assert.Null(request.Authorization);
    }

    [Fact]
    public async Task Browse_EmptyQuery_OmitsQParameter()
    {
        _handler.Responder = _ => (HttpStatusCode.OK, """{"items":[],"total":0,"page":1,"pageSize":20}""");
        AngelFinRuntime.CommunityDraftClientFactory = () => NewClient();

        var result = await new AngelFinCommunityController().Browse("   ", 1);

        Assert.IsType<OkObjectResult>(result);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("/api/registry/v1/filters?page=1&pageSize=20", request.Path);
    }

    // ---- endpoint: failure outcomes ----

    [Fact]
    public async Task Browse_UnconfiguredFactory_ReturnsOkFalseWithGuidance()
    {
        AngelFinRuntime.CommunityDraftClientFactory = null;

        var result = await new AngelFinCommunityController().Browse("anything", 1);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("not configured", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("credentials", json, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_handler.Requests); // local-only mode: zero outbound calls
    }

    [Fact]
    public async Task Browse_SearchError_ReturnsOkFalseWithDetail()
    {
        _handler.Responder = _ => (HttpStatusCode.InternalServerError,
            """{"error":{"code":"internal","message":"boom"}}""");
        AngelFinRuntime.CommunityDraftClientFactory = () => NewClient();

        var result = await new AngelFinCommunityController().Browse("x", 1);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("500", json);
        Assert.Contains("boom", json);
        // Failure detail never echoes the credential.
        Assert.DoesNotContain("secret-credential", json, StringComparison.OrdinalIgnoreCase);
    }

    // ---- core: page clamping ----

    [Fact]
    public async Task BrowseCore_ClampsPageToOne()
    {
        _handler.Responder = _ => (HttpStatusCode.OK, """{"items":[],"total":0,"page":1,"pageSize":20}""");

        var outcome = await new AngelFinCommunityController().BrowseCore("q", 0, client: NewClient());

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("/api/registry/v1/filters?page=1&pageSize=20&q=q", Assert.Single(_handler.Requests).Path);
    }

    // ---- dashboard card ----

    [Fact]
    public void Dashboard_Configured_RendersBrowseCard()
    {
        AngelFinRuntime.CommunityDraftClientFactory = () => null; // non-null factory = configured
        try
        {
            var html = (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

            Assert.Contains("<h2>Browse Community</h2>", html);
            Assert.Contains("id='afBrowseQ'", html);
            Assert.Contains("id='afBrowseGo'", html);
            Assert.Contains("id='afBrowseResults'", html);
            Assert.Contains("/AngelFin/community/browse", html);
            Assert.Contains("afBrowseInstall", html); // per-row install form id pattern
            Assert.Contains("action='/AngelFin/community/fetch'", html);
            // Install-by-ID paste row: a real form posting filterId, so the
            // standalone page works natively and the settings embed routes it
            // through its form interceptor with zero custom JS.
            Assert.Contains("af-browse-paste", html);
            Assert.Contains("id='afBrowsePasteId'", html);
            Assert.Contains("name='filterId'", html);
            Assert.DoesNotContain("Token", html, StringComparison.OrdinalIgnoreCase); // no credentials echoed
        }
        finally
        {
            AngelFinRuntime.CommunityDraftClientFactory = null;
        }
    }

    [Fact]
    public void Dashboard_NotConfigured_ShowsPlainNote()
    {
        AngelFinRuntime.CommunityDraftClientFactory = null;
        try
        {
            var html = (new AngelFinDashboardController().Index() as ContentResult)?.Content ?? string.Empty;

            Assert.Contains("<h2>Browse Community</h2>", html);
            Assert.Contains("not configured", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("id='afBrowseQ'", html);
        }
        finally
        {
            AngelFinRuntime.CommunityDraftClientFactory = null;
        }
    }

    [Fact]
    public void SettingsFragment_WiresBrowse_InBothSurfaces()
    {
        // The settings fragment embeds the dashboard HTML with scripts
        // stripped — the browse card must be re-wired (guarded, idempotent)
        // in the JS module, and the results-region CSS must exist on BOTH
        // surfaces so they stay in sync.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settings = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        // JS module: element-guarded wiring, same-origin fetch, install forms
        // via the existing interceptor, idempotent re-render guard, and the
        // Browse Community card routed into its own "browse" inner tab
        // (tab-bar order overview / filters / browse / generation).
        Assert.Contains("['overview', 'filters', 'browse', 'generation']", settingsJs);
        Assert.Contains("#afBrowseQ", settingsJs);
        Assert.Contains("/AngelFin/community/browse", settingsJs);
        Assert.Contains("/AngelFin/community/fetch", settingsJs);
        Assert.Contains("afBrowseInstall", settingsJs);
        Assert.Contains("data-browse-bound", settingsJs);
        Assert.Contains("Browse Community", settingsJs);

        // The flow-page interceptor imports the fetch result card in place.
        Assert.Contains("Deploy from Community", settingsJs);

        // Browse Install controls render inside AfCfgForm: a nested <form>
        // assigned via innerHTML is dropped by the HTML parser (the form
        // element pointer is already set), so the button became a submit
        // owned by AfCfgForm. The renderer must use a type='button' with
        // delegated click handling through the shared flow helper.
        Assert.DoesNotContain("<form class='inline' id='afBrowseInstall", settingsJs);
        Assert.Contains("class='btn btn-p af-browse-install'", settingsJs);
        Assert.Contains("data-filter-id=", settingsJs);
        Assert.Contains("postAngelFinFlow", settingsJs);
        Assert.Contains("postAngelFinFlow('/AngelFin/community/fetch'", settingsJs);
        Assert.Contains("bindBrowse(content, function () { reloadDashTabs(tab); })", settingsJs);

        // CSS sync: results-region and paste-row rules on both surfaces.
        var css = ReadEmbedded(assembly, "AngelFin.Plugin.Api.AngelFinDashboard.css");
        Assert.Contains("#afBrowseResults", css);
        Assert.Contains("#afBrowseResults", settings);
        Assert.Contains(".af-browse-paste", css);
        Assert.Contains("#AngelFinSettingsPage .af-embed .af-browse-paste", settings);
        Assert.DoesNotContain("<script", settings, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsJS_BrowseInstall_IsDelegatedButton_NotNestedForm()
    {
        // Regression: the settings shell wraps the dashboard embed in
        // <form id="AfCfgForm">. innerHTML parsing ignores a nested <form>
        // start tag, so the old per-row <form class='inline' id='afBrowseInstallN'>
        // produced no inner form — its submit button belonged to AfCfgForm and
        // clicking Install saved config instead of POSTing filterId. The JS
        // must render a type='button' and route the click through the shared
        // postAngelFinFlow helper with the browse tab's reload callback.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.DoesNotContain("<form class='inline' id='afBrowseInstall", settingsJs);
        Assert.DoesNotContain("action='/AngelFin/community/fetch'><", settingsJs);
        Assert.Contains("<button type='button' class='btn btn-p af-browse-install'", settingsJs);
        Assert.Contains("id='afBrowseInstall", settingsJs);
        Assert.Contains("data-filter-id='", settingsJs);
        Assert.Contains("ev.target.closest('.af-browse-install')", settingsJs);
        Assert.Contains("function postAngelFinFlow(action, formData, scope, reload)", settingsJs);
        Assert.Contains("postAngelFinFlow('/AngelFin/community/fetch', formData, scope, reload)", settingsJs);
        Assert.Contains("postAngelFinFlow(action, new FormData(form), scope, reload)", settingsJs);
        Assert.Contains("bindBrowse(content, function () { reloadDashTabs(tab); })", settingsJs);
    }

    [Fact]
    public void SettingsFragment_SaveBarHiddenOnSectionsWithoutMainSave()
    {
        // The footer Save bar writes PluginConfiguration only. On the
        // dashboard/generation/users sections every mutation posts elsewhere,
        // so the JS must hide the bar there instead of showing dead UI.
        var assembly = typeof(AngelFinDashboardController).Assembly;
        var settingsJs = ReadEmbedded(assembly, "AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("['connection', 'enforcement', 'timing', 'categories', 'advanced']", settingsJs);
        Assert.Contains("el('afSaveBar')", settingsJs);
    }

    private static string ReadEmbedded(System.Reflection.Assembly assembly, string resourcePath)
    {
        using var stream = assembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }
}
