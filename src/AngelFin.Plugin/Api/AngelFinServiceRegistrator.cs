using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Scheduling;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Registers the plugin's service surface (PLG-061 claims endpoint + PLG-044
/// scheduling core + PLG-100/PLG-106 generation pipeline &amp; runner).
///
/// IMPORTANT (live validation, 0.4.18.0): this class — NOT AngelFinPlugin —
/// must be the IPluginServiceRegistrator implementation. Jellyfin 12.x
/// PluginManager.RegisterServices() Activator.CreateInstance()es EVERY
/// IPluginServiceRegistrator implementer in the plugin assembly, so any
/// implementer without a parameterless constructor (e.g. AngelFinPlugin's
/// DI constructor) throws MissingMethodException and gets the whole plugin
/// marked Malfunctioned/Disabled.
/// </summary>
public sealed class AngelFinServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection
            .AddControllers(options => options.Conventions.Add(new AngelFinAuthorizeConvention()))
            .AddApplicationPart(typeof(AngelFinClaimsController).Assembly);

        // PLG-044 scheduling core + PLG-043 library inventory scan task
        // (moved verbatim from AngelFinPlugin.RegisterServices).
        serviceCollection.AddAngelFinSchedulingCore();
        serviceCollection.AddSingleton<IJellyfinLibrarySource, JellyfinLibrarySource>();
        serviceCollection.AddSingleton(sp => new LibraryInventoryService(
            sp.GetRequiredService<IJellyfinLibrarySource>(),
            Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "inventory"),
            msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                "AngelFin inventory: {Message}", msg)));
        serviceCollection.AddAngelFinScheduledTask<LibraryInventoryScanTask>();
        // PLG-100: real generation pipeline FIRST (AddAngelFinGenerationRunner
        // only TryAdds its not-configured placeholder, so this wins), then the
        // PLG-106 runner shell — persisted job queue + scheduled task driving
        // IGenerationPipeline stage by stage. Plugin configuration is resolved
        // lazily (plugins are instantiated after service registration).
        serviceCollection.AddAngelFinGenerationPipeline(
            sp => sp.GetRequiredService<IServerApplicationPaths>().DataPath,
            sp =>
            {
                var config = PluginConfig(applicationHost);
                return (config.SeekHttpBaseUrl.TrimEnd('/'), config.JellyfinApiKey);
            });
        serviceCollection.AddAngelFinGenerationRunner(
            sp => Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "generation"),
            sp => Plugin(applicationHost)?.CreateCommunityDraftClientFactory(),
            // Local auto-deploy: completed drafts are written into the same
            // filter data directory Plugin.cs sets on AngelFinRuntime.
            sp => Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "filters"),
            // Auto-publish scope gate + publication identity store (both
            // resolved lazily from the plugin's runtime wiring — the plugin
            // instance exists by the time the runner singleton is built).
            sp => Api.AngelFinRuntime.PublishTokenResolver,
            sp => Api.AngelFinRuntime.CommunityPublicationStore);
    }

    private static AngelFinPlugin? Plugin(IServerApplicationHost applicationHost) =>
        applicationHost.Resolve<IPluginManager>().Plugins
            .Select(p => p.Instance)
            .OfType<AngelFinPlugin>()
            .FirstOrDefault();

    private static PluginConfiguration PluginConfig(IServerApplicationHost applicationHost) =>
        Plugin(applicationHost)?.Configuration ?? new PluginConfiguration();
}
