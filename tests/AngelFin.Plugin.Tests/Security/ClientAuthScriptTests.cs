using System;
using System.IO;
using System.Reflection;
using AngelFin.Plugin.Api;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AngelFin.Plugin.Tests.Security;

/// <summary>
/// Client-side auth wiring: scripted requests carry the Jellyfin Authorization
/// header obtained at request time from the web client's API client (never a
/// token in a URL, markup, log or plugin storage); native form posts are
/// converted to scripted requests, including confirm/result/publish-as-new.
/// </summary>
public sealed class ClientAuthScriptTests
{
    private static readonly Assembly PluginAssembly = typeof(AngelFinDashboardController).Assembly;

    private static string ReadEmbedded(string resourcePath)
    {
        using var stream = PluginAssembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static string RenderDashboardHtml()
    {
        // No HttpContext on direct controller calls preserves existing unit-test
        // rendering; the real HTTP path is covered by RouteAuthorizationTests.
        var result = new AngelFinDashboardController().Index() as ContentResult;
        Assert.NotNull(result);
        return result!.Content ?? string.Empty;
    }

    [Fact]
    public void SettingsJs_UsesApiClientAuthHeader_ForScriptedRequests_AndNeverNativeFetch()
    {
        var js = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("getAuthorizationHeader", js);
        Assert.Contains("accessToken", js);
        Assert.Contains("headers.set('Authorization', auth)", js);
        Assert.Contains("afAngelFinFetch('/AngelFin", js);
        Assert.DoesNotContain("window.fetch(", js);
        Assert.DoesNotContain("localStorage", js);
        Assert.DoesNotContain("sessionStorage", js);
        Assert.DoesNotContain("Authorization: Bearer", js);
        Assert.DoesNotContain("api_key=", js);
        Assert.DoesNotContain("token=", js);

        // Server-rendered pages no longer carry standalone inline scripts; the
        // settings module owns every scripted behavior (including forms).
        Assert.DoesNotContain("<script", ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html"), StringComparison.OrdinalIgnoreCase);

        // Every form post/flow uses the scripted helper (including publish).
        Assert.Contains("postAngelFinFlow(action, new FormData(form), scope, reload)", js);
        Assert.Contains("if (confirmMsg && !window.confirm(confirmMsg)) return;", js);
        Assert.Contains("afAngelFinFetch(action, { method: 'POST', body: formData })", js);
        // Result/confirmation cards are imported for publish/publish-as-new too.
        Assert.Contains("card.querySelector('.card-hd h2')", js);
    }

    [Fact]
    public void DashboardHtml_HasNoStandaloneScriptsOrStylesheetLink_AndNoTokenMaterial()
    {
        var html = RenderDashboardHtml();

        // Standalone-only markup/scripts were removed; the settings page JS
        // drives every card via scripted requests with the ApiClient header.
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("afAngelFinAuthHeader", html);
        Assert.DoesNotContain("/AngelFin/styles.css", html);
        Assert.DoesNotContain("Open AngelFin from the Jellyfin dashboard", html);
        Assert.DoesNotContain("sk-", html);
        Assert.DoesNotContain("DeviceToken", html);
        // Overview pills are harvested from this topbar by the settings JS.
        Assert.Contains("topbar-logo", html);
        Assert.Contains("status-pill", html);
    }

    [Fact]
    public void PublishResultAndConfirmPages_HaveNoStandaloneScripts_FormsRemain()
    {
        var outcome = new CommunityPublishOutcome(
            false, "prior chain missing", CanPublishNewAfter404: true, PriorChainId: "flt-existing");
        var result = new AngelFinCommunityController()
            .CommunityResultPage("Publish to Community", false, outcome.Detail, outcome, "job-1");
        var resultHtml = Assert.IsType<ContentResult>(result).Content ?? string.Empty;

        Assert.DoesNotContain("<script", resultHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/AngelFin/styles.css", resultHtml);
        Assert.Contains("data-confirm='", resultHtml);
        Assert.Contains("action='/AngelFin/community/publish'", resultHtml);
        Assert.Contains("Publish as new chain", resultHtml);
        Assert.DoesNotContain("sk-", resultHtml);

        var confirm = typeof(AngelFinCommunityController)
            .GetMethod("CommunityConfirmPage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var job = new AngelFin.Plugin.Generation.Runner.GenerationJob(
            "job-1", "item-1", null, Array.Empty<string>(), "dedupe",
            AngelFin.Plugin.Generation.Runner.GenerationJobStatus.Completed,
            DateTimeOffset.UtcNow, null, Array.Empty<AngelFin.Plugin.Generation.Runner.GenerationStageState>(), null);
        var confirmResult = (IActionResult)confirm.Invoke(
            new AngelFinCommunityController(), new object[] { job, "draft summary", "job-1", "revision", "flt-existing" })!;
        var confirmHtml = Assert.IsType<ContentResult>(confirmResult).Content ?? string.Empty;

        Assert.DoesNotContain("<script", confirmHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("action='/AngelFin/community/publish'", confirmHtml);
        Assert.Contains("Approve &amp; publish", confirmHtml);
        Assert.DoesNotContain("sk-", confirmHtml);
    }
}
