using AngelFin.Plugin.Synchronization;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin 12 concrete activation shell for <see cref="SynchronizationAnalysisTask"/>
/// (same pattern as <see cref="TaglineReconcileJellyfinTask"/>): Jellyfin
/// type-scans plugin assemblies for concrete <c>IScheduledTask</c> classes and
/// DI-activates them, so the shared <see cref="ScheduledTaskAdapter"/> stays
/// abstract and each hosted task gets a concrete subclass.
/// </summary>
public sealed class SynchronizationAnalysisJellyfinTask : ScheduledTaskAdapter
{
    public SynchronizationAnalysisJellyfinTask(
        SynchronizationAnalysisTask inner,
        PluginTaskSerializationGate gate,
        PluginTaskProgressRegistry progressRegistry,
        ILogger<ScheduledTaskAdapter> logger)
        : base(inner, gate, progressRegistry, logger)
    {
    }
}
