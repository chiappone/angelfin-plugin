using System;
using System.Collections.Generic;
using MediaBrowser.Model.Tasks;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Maps Jellyfin-agnostic <see cref="PluginTaskTrigger"/> descriptors onto
/// Jellyfin <see cref="TaskTriggerInfo"/> instances (PLG-044). Isolated here so
/// the inner task contract stays free of Jellyfin types.
/// </summary>
public static class TaskTriggerMapper
{
    public static IEnumerable<TaskTriggerInfo> ToJellyfinTriggers(
        IReadOnlyList<PluginTaskTrigger> triggers)
    {
        ArgumentNullException.ThrowIfNull(triggers);

        foreach (var trigger in triggers)
        {
            var info = new TaskTriggerInfo
            {
                Type = trigger.Type switch
                {
                    PluginTaskTriggerType.Startup => TaskTriggerInfoType.StartupTrigger,
                    PluginTaskTriggerType.Interval => TaskTriggerInfoType.IntervalTrigger,
                    PluginTaskTriggerType.Daily => TaskTriggerInfoType.DailyTrigger,
                    _ => throw new ArgumentOutOfRangeException(nameof(triggers), trigger.Type, "Unknown trigger type.")
                }
            };

            if (trigger.IntervalTicks is { } interval)
            {
                info.IntervalTicks = interval;
            }

            if (trigger.TimeOfDayTicks is { } timeOfDay)
            {
                info.TimeOfDayTicks = timeOfDay;
            }

            yield return info;
        }
    }
}
