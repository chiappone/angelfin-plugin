using System;
using AngelFin.Plugin.Scheduling;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Registration helpers for the plugin scheduled-task host (PLG-044). Each
/// plugin task is written once as a Jellyfin-agnostic
/// <see cref="IPluginScheduledTask"/> and registered with a single call; the
/// host wires the shared <see cref="ScheduledTaskAdapter"/>, serialization
/// gate and progress registry.
/// </summary>
public static class AngelFinSchedulingServiceCollectionExtensions
{
    /// <summary>
    /// Registers a plugin task: the inner <typeparamref name="TTask"/> service
    /// plus a Jellyfin <c>IScheduledTask</c> adapter around it. The shared gate
    /// guarantees the task is serialized against every other plugin task.
    /// </summary>
    public static IServiceCollection AddAngelFinScheduledTask<TTask>(this IServiceCollection services)
        where TTask : class, IPluginScheduledTask
    {
        ArgumentNullException.ThrowIfNull(services);

        // NOTE (live validation, 0.4.18.0): Jellyfin 12 does NOT resolve
        // IScheduledTask from DI — it type-scans plugin assemblies for concrete
        // non-generic classes and DI-activates them. The concrete per-task
        // subclasses of ScheduledTaskAdapter (JellyfinScheduledTaskAdapters.cs)
        // are what Jellyfin instantiates; this method only registers the inner
        // IPluginScheduledTask service they wrap. TryAdd: the concrete task may
        // already be registered with a factory (e.g. GenerationRunnerTask, whose
        // ctor takes non-resolvable parameters) — a plain Add here would shadow
        // that factory with an implementation-type descriptor that DI cannot
        // activate.
        services.TryAddSingleton<TTask>();

        return services;
    }

    /// <summary>
    /// Registers the shared scheduling infrastructure (gate + progress
    /// registry). Idempotent in effect for the plugin's single service
    /// collection; call once before any <see cref="AddAngelFinScheduledTask{TTask}"/>.
    /// </summary>
    public static IServiceCollection AddAngelFinSchedulingCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<PluginTaskSerializationGate>();
        services.AddSingleton<PluginTaskProgressRegistry>();

        return services;
    }
}
