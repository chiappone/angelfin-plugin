using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Serializes ALL plugin-owned scheduled tasks: at most one task body runs at
/// any moment, regardless of how many Jellyfin triggers fire concurrently
/// (PLG-044 acceptance: two plugin tasks can never run concurrently with each
/// other — log-verified). Jellyfin has no plugin-scoped concurrency knob, so
/// the gate lives here and every <see cref="ScheduledTaskAdapter"/> passes
/// through it.
/// </summary>
public sealed class PluginTaskSerializationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ILogger _logger;
    private string? _holder;

    public PluginTaskSerializationGate(ILogger<PluginTaskSerializationGate> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Current holder name, or null when the gate is free. Exposed for tests
    /// and diagnostics.
    /// </summary>
    public string? CurrentHolder => _holder;

    /// <summary>
    /// Acquires the gate. Blocks (async, cancellation-aware) until any prior
    /// plugin task completes; a wait is always logged so serialized behaviour
    /// is observable in server logs.
    /// </summary>
    public async Task<GateHandle> AcquireAsync(string taskName, CancellationToken cancellationToken)
    {
        if (!await _semaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation(
                "AngelFin scheduled task '{Task}' waiting for the plugin task gate held by '{Holder}' (serialized execution, PLG-044).",
                taskName,
                _holder ?? "<unknown>");
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        _holder = taskName;
        return new GateHandle(this, taskName);
    }

    private void Release(string taskName)
    {
        _holder = null;
        _semaphore.Release();
    }

    /// <summary>Releases the gate on disposal. Not thread-safe beyond single ownership.</summary>
    public sealed class GateHandle : IDisposable
    {
        private readonly PluginTaskSerializationGate _gate;
        private readonly string _taskName;
        private bool _disposed;

        internal GateHandle(PluginTaskSerializationGate gate, string taskName)
        {
            _gate = gate;
            _taskName = taskName;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gate.Release(_taskName);
        }
    }
}
