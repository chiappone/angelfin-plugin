using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin 12 concrete activation shell for <see cref="LibraryInventoryScanTask"/>
/// (PLG-044, live validation 0.4.18.0). Jellyfin does NOT resolve
/// <c>IScheduledTask</c> from DI — it type-scans plugin assemblies for concrete
/// non-generic <c>IScheduledTask</c> classes and DI-activates them, ignoring any
/// DI-registered <c>IScheduledTask</c> factory. The shared
/// <see cref="ScheduledTaskAdapter"/> is therefore abstract, and every hosted
/// task gets a concrete subclass like this one whose constructor parameters are
/// all DI-resolvable (the inner <see cref="LibraryInventoryScanTask"/>, the
/// shared gate/progress registry, and the logger).
/// </summary>
public sealed class LibraryInventoryJellyfinTask : ScheduledTaskAdapter
{
    public LibraryInventoryJellyfinTask(
        LibraryInventoryScanTask inner,
        PluginTaskSerializationGate gate,
        PluginTaskProgressRegistry progressRegistry,
        ILogger<ScheduledTaskAdapter> logger)
        : base(inner, gate, progressRegistry, logger)
    {
    }
}
