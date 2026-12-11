using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Tests.Scheduling;

/// <summary>
/// Concrete <see cref="ScheduledTaskAdapter"/> for tests: the production class
/// is abstract because Jellyfin 12 type-scans and DI-activates every concrete
/// non-generic IScheduledTask class in the plugin assembly (live validation
/// 0.4.18.0), so tests instantiate this subclass instead.
/// </summary>
public sealed class TestScheduledTaskAdapter : ScheduledTaskAdapter
{
    public TestScheduledTaskAdapter(
        IPluginScheduledTask inner,
        PluginTaskSerializationGate gate,
        PluginTaskProgressRegistry progressRegistry,
        ILogger<ScheduledTaskAdapter> logger)
        : base(inner, gate, progressRegistry, logger)
    {
    }
}
