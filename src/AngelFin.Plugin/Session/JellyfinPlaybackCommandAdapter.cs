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
/// Seek transport abstraction (BUG 2 fix): the internal session-command path
/// (PlaystateCommand.Seek) makes Moonfin for Android TV (Fire TV) STOP
/// playback and restart the movie from 0, while Moonfin macOS honors it. The
/// query-param HTTP form POST /Sessions/{id}/Playing/Seek?seekPositionTicks=N
/// against the server's loopback API is honored by both. Each leg is
/// injectable so strategies are unit-testable with fakes.
/// </summary>
public interface ISeekTransport
{
    /// <summary>Legacy internal path: PlaystateCommand.Seek via ISessionManager.</summary>
    Task SendSeekCommandAsync(string sessionId, long ticks, CancellationToken cancellationToken);

    /// <summary>Query-param HTTP path: POST {baseUrl}/Sessions/{id}/Playing/Seek?seekPositionTicks=N.</summary>
    Task SendSeekQueryParamAsync(string sessionId, long ticks, CancellationToken cancellationToken);
}

/// <summary>Resolved seek strategy (PluginConfiguration.SeekStrategy).</summary>
public enum SeekStrategy
{
    /// <summary>Command first; permanently switch a session to query-param on a detected stop/restart failure signature.</summary>
    Auto,
    /// <summary>Always the internal playstate command (legacy behavior).</summary>
    Command,
    /// <summary>Always the query-param HTTP form.</summary>
    QueryParam
}

/// <summary>Seek-transport configuration for the command adapter.</summary>
public sealed class SeekTransportOptions
{
    public SeekStrategy Strategy { get; init; } = SeekStrategy.Auto;

    /// <summary>Loopback base URL of the local Jellyfin API (query-param leg).</summary>
    public string? HttpBaseUrl { get; init; }

    /// <summary>API key with general-command scope for the loopback API.</summary>
    public string? ApiKey { get; init; }
}

/// <summary>Implemented by the command adapter so the coordinator can report a detected seek failure signature (BUG 2).</summary>
public interface ISeekFailureSink
{
    /// <summary>The coordinator observed the stop+restart-from-zero signature after a seek on this session.</summary>
    void ReportSeekFailure(string sessionId);
}

/// <summary>Production transport: ISessionCommandSurface for the command leg, loopback HTTP for the query-param leg.</summary>
public sealed class JellyfinSeekTransport : ISeekTransport
{
    private readonly ISessionCommandSurface _surface;
    private readonly HttpClient _http;
    private readonly Func<SeekTransportOptions> _options;

    public JellyfinSeekTransport(ISessionCommandSurface surface, HttpClient http, Func<SeekTransportOptions> options)
    {
        _surface = surface;
        _http = http;
        _options = options;
    }

    public Task SendSeekCommandAsync(string sessionId, long ticks, CancellationToken cancellationToken) =>
        _surface.SendPlaystateCommand(
            sessionId,
            new PlaystateRequest { Command = PlaystateCommand.Seek, SeekPositionTicks = ticks },
            cancellationToken);

    public async Task SendSeekQueryParamAsync(string sessionId, long ticks, CancellationToken cancellationToken)
    {
        var options = _options();
        if (string.IsNullOrWhiteSpace(options.HttpBaseUrl) || string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "AngelFin query-param seek requires SeekHttpBaseUrl and JellyfinApiKey in plugin configuration.");
        }

        var url = $"{options.HttpBaseUrl.TrimEnd('/')}/Sessions/{Uri.EscapeDataString(sessionId)}/Playing/Seek?seekPositionTicks={ticks}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("X-MediaBrowser-Token", options.ApiKey);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>
/// Jellyfin adapter (PLG-012/PLG-014): executes the command intents raised by
/// the mute/skip engines against the live session via ISessionManager.
///
/// Live-verified gotchas encoded here:
/// - Mute/Unmute go out as GeneralCommand Mute/Unmute — the same message the
///   verified-working REST path POST /Sessions/{id}/Command/Mute|Unmute sends.
/// - Seek strategy (BUG 2, Moonfin Android TV / Fire TV): the internal
///   playstate-command seek makes Fire TV stop playback and restart from 0.
///   Strategy Auto (default) uses the internal command (macOS works today)
///   and permanently switches a session to the query-param HTTP form when the
///   coordinator reports the stop/restart failure signature. Command and
///   QueryParam pin the behavior. A query-param strategy without configured
///   HTTP credentials falls back to the command with a one-time warning.
/// - Commands are fire-and-forget with error logging: a failed command must
///   never throw into the session-event pipeline.
/// </summary>
public sealed class JellyfinPlaybackCommandAdapter : IPlaybackCommandAdapter, ISeekFailureSink
{
    private readonly ISessionCommandSurface _surface;
    private readonly ISeekTransport _transport;
    private readonly Func<SeekTransportOptions> _options;
    private readonly ILogger<JellyfinPlaybackCommandAdapter> _logger;
    private readonly HashSet<string> _queryParamSessions = new(StringComparer.Ordinal);
    private bool _warnedMissingHttpConfig;

    public JellyfinPlaybackCommandAdapter(ISessionCommandSurface surface, ILogger<JellyfinPlaybackCommandAdapter> logger)
        : this(surface, logger, new SeekTransportOptions())
    {
    }

    public JellyfinPlaybackCommandAdapter(
        ISessionCommandSurface surface,
        ILogger<JellyfinPlaybackCommandAdapter> logger,
        SeekTransportOptions? seekOptions)
        : this(
            surface,
            new JellyfinSeekTransport(surface, new HttpClient(), () => seekOptions ?? new SeekTransportOptions()),
            logger,
            () => seekOptions ?? new SeekTransportOptions())
    {
    }

    public JellyfinPlaybackCommandAdapter(
        ISessionCommandSurface surface,
        ISeekTransport transport,
        ILogger<JellyfinPlaybackCommandAdapter> logger,
        Func<SeekTransportOptions>? options = null)
    {
        _surface = surface;
        _transport = transport;
        _logger = logger;
        _options = options ?? (() => new SeekTransportOptions());
    }

    /// <summary>Sessions currently pinned to the query-param strategy (diagnostics/tests).</summary>
    public IReadOnlyCollection<string> QueryParamSessions => _queryParamSessions;

    public void ExecuteMute(string sessionId) =>
        ExecuteGeneral(sessionId, GeneralCommandType.Mute, "Mute");

    public void ExecuteUnmute(string sessionId) =>
        ExecuteGeneral(sessionId, GeneralCommandType.Unmute, "Unmute");

    public void ExecuteSeek(string sessionId, long targetMs)
    {
        var ticks = targetMs * TimeSpan.TicksPerMillisecond;
        var useQueryParam = ResolveUseQueryParam(sessionId);

        _ = RunAsync(
            () => useQueryParam
                ? _transport.SendSeekQueryParamAsync(sessionId, ticks, CancellationToken.None)
                : _transport.SendSeekCommandAsync(sessionId, ticks, CancellationToken.None),
            $"Seek ({(useQueryParam ? "queryParam" : "command")}) session {sessionId} → {targetMs} ms ({ticks} ticks)");
    }

    /// <summary>BUG 2 failure signature: coordinator detected stop + restart-from-0 right after a seek.</summary>
    public void ReportSeekFailure(string sessionId)
    {
        if (_options().Strategy != SeekStrategy.Auto)
        {
            return;
        }

        if (_queryParamSessions.Add(sessionId))
        {
            _logger.LogWarning(
                "AngelFin seek failure signature detected on session {SessionId} (stop+restart after seek — "
                + "Moonfin Android TV known issue): permanently switching this session to the query-param HTTP seek strategy",
                sessionId);
        }
    }

    private bool ResolveUseQueryParam(string sessionId)
    {
        var strategy = _options().Strategy;
        switch (strategy)
        {
            case SeekStrategy.Command:
                return false;
            case SeekStrategy.QueryParam:
                if (HasHttpConfig())
                {
                    return true;
                }

                WarnMissingHttpConfig();
                return false;
            default:
                return _queryParamSessions.Contains(sessionId) && HasHttpConfig();
        }
    }

    private bool HasHttpConfig()
    {
        var options = _options();
        return !string.IsNullOrWhiteSpace(options.HttpBaseUrl) && !string.IsNullOrWhiteSpace(options.ApiKey);
    }

    private void WarnMissingHttpConfig()
    {
        if (_warnedMissingHttpConfig)
        {
            return;
        }

        _warnedMissingHttpConfig = true;
        _logger.LogWarning(
            "AngelFin SeekStrategy=queryParam but SeekHttpBaseUrl/JellyfinApiKey are not configured — "
            + "falling back to the internal playstate-command seek");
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
