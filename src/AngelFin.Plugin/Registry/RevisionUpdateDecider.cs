using System;

namespace AngelFin.Plugin.Enforcement;

/// <summary>Playback session state relevant to the revision update policy (§3.5).</summary>
public enum RevisionSessionState
{
    Playing,
    Idle
}

/// <summary>Decision produced by <see cref="RevisionUpdateDecider"/> (PLG-041).</summary>
public enum RevisionUpdateDecision
{
    /// <summary>Bind the new revision immediately (safe: no active session).</summary>
    ApplyNow,

    /// <summary>Defer binding until the next playback start for this work.</summary>
    ApplyAtNextPlayback,

    /// <summary>New revision is unknown or identical to the bound one.</summary>
    Ignore
}

/// <summary>
/// PLG-041: pure revision update policy (spec §3.5). A filter revision update
/// must NEVER be swapped into an active playing session — an active session
/// keeps the revision it started with, and an approved update is applied at
/// the next playback start. Idle (no active session for the work) → apply now.
/// </summary>
public static class RevisionUpdateDecider
{
    public static RevisionUpdateDecision Decide(
        string? currentlyBoundRevisionId,
        RevisionSessionState sessionState,
        string? newRevisionId)
    {
        if (string.IsNullOrWhiteSpace(newRevisionId))
        {
            return RevisionUpdateDecision.Ignore;
        }

        if (string.Equals(
                currentlyBoundRevisionId?.Trim(),
                newRevisionId.Trim(),
                StringComparison.Ordinal))
        {
            return RevisionUpdateDecision.Ignore;
        }

        return sessionState switch
        {
            RevisionSessionState.Playing => RevisionUpdateDecision.ApplyAtNextPlayback,
            RevisionSessionState.Idle => RevisionUpdateDecision.ApplyNow,
            _ => RevisionUpdateDecision.ApplyAtNextPlayback
        };
    }
}
