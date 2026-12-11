using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin-agnostic contract for plugin-owned background tasks (PLG-044,
/// spec §6.1). Implementations carry the actual work (library inventory scan,
/// generation runner, ...) and must stay free of Jellyfin types so the engine
/// logic remains testable without a running server.
///
/// <para>
/// Hosted by <see cref="ScheduledTaskAdapter"/>, which implements Jellyfin's
/// <c>IScheduledTask</c> and adds the shared mechanics every plugin task gets
/// for free: serialized execution (concurrency 1 across ALL plugin tasks),
/// idle-priority execution so playback is never degraded, cancellation
/// propagation and progress reporting surfaced to the plugin dashboard.
/// </para>
/// </summary>
public interface IPluginScheduledTask
{
    /// <summary>Human-readable task name shown in the Jellyfin Scheduled Tasks UI.</summary>
    string Name { get; }

    /// <summary>Stable machine key (also the dashboard progress-registry key).</summary>
    string Key { get; }

    /// <summary>Task description shown in the Scheduled Tasks UI.</summary>
    string Description { get; }

    /// <summary>Task category shown in the Scheduled Tasks UI.</summary>
    string Category { get; }

    /// <summary>
    /// Default triggers (Jellyfin-agnostic description) applied when the task
    /// has no user-configured triggers. The adapter maps these onto
    /// <c>TaskTriggerInfo</c>.
    /// </summary>
    IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; }

    /// <summary>
    /// Executes the task. Implementations must honour
    /// <paramref name="cancellationToken"/> and report coarse 0..100 progress.
    /// </summary>
    Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken);
}

/// <summary>Jellyfin-agnostic description of a scheduled-task trigger.</summary>
public enum PluginTaskTriggerType
{
    /// <summary>Runs once at server startup.</summary>
    Startup,

    /// <summary>Runs on a fixed interval (see <see cref="IntervalTicks"/>).</summary>
    Interval,

    /// <summary>Runs daily at <see cref="TimeOfDayTicks"/> past midnight.</summary>
    Daily
}

/// <summary>Immutable trigger descriptor; see <see cref="PluginTaskTriggerType"/>.</summary>
public sealed record PluginTaskTrigger(
    PluginTaskTriggerType Type,
    long? IntervalTicks = null,
    long? TimeOfDayTicks = null)
{
    /// <summary>Convenience factory for a daily trigger at the given time of day.</summary>
    public static PluginTaskTrigger DailyAt(TimeSpan timeOfDay) => new(
        PluginTaskTriggerType.Daily,
        TimeOfDayTicks: timeOfDay.Ticks);

    /// <summary>Convenience factory for an interval trigger.</summary>
    public static PluginTaskTrigger Every(TimeSpan interval) => new(
        PluginTaskTriggerType.Interval,
        IntervalTicks: interval.Ticks);
}
