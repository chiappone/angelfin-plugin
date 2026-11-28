using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin;

/// <summary>
/// AngelFin plugin entry point (PLG-001).
/// Provides plugin configuration and owns the local filter-document loader (PLG-002).
/// </summary>
public class AngelFinPlugin : BasePlugin<PluginConfiguration>
{
    public const string PluginGuid = "b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10";

    private readonly ILogger<AngelFinPlugin> _logger;
    private readonly FilterLoader _filterLoader;

    public AngelFinPlugin(
        MediaBrowser.Controller.IServerApplicationPaths applicationPaths,
        MediaBrowser.Model.Serialization.IXmlSerializer xmlSerializer,
        ILogger<AngelFinPlugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        _filterLoader = new FilterLoader(logger, new FilterLoadOptions
        {
            FilterDataDirectory = Path.Combine(applicationPaths.DataPath, "angelfin", "filters")
        });

        logger.LogInformation(
            "AngelFin plugin initialized. studioBaseUrl={StudioBaseUrl} registryBaseUrl={RegistryBaseUrl} deviceToken={HasToken}",
            Configuration.StudioBaseUrl,
            Configuration.RegistryBaseUrl,
            !string.IsNullOrWhiteSpace(Configuration.DeviceToken));

        // Eager-load filter documents from the plugin data dir; invalid docs are quarantined.
        var loadResult = _filterLoader.LoadFromDirectory();
        logger.LogInformation(
            "AngelFin filters loaded: {Loaded} valid, {Quarantined} quarantined",
            loadResult.Loaded.Count,
            loadResult.Quarantined.Count);
    }

    public override string Name => "AngelFin";
    public override string Description =>
        "Community-powered content filtering: mute or skip unwanted content during playback.";
    public override Guid Id => new(PluginGuid);
}

/// <summary>
/// Plugin configuration page fields (PLG-001).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Base URL of the local AngelFin Studio instance (authoring).</summary>
    public string StudioBaseUrl { get; set; } = string.Empty;

    /// <summary>Base URL of the AngelFin Community registry (placeholder in v1 skeleton).</summary>
    public string RegistryBaseUrl { get; set; } = string.Empty;

    /// <summary>Scoped device token for registry authentication (PLG-051).</summary>
    public string DeviceToken { get; set; } = string.Empty;
}
