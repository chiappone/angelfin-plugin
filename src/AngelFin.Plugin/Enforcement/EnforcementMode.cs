using System;

namespace AngelFin.Plugin.Enforcement;

/// <summary>
/// Enforcement modes (spec §4, PLG-031):
/// - <see cref="Enforce"/>: execute mute/unmute/seek commands (original behavior);
/// - <see cref="ReportOnly"/>: evaluate everything and log "would have ..." intents,
///   execute NOTHING (no mute/unmute/seek reaches the client);
/// - <see cref="Notify"/>: reserved — only valid once the client capability probe
///   exists. Implemented as report-only for now (see EnforcementModeGate).
/// </summary>
public enum EnforcementMode
{
    Enforce,
    ReportOnly,
    Notify
}

/// <summary>Parses the FilterPreferences.Mode string into an <see cref="EnforcementMode"/>.</summary>
public static class EnforcementModeParser
{
    /// <summary>
    /// Parse a mode string. Recognized values: "enforce", "report-only",
    /// "reportonly", "notify". Null/empty defaults to <see cref="EnforcementMode.Enforce"/>
    /// (back-compat with existing preference documents). Unknown values fall
    /// back to Enforce (the caller is expected to log a warning).
    /// </summary>
    public static bool TryParse(string? value, out EnforcementMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null:
            case "":
            case "enforce":
                mode = EnforcementMode.Enforce;
                return true;
            case "report-only":
            case "reportonly":
            case "report_only":
                mode = EnforcementMode.ReportOnly;
                return true;
            case "notify":
                mode = EnforcementMode.Notify;
                return true;
            default:
                mode = EnforcementMode.Enforce;
                return false;
        }
    }
}
