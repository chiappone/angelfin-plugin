using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Taglines;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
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

        // v0.5.4.0: "AngelFin filter ready" tagline indicator. One process-wide
        // service (also exposed through AngelFinRuntime for the metadata
        // provider and the post-action hooks) + its scheduled task (startup +
        // 5-minute interval reconcile).
        serviceCollection.AddSingleton(sp =>
        {
            if (Api.AngelFinRuntime.TaglineIndicator is { } existing)
            {
                return existing;
            }

            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var dataPath = sp.GetRequiredService<IServerApplicationPaths>().DataPath;
            var filterDirectory = Path.Combine(dataPath, "angelfin", "filters");
            var filterLoader = new FilterLoader(
                loggerFactory.CreateLogger<FilterLoader>(),
                new FilterLoadOptions { FilterDataDirectory = filterDirectory });
            var stateStore = new TaglineStateStore(
                Path.Combine(dataPath, "angelfin"),
                message => loggerFactory.CreateLogger<AngelFinPlugin>().LogWarning(
                    "AngelFin tagline indicator: {Message}", message));
            var library = new JellyfinTaglineLibrary(
                sp.GetRequiredService<ILibraryManager>(),
                sp.GetService<LibraryInventoryService>(),
                loggerFactory.CreateLogger<JellyfinTaglineLibrary>());
            var service = new TaglineIndicatorService(
                library,
                filterLoader,
                filterDirectory,
                stateStore,
                loggerFactory.CreateLogger<TaglineIndicatorService>());
            Api.AngelFinRuntime.TaglineIndicator = service;
            return service;
        });
        serviceCollection.AddAngelFinScheduledTask<TaglineReconcileTask>();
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

        // Wave 2: local subtitle source for synchronization analysis (embedded
        // text tracks + sidecars + optional subtitlecat fallback). Exposed to
        // the controller via AngelFinRuntime; the plugin entry point normally
        // creates it first, this is the DI fallback.
        serviceCollection.AddSingleton<Synchronization.ILocalSubtitleSource>(sp =>
        {
            if (Api.AngelFinRuntime.SynchronizationSubtitleSource is { } existing)
            {
                return existing;
            }

            var logger = sp.GetRequiredService<ILogger<AngelFinPlugin>>();
            var warn = new Action<string>(
                msg => logger.LogWarning("AngelFin synchronization: {Message}", msg));
            var libraryManager = sp.GetService<ILibraryManager>();
            Func<Guid, string?> pathResolver = id =>
            {
                try
                {
                    return libraryManager?.GetItemById(id)?.Path;
                }
                catch
                {
                    return null;
                }
            };
            var config = PluginConfig(applicationHost);
            var baseUrl = config.SeekHttpBaseUrl?.TrimEnd('/') ?? string.Empty;
            var apiKey = config.JellyfinApiKey ?? string.Empty;
            Generation.Subtitles.IMultiTrackEmbeddedSubtitleProvider? embedded = null;
            Generation.Subtitles.ISubtitleAcquisitionService? acquisition = null;
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(apiKey))
            {
                var http = new System.Net.Http.HttpClient();
                embedded = new Generation.Subtitles.JellyfinEmbeddedSubtitleProvider(http, baseUrl, apiKey, warn);
                acquisition = sp.GetService<Generation.Subtitles.ISubtitleAcquisitionService>();
            }

            var source = new Synchronization.JellyfinLocalSubtitleSource(embedded, acquisition, pathResolver, warn);
            Api.AngelFinRuntime.SynchronizationSubtitleSource = source;
            return source;
        });

        serviceCollection.AddSingleton<Synchronization.SynchronizationAnalysisQueue>(sp =>
        {
            if (Api.AngelFinRuntime.SynchronizationAnalysisQueue is { } existing)
            {
                return existing;
            }

            var logger = sp.GetRequiredService<ILogger<AngelFinPlugin>>();
            var warn = new Action<string>(
                msg => logger.LogWarning("AngelFin synchronization: {Message}", msg));
            var directory = Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "synchronization");
            var queue = new Synchronization.SynchronizationAnalysisQueue(directory, warn);
            Api.AngelFinRuntime.SynchronizationAnalysisQueue = queue;
            return queue;
        });
        serviceCollection.AddSingleton<Synchronization.SynchronizationAnalysisStatsStore>(sp =>
        {
            if (Api.AngelFinRuntime.SynchronizationAnalysisStats is { } existing)
            {
                return existing;
            }

            var logger = sp.GetRequiredService<ILogger<AngelFinPlugin>>();
            var warn = new Action<string>(
                msg => logger.LogWarning("AngelFin synchronization: {Message}", msg));
            var directory = Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "synchronization");
            var store = new Synchronization.SynchronizationAnalysisStatsStore(directory, warn);
            Api.AngelFinRuntime.SynchronizationAnalysisStats = store;
            return store;
        });
        serviceCollection.AddSingleton<Synchronization.SynchronizationAnalysisTask>(sp =>
        {
            var warn = new Action<string>(
                msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                    "AngelFin synchronization: {Message}", msg));
            return new Synchronization.SynchronizationAnalysisTask(
                sp.GetRequiredService<Synchronization.SynchronizationAnalysisQueue>(),
                Api.AngelFinRuntime.SynchronizationService,
                sp.GetRequiredService<Synchronization.SynchronizationAnalysisStatsStore>(),
                warn,
                benchmark: sp.GetService<Synchronization.SyncBenchmarkCoordinator>());
        });
        serviceCollection.AddSingleton<Synchronization.SyncBenchmarkCoordinator>(sp =>
        {
            if (Api.AngelFinRuntime.SynchronizationBenchmark is { } existing)
            {
                return existing;
            }

            var warn = new Action<string>(
                msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                    "AngelFin synchronization: {Message}", msg));
            var directory = Path.Combine(
                sp.GetRequiredService<IServerApplicationPaths>().DataPath,
                "angelfin",
                "synchronization",
                "benchmark");
            var coordinator = new Synchronization.SyncBenchmarkCoordinator(directory, warn);
            Api.AngelFinRuntime.SynchronizationBenchmark = coordinator;
            return coordinator;
        });
        serviceCollection.AddAngelFinScheduledTask<Synchronization.SynchronizationAnalysisTask>();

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
