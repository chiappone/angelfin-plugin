using System.Reflection;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Telemetry;

namespace AngelFin.Plugin.Tests.Telemetry;

/// <summary>
/// PLG-073 settings/config surface: PluginConfiguration.TelemetryEnabled
/// defaults to true (opt-out), and the settings page shows the
/// "Share anonymous usage statistics" checkbox with the privacy hint in the
/// Connection section, wired through the settings JS field list.
/// </summary>
public sealed class TelemetrySettingsTests
{
    private static readonly Assembly PluginAssembly =
        typeof(AngelFin.Plugin.Api.AngelFinDashboardController).Assembly;

    private static string ReadEmbedded(string resourcePath)
    {
        using var stream = PluginAssembly.GetManifestResourceStream(resourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void PluginConfiguration_TelemetryEnabled_DefaultsToTrue()
    {
        var config = new AngelFin.Plugin.PluginConfiguration();

        Assert.True(config.TelemetryEnabled);
        Assert.True(config.TelemetryEnabled); // explicit default ON / opt-out (PLG-073)
    }

    [Fact]
    public void SettingsHtml_ConnectionSection_HasTelemetryCheckboxAndHint()
    {
        var settings = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.html");

        Assert.Contains("id=\"TelemetryEnabled\"", settings);
        Assert.Contains("type=\"checkbox\" id=\"TelemetryEnabled\"", settings);
        Assert.Contains("for=\"TelemetryEnabled\">Share anonymous usage statistics</label>", settings);
        Assert.Contains(
            "Sends installation ID, plugin version and filtered-playback counts (TMDB id, filter id, interval counts, start time) to angelfin.media. No titles, file paths, usernames or IP-stored identity. On by default — uncheck to turn it off.",
            settings);

        // The checkbox sits in the Connection section (before the dashboard section opens).
        var connectionStart = settings.IndexOf("id=\"afSec-connection\"", StringComparison.Ordinal);
        var telemetryIndex = settings.IndexOf("id=\"TelemetryEnabled\"", StringComparison.Ordinal);
        var dashboardStart = settings.IndexOf("id=\"afSec-dashboard\"", StringComparison.Ordinal);
        Assert.True(connectionStart >= 0, "connection section missing");
        Assert.True(telemetryIndex > connectionStart, "telemetry checkbox must be inside the Connection section");
        Assert.True(dashboardStart > telemetryIndex, "telemetry checkbox must precede the Dashboard section");
    }

    [Fact]
    public void SettingsJs_LoadsAndSavesTelemetryEnabled()
    {
        var settingsJs = ReadEmbedded("AngelFin.Plugin.Configuration.AngelFinSettingsPage.js");

        Assert.Contains("'TelemetryEnabled'", settingsJs);
        // The field list drives both loadConfig and bindSave round-trips.
        var fieldsBlock = Regex.Match(
            settingsJs,
            @"const fields = \[(?<body>[\s\S]*?)\];",
            RegexOptions.CultureInvariant);
        Assert.True(fieldsBlock.Success, "settings JS field list not found");
        Assert.Contains("TelemetryEnabled", fieldsBlock.Groups["body"].Value);
    }

    [Fact]
    public void TelemetryVersion_ExposesNonEmptyVersion()
    {
        var version = TelemetryVersion.GetPluginVersion();

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain(' ', version);
    }
}
