using System;
using AngelFin.Plugin.Scheduling;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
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

        services.AddSingleton<TTask>();
        services.AddSingleton<IScheduledTask>(sp => new ScheduledTaskAdapter(
            sp.GetRequiredService<TTask>(),
            sp.GetRequiredService<PluginTaskSerializationGate>(),
            sp.GetRequiredService<PluginTaskProgressRegistry>(),
            sp.GetRequiredService<ILogger<ScheduledTaskAdapter>>()));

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
