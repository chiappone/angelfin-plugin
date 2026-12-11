using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace AngelFin.Plugin.Scheduling;

/// <summary>Lifecycle states surfaced by <see cref="PluginTaskProgressRegistry"/>.</summary>
public static class PluginTaskState
{
    public const string Idle = "Idle";
    public const string Running = "Running";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

/// <summary>Immutable snapshot of one task's dashboard-visible state.</summary>
public sealed record PluginTaskProgressSnapshot(
    string Key,
    string Name,
    string State,
    double Percent,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? LastUpdateUtc,
    string? Detail);

/// <summary>
/// Jellyfin-agnostic, thread-safe registry of per-task execution state and
/// progress (PLG-044). The <see cref="ScheduledTaskAdapter"/> keeps it current
/// on every execution; the plugin dashboard (PLG-025 Activity section) reads
/// snapshots from it via the API surface.
/// </summary>
public sealed class PluginTaskProgressRegistry
{
    private readonly ConcurrentDictionary<string, PluginTaskProgressSnapshot> _tasks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers a task as running; existing state (from a prior run) is replaced.</summary>
    public void Begin(string key, string name)
    {
        var now = DateTimeOffset.UtcNow;
        _tasks[key] = new PluginTaskProgressSnapshot(key, name, PluginTaskState.Running, 0, now, now, null);
    }

    /// <summary>Updates the progress percentage (clamped to 0..100) of a running task.</summary>
    public void Report(string key, double percent, string? detail = null)
    {
        percent = Math.Clamp(percent, 0, 100);
        _tasks.AddOrUpdate(
            key,
            _ => new PluginTaskProgressSnapshot(key, key, PluginTaskState.Running, percent, null, DateTimeOffset.UtcNow, detail),
            (_, existing) => existing with
            {
                Percent = percent,
                Detail = detail ?? existing.Detail,
                LastUpdateUtc = DateTimeOffset.UtcNow
            });
    }

    /// <summary>Marks a task completed at 100%.</summary>
    public void Complete(string key) => Transition(key, PluginTaskState.Completed, 100);

    /// <summary>Marks a task cancelled with the optional detail.</summary>
    public void Cancelled(string key, string? detail = null) => Transition(key, PluginTaskState.Cancelled, detail: detail);

    /// <summary>Marks a task failed with the optional detail (e.g. exception message).</summary>
    public void Failed(string key, string? detail = null) => Transition(key, PluginTaskState.Failed, detail: detail);

    private void Transition(string key, string state, double? percent = null, string? detail = null)
    {
        _tasks.AddOrUpdate(
            key,
            _ => new PluginTaskProgressSnapshot(key, key, state, percent ?? 0, null, DateTimeOffset.UtcNow, detail),
            (_, existing) => existing with
            {
                State = state,
                Percent = percent ?? existing.Percent,
                Detail = detail ?? existing.Detail,
                LastUpdateUtc = DateTimeOffset.UtcNow
            });
    }

    /// <summary>Current snapshot for one task, or null when never run.</summary>
    public PluginTaskProgressSnapshot? TryGet(string key) => _tasks.TryGetValue(key, out var snapshot) ? snapshot : null;

    /// <summary>Snapshots for every known task (dashboard Activity listing).</summary>
    public IReadOnlyCollection<PluginTaskProgressSnapshot> Snapshot() =>
        _tasks.Values.ToArray();
}
