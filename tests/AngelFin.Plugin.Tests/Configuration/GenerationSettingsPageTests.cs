using System;
using System.Reflection;

namespace AngelFin.Plugin.Tests.Configuration;

/// <summary>PLG-108 / issue #44: the Generation section of the settings config
/// page must expose the full generation-config surface and wire it to the
/// generation-config endpoints (NOT PluginConfiguration — generation settings
/// live in their own store). Follows the fragment assertions in
/// Api/AngelFinEndpointsTests.</summary>
public class GenerationSettingsPageTests
{
    private static readonly Assembly PluginAssembly = typeof(AngelFin.Plugin.Api.AngelFinDashboardController).Assembly;

    private static string ReadEmbedded(string resourcePath)
    {
        using var stream = PluginAssembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void GenerationSection_HasNavEntry_AndAllConfigFields()
    {
        var settings = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        // Sidebar tab + section card follow the existing data-section pattern.
        Assert.Contains("data-section=\"generation\"", settings);
        Assert.Contains("id=\"afSec-generation\"", settings);

        // Every generation-config field the backend accepts has an input.
        foreach (var field in new[]
                 {
                     "GenerationEnabled", "LlmEndpointUrl", "LlmProvider", "LlmApiKey", "LlmModel",
                     "LlmModelAutoDetect", "VisionConfirmEnabled", "VisionSweepEnabled",
                     "SubtitleFallbackEnabled"
                 })
        {
            Assert.Contains($"id=\"{field}\"", settings);
        }

        // Category scope mirrors GenerationConfig.DefaultCategoryScope keys.
        foreach (var category in new[] { "language", "sexNudity", "violence", "substances", "misc" })
        {
            Assert.Contains($"data-gen-scope=\"{category}\"", settings);
        }

        // Model auto-detect probe button + status + detected-model list + ready status.
        Assert.Contains("id=\"afGenProbeBtn\"", settings);
        Assert.Contains("id=\"afGenProbeStatus\"", settings);
        Assert.Contains("id=\"afGenModels\"", settings);
        Assert.Contains("id=\"afGenReady\"", settings);

        // Section save bar (Users-section pattern), disabled until dirty.
        Assert.Contains("id=\"afGenSaveBtn\" disabled", settings);
        Assert.Contains("id=\"AfGenStatus\"", settings);

        // Disclosure callout (Connection section) and auto-publish flow copy.
        Assert.Contains("callout-lead\">Disclosure:", settings);
        Assert.Contains("published automatically", settings);

        // The consent checkbox was removed — it must not come back.
        Assert.DoesNotContain("ExternalInferenceConsent", settings);
    }

    [Fact]
    public void GenerationSection_StaysDashboardFragment()
    {
        var settings = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        // Injection rules: no doctype, no inline script even after the new section.
        Assert.DoesNotContain("<!doctype", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("getPluginConfiguration", settings);
        Assert.DoesNotContain("updatePluginConfiguration", settings);
    }

    [Fact]
    public void GenerationJs_WiresGenerationConfigEndpoints()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        // Load + save through the generation-config store endpoints.
        Assert.Contains("/AngelFin/generation-config", settingsJs);
        // Model auto-detect probe uses the CURRENT form value.
        Assert.Contains("/AngelFin/generation-config/models", settingsJs);
        Assert.Contains("baseUrl", settingsJs);

        // All config fields round-trip through the section save bar.
        foreach (var key in new[]
                 {
                     "generationEnabled", "llmEndpointUrl", "llmProvider", "llmApiKey", "llmModel",
                     "llmModelAutoDetect", "visionConfirmEnabled", "visionSweepEnabled",
                     "subtitleFallbackEnabled", "categoryScope"
                 })
        {
            Assert.Contains(key, settingsJs);
        }

        // Ready status comes from the server's llmGenerationReady when unmodified.
        Assert.Contains("llmGenerationReady", settingsJs);

        // Section lifecycle + dirty tracking + Enter-guard (inputs sit inside AfCfgForm).
        Assert.Contains("bindGeneration", settingsJs);
        Assert.Contains("loadGeneration", settingsJs);
        Assert.Contains("afGenSaveBtn", settingsJs);
        Assert.Contains("afSec-generation", settingsJs);
    }

    [Fact]
    public void GenerationJs_InterceptsPagerClicks_AndPollPreservesJobsPage()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        // In-shell paging: pager link clicks never navigate; delegated guard.
        Assert.Contains("bindPager", settingsJs);
        Assert.Contains("data-pager-bound", settingsJs);
        Assert.Contains(".pager a.pager-prev, .pager a.pager-next", settingsJs);

        // Queue poll fetches the live jobs page (data-page fallback 1).
        Assert.Contains("liveJobsPage", settingsJs);
        Assert.Contains("data-page", settingsJs);
        Assert.Contains("?jobsPage=", settingsJs);
        Assert.Contains("refreshQueues(href)", settingsJs);
    }
}
