using System;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Registration for the generation runner shell (PLG-106). Registers the
/// generation configuration store (if not already registered), the persisted
/// job queue, the runner task and — until the real pipeline port (PLG-100)
/// replaces it — a placeholder pipeline that fails jobs with a clear
/// "pipeline not configured" message instead of silently no-oping.
/// </summary>
public static class AngelFinGenerationRunnerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the generation runner. <paramref name="generationDirectory"/>
    /// resolves the plugin's generation data directory
    /// (<c>&lt;dataPath&gt;/angelfin/generation</c> in production).
    /// </summary>
    public static IServiceCollection AddAngelFinGenerationRunner(
        this IServiceCollection services,
        Func<IServiceProvider, string> generationDirectory,
        Func<IServiceProvider, Func<ICommunityDraftClient?>?>? communityClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(generationDirectory);

        services.AddSingleton<ITimeProvider>(_ => SystemTimeProvider.Instance);
        services.TryAddSingleton<IGenerationConfigStore>(sp => new GenerationConfigStore(
            generationDirectory(sp),
            msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                "AngelFin generation: {Message}", msg)));

        services.AddSingleton(sp => new GenerationJobQueue(
            generationDirectory(sp),
            sp.GetRequiredService<IGenerationConfigStore>(),
            sp.GetRequiredService<ITimeProvider>(),
            msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                "AngelFin generation: {Message}", msg)));

        services.TryAddSingleton<IGenerationPipeline, NotConfiguredGenerationPipeline>();

        // PLG-110 (spec §6.1 step 2): playback-side generation trigger. Called
        // by the enforcement coordinator when a playing item has no acceptable
        // filter; gated on generation enable+consent, deduped via the queue,
        // and fails open. Registered AFTER the pipeline registration so the
        // fingerprint comes from the real pipeline (registrator order).
        services.TryAddSingleton<Generation.Trigger.GenerationTriggerService>(sp => new Generation.Trigger.GenerationTriggerService(
            sp.GetRequiredService<GenerationJobQueue>(),
            sp.GetRequiredService<IGenerationPipeline>(),
            sp.GetRequiredService<IGenerationConfigStore>(),
            sp.GetRequiredService<ITimeProvider>(),
            warn: msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                "AngelFin generation: {Message}", msg),
            info: msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogInformation(
                "AngelFin generation: {Message}", msg)));
        services.TryAddSingleton<Generation.Trigger.IGenerationTrigger>(
            sp => sp.GetRequiredService<Generation.Trigger.GenerationTriggerService>());

        services.AddSingleton(sp => new GenerationRunnerTask(
            sp.GetRequiredService<GenerationJobQueue>(),
            sp.GetRequiredService<IGenerationPipeline>(),
            sp.GetRequiredService<IGenerationConfigStore>(),
            sp.GetRequiredService<ITimeProvider>(),
            sp.GetRequiredService<PluginTaskProgressRegistry>(),
            generationDirectory(sp),
            sp.GetRequiredService<ILogger<GenerationRunnerTask>>(),
            communityClientFactory?.Invoke(sp),
            sp.GetRequiredService<IGenerationItemProvisioner>()));
        services.AddAngelFinScheduledTask<GenerationRunnerTask>();

        return services;
    }
}
