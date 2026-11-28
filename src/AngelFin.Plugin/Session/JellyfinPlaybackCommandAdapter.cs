using System;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Execution;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Session;

/// <summary>
/// Minimal command surface over Jellyfin's <c>ISessionManager</c> so the
/// command adapter is unit-testable with a recording fake instead of the
/// full ISessionManager (same pattern as <c>ISessionPlaybackEventProvider</c>).
/// </summary>
public interface ISessionCommandSurface
{
    /// <summary>Send a general command (Mute/Unmute) to a session.</summary>
    Task SendGeneralCommand(string sessionId, GeneralCommand command, CancellationToken cancellationToken);

    /// <summary>Send a playstate command (Seek) to a session.</summary>
    Task SendPlaystateCommand(string sessionId, PlaystateRequest request, CancellationToken cancellationToken);
}

/// <summary>Production command surface over Jellyfin's ISessionManager.</summary>
public sealed class JellyfinSessionCommandSurface : ISessionCommandSurface
{
    private readonly ISessionManager _sessionManager;

    public JellyfinSessionCommandSurface(ISessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    public Task SendGeneralCommand(string sessionId, GeneralCommand command, CancellationToken cancellationToken) =>
        _sessionManager.SendGeneralCommand(controllingSessionId: null, sessionId, command, cancellationToken);

    public Task SendPlaystateCommand(string sessionId, PlaystateRequest request, CancellationToken cancellationToken) =>
        _sessionManager.SendPlaystateCommand(controllingSessionId: null, sessionId, request, cancellationToken);
}

/// <summary>
/// Jellyfin adapter (PLG-012/PLG-014): executes the command intents raised by
/// the mute/skip engines against the live session via ISessionManager.
///
/// Live-verified gotchas encoded here:
/// - Mute/Unmute go out as GeneralCommand Mute/Unmute — the same message the
///   verified-working REST path POST /Sessions/{id}/Command/Mute|Unmute sends.
/// - Seek goes out as PlaystateRequest { Command = Seek, SeekPositionTicks =
///   ms × 10,000 } — the internal equivalent of the verified-working
///   query-param form POST /Sessions/{id}/Playing/Seek?seekPositionTicks=…
///   (the JSON-body form returns 204 and is silently ignored by Moonfin).
/// - Commands are fire-and-forget with error logging: a failed command must
///   never throw into the session-event pipeline.
/// </summary>
public sealed class JellyfinPlaybackCommandAdapter : IPlaybackCommandAdapter
{
    private readonly ISessionCommandSurface _surface;
    private readonly ILogger<JellyfinPlaybackCommandAdapter> _logger;

    public JellyfinPlaybackCommandAdapter(ISessionCommandSurface surface, ILogger<JellyfinPlaybackCommandAdapter> logger)
    {
        _surface = surface;
        _logger = logger;
    }

    public void ExecuteMute(string sessionId) =>
        ExecuteGeneral(sessionId, GeneralCommandType.Mute, "Mute");

    public void ExecuteUnmute(string sessionId) =>
        ExecuteGeneral(sessionId, GeneralCommandType.Unmute, "Unmute");

    public void ExecuteSeek(string sessionId, long targetMs)
    {
        var ticks = targetMs * TimeSpan.TicksPerMillisecond;
        var request = new PlaystateRequest
        {
            Command = PlaystateCommand.Seek,
            SeekPositionTicks = ticks
        };

        _ = RunAsync(
            () => _surface.SendPlaystateCommand(sessionId, request, CancellationToken.None),
            $"Seek session {sessionId} → {targetMs} ms ({ticks} ticks)");
    }

    private void ExecuteGeneral(string sessionId, GeneralCommandType type, string label)
    {
        var command = new GeneralCommand { Name = type };
        _ = RunAsync(
            () => _surface.SendGeneralCommand(sessionId, command, CancellationToken.None),
            $"{label} session {sessionId}");
    }

    private async Task RunAsync(Func<Task> send, string description)
    {
        try
        {
            await send().ConfigureAwait(false);
            _logger.LogInformation("AngelFin command sent: {Description}", description);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AngelFin command FAILED: {Description}", description);
        }
    }
}
