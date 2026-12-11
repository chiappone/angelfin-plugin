using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Reusable Jellyfin <c>IScheduledTask</c> wrapper (PLG-044): implements the
/// Jellyfin interface and delegates the work to a Jellyfin-agnostic
/// <see cref="IPluginScheduledTask"/> inner service, adding the shared
/// mechanics the generation runner (PLG-106) would otherwise re-solve per task:
///
/// <list type="bullet">
/// <item>serialized execution — concurrency 1 across ALL plugin tasks via
/// <see cref="PluginTaskSerializationGate"/>;</item>
/// <item>idle-priority execution — the task body runs at
/// <see cref="ThreadPriority.BelowNormal"/> so playback is never degraded
/// (spec §6.1). Best-effort for the synchronous portion of the task; async
/// continuations scheduled by the host keep their inherited priority;</item>
/// <item>cancellation — the Jellyfin <see cref="CancellationToken"/> is
/// propagated to the inner service;</item>
/// <item>progress — forwarded to Jellyfin's task dashboard AND recorded in
/// the <see cref="PluginTaskProgressRegistry"/> for the plugin dashboard
/// (PLG-025 Activity section).</item>
/// </list>
///
/// Register with <see cref="AngelFinSchedulingServiceCollectionExtensions.AddAngelFinScheduledTask{TTask}"/>.
/// </summary>
public abstract class ScheduledTaskAdapter : IScheduledTask
{
    private readonly IPluginScheduledTask _inner;
    private readonly PluginTaskSerializationGate _gate;
    private readonly PluginTaskProgressRegistry _progressRegistry;
    private readonly ILogger _logger;

    public ScheduledTaskAdapter(
        IPluginScheduledTask inner,
        PluginTaskSerializationGate gate,
        PluginTaskProgressRegistry progressRegistry,
        ILogger<ScheduledTaskAdapter> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _progressRegistry = progressRegistry ?? throw new ArgumentNullException(nameof(progressRegistry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The wrapped inner service (exposed for tests/diagnostics).</summary>
    public IPluginScheduledTask Inner => _inner;

    public string Name => _inner.Name;
    public string Key => _inner.Key;
    public string Description => _inner.Description;
    public string Category => _inner.Category;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        TaskTriggerMapper.ToJellyfinTriggers(_inner.DefaultTriggers);

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        using (await _gate.AcquireAsync(_inner.Name, cancellationToken).ConfigureAwait(false))
        {
            _progressRegistry.Begin(_inner.Key, _inner.Name);

            // Forward progress both to Jellyfin's task UI and the plugin registry.
            var forwardingProgress = new Progress<double>(p =>
            {
                progress.Report(p);
                _progressRegistry.Report(_inner.Key, p);
            });

            var originalThreadId = Environment.CurrentManagedThreadId;
            var originalPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try
            {
                _logger.LogInformation("AngelFin scheduled task '{Task}' started (idle priority, serialized).", _inner.Name);
                await _inner.ExecuteAsync(forwardingProgress, cancellationToken).ConfigureAwait(false);
                _progressRegistry.Complete(_inner.Key);
                _logger.LogInformation("AngelFin scheduled task '{Task}' completed.", _inner.Name);
            }
            catch (OperationCanceledException)
            {
                _progressRegistry.Cancelled(_inner.Key);
                _logger.LogInformation("AngelFin scheduled task '{Task}' cancelled.", _inner.Name);
                throw;
            }
            catch (Exception ex)
            {
                _progressRegistry.Failed(_inner.Key, ex.Message);
                _logger.LogError(ex, "AngelFin scheduled task '{Task}' failed.", _inner.Name);
                throw;
            }
            finally
            {
                // Only restore when we are still on the thread we demoted;
                // async continuations may have resumed elsewhere.
                if (Environment.CurrentManagedThreadId == originalThreadId)
                {
                    Thread.CurrentThread.Priority = originalPriority;
                }
            }
        }
    }
}
