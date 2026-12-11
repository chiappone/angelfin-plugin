using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
using AngelFin.Plugin.Registry;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Process-wide handles the plugin API surface (PLG-024/PLG-025 controllers)
/// needs beyond the shared registries: the binding store, the per-user
/// preferences store and the filter loader. Populated once by the plugin entry
/// point; controllers degrade gracefully (404/empty sections) when unset
/// (e.g. in unit tests or when enforcement is disabled).
/// </summary>
public static class AngelFinRuntime
{
    public static IBindingStore? BindingStore { get; set; }

    public static IUserPreferencesStore? PreferencesStore { get; set; }

    public static FilterLoader? Filters { get; set; }

    /// <summary>
    /// PLG-100: generation data directory (jobs.json lives under it) for the
    /// dashboard's Generation section; null = generation not configured.
    /// </summary>
    public static string? GenerationDirectory { get; set; }

    /// <summary>
    /// PLG-105: filter data directory the dashboard deploy action writes
    /// fetched Community documents into (the FilterLoader hot-picks them up);
    /// null = deploy unavailable.
    /// </summary>
    public static string? FilterDataDirectory { get; set; }

    /// <summary>
    /// PLG-105: resolves a Community draft client when the registry URL + token
    /// are configured (live configuration — re-read on every call), null in
    /// local-only mode; null factory = Community actions unavailable.
    /// </summary>
    public static Func<ICommunityDraftClient?>? CommunityDraftClientFactory { get; set; }

    /// <summary>
    /// PLG-055: resolves a Community report client when the registry URL + token
    /// are configured (live configuration — re-read on every call), null in
    /// local-only mode (zero outbound report calls); null factory = report
    /// action unavailable.
    /// </summary>
    public static Func<ICommunityReportClient?>? CommunityReportClientFactory { get; set; }
}
