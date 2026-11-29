using System;
using AngelFin.Plugin.Execution;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// Adapter-boundary gate for non-enforce modes (PLG-031, spec §4). Wraps the
/// real <see cref="IPlaybackCommandAdapter"/>: the coordinator and the pure
/// engines keep evaluating exactly as in enforce mode, but every command intent
/// is intercepted here, logged as a "would have ..." line, and NOT executed.
/// The wrapped adapter therefore receives zero Mute/Unmute/Seek calls.
///
/// Mode filtering happens at this adapter boundary; the engines stay pure.
///
/// TODO(PLG-031): notify mode is implemented as report-only. Actual client
/// notification requires a client-capability probe (does the session's client
/// support toast/message display?). Once that probe exists, Notify should send
/// a notification in addition to the report-only logging. Documented per spec §4.
/// </summary>
public sealed class EnforcementModeGate : IPlaybackCommandAdapter
{
    private readonly IPlaybackCommandAdapter _inner;
    private readonly EnforcementMode _mode;
    private readonly ILogger _logger;

    public EnforcementModeGate(IPlaybackCommandAdapter inner, EnforcementMode mode, ILogger logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _mode = mode;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public EnforcementMode Mode => _mode;

    /// <summary>Number of intents intercepted (diagnostics/tests).</summary>
    public int InterceptedCount { get; private set; }

    public void ExecuteMute(string sessionId)
    {
        InterceptedCount++;
        _logger.LogInformation(
            "AngelFin {Mode}: would have MUTED session {SessionId} (no command executed)",
            _mode, sessionId);
    }

    public void ExecuteUnmute(string sessionId)
    {
        InterceptedCount++;
        _logger.LogInformation(
            "AngelFin {Mode}: would have UNMUTED session {SessionId} (no command executed)",
            _mode, sessionId);
    }

    public void ExecuteSeek(string sessionId, long targetMs)
    {
        InterceptedCount++;
        _logger.LogInformation(
            "AngelFin {Mode}: would have SKIPPED session {SessionId} to {TargetMs} ms (no command executed)",
            _mode, sessionId, targetMs);
    }
}
