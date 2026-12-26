using AngelFin.Plugin.Taglines;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin 12 concrete activation shell for <see cref="TaglineReconcileTask"/>
/// (same pattern as <see cref="LibraryInventoryJellyfinTask"/>): Jellyfin
/// type-scans plugin assemblies for concrete <c>IScheduledTask</c> classes and
/// DI-activates them, so the shared <see cref="ScheduledTaskAdapter"/> stays
/// abstract and each hosted task gets a concrete subclass.
/// </summary>
public sealed class TaglineReconcileJellyfinTask : ScheduledTaskAdapter
{
    public TaglineReconcileJellyfinTask(
        TaglineReconcileTask inner,
        PluginTaskSerializationGate gate,
        PluginTaskProgressRegistry progressRegistry,
        ILogger<ScheduledTaskAdapter> logger)
        : base(inner, gate, progressRegistry, logger)
    {
    }
}
