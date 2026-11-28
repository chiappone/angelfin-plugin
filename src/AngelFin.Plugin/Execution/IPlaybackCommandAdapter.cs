using System;

namespace AngelFin.Plugin.Execution;

/// <summary>
/// Abstraction the enforcement coordinator uses to drive playback on a client
/// session (PLG-012/PLG-014). The pure engines raise intents; this interface
/// executes them. The production implementation is the Jellyfin-coupled
/// <c>JellyfinSessionCommandAdapter</c> (Session/); tests use a recording fake.
/// </summary>
public interface IPlaybackCommandAdapter
{
    /// <summary>Mute the session's audio (plugin-issued mute).</summary>
    void ExecuteMute(string sessionId);

    /// <summary>Release a plugin-issued mute.</summary>
    void ExecuteUnmute(string sessionId);

    /// <summary>
    /// Seek the session to <paramref name="targetMs"/> (milliseconds from the
    /// start of the item). The Jellyfin adapter MUST convert to ticks
    /// (ms × 10,000) and use the query-param Seek form — the JSON-body form
    /// returns 204 but is silently ignored by Moonfin (verified live).
    /// </summary>
    void ExecuteSeek(string sessionId, long targetMs);
}
