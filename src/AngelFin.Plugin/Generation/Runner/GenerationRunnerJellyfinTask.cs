using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Jellyfin 12 concrete activation shell for <see cref="GenerationRunnerTask"/>
/// (PLG-106, live validation 0.4.18.0). Jellyfin does NOT resolve
/// <c>IScheduledTask</c> from DI — it type-scans plugin assemblies for concrete
/// non-generic <c>IScheduledTask</c> classes and DI-activates them, ignoring any
/// DI-registered <c>IScheduledTask</c> factory. The shared
/// <c>ScheduledTaskAdapter</c> is therefore abstract, and this subclass is what
/// Jellyfin instantiates to drive the generation runner (serialized execution,
/// idle priority, cancellation and progress are inherited from the adapter).
/// Its constructor parameters are all DI-resolvable: the runner task itself is
/// registered with a factory by <c>AddAngelFinGenerationRunner</c>.
/// </summary>
public sealed class GenerationRunnerJellyfinTask : Scheduling.ScheduledTaskAdapter
{
    public GenerationRunnerJellyfinTask(
        GenerationRunnerTask inner,
        Scheduling.PluginTaskSerializationGate gate,
        Scheduling.PluginTaskProgressRegistry progressRegistry,
        ILogger<Scheduling.ScheduledTaskAdapter> logger)
        : base(inner, gate, progressRegistry, logger)
    {
    }
}
