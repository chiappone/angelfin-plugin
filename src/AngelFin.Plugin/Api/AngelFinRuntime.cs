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
    /// PLG-105: resolves a Community draft client when a device token is
    /// configured (the registry URL is the hardcoded production app), null
    /// when no token is configured; null factory = Community actions unavailable.
    /// </summary>
    public static Func<ICommunityDraftClient?>? CommunityDraftClientFactory { get; set; }

    /// <summary>
    /// PLG-055: resolves a Community report client when a device token is
    /// configured (the registry URL is the hardcoded production app), null
    /// when no token is configured (zero outbound report calls); null factory =
    /// report action unavailable.
    /// </summary>
    public static Func<ICommunityReportClient?>? CommunityReportClientFactory { get; set; }

    /// <summary>
    /// PLG-053: local store of returned Community publication identities
    /// (filterId/revisionId/revision/etag/status/publishedAtUtc) for the
    /// dashboard Filters section; null = persistence unavailable (publish
    /// still works, identity is just not recorded).
    /// </summary>
    public static ICommunityPublicationStore? CommunityPublicationStore { get; set; }

    /// <summary>
    /// PLG-053: resolves the device token the dashboard publish action
    /// authorizes with (scope/state included — see <c>ScopeGate</c>). Re-read
    /// on every call so configuration changes take effect without a restart.
    /// When set, publishing fails closed on a missing/revoked/read-only token
    /// BEFORE any request is issued; null resolver = publish-scope gating not
    /// wired (local-only mode never reaches a publish request anyway).
    /// </summary>
    public static Func<Security.DeviceToken?>? PublishTokenResolver { get; set; }

    /// <summary>
    /// "AngelFin filter ready" tagline indicator service (wired once from DI).
    /// Null in unit tests and before the plugin's service graph resolves; every
    /// consumer treats null as "feature idle".
    /// </summary>
    public static Taglines.TaglineIndicatorService? TaglineIndicator { get; set; }

    /// <summary>
    /// Filter timing synchronization store (results/manual/settings under
    /// <c>DataPath/angelfin/synchronization/</c>). Null in unit tests that do
    /// not configure it; every consumer treats null as feature-idle.
    /// </summary>
    public static Synchronization.ISynchronizationStore? SynchronizationStore { get; set; }

    /// <summary>
    /// Filter timing synchronization service (playback hook + dashboard API).
    /// Null in unit tests / before plugin init; consumers degrade safely.
    /// </summary>
    public static Synchronization.IFilterSynchronizationService? SynchronizationService { get; set; }

    /// <summary>
    /// Wave 2: local subtitle source used by synchronization analysis
    /// (embedded text tracks, sidecars, optional subtitlecat fallback). Null in
    /// unit tests / before plugin init; analysis degrades to InsufficientEvidence.
    /// </summary>
    public static Synchronization.ILocalSubtitleSource? SynchronizationSubtitleSource { get; set; }

    /// <summary>
    /// Wave 3: persistent synchronization-analysis queue under
    /// <c>DataPath/angelfin/synchronization/analysis-queue.json</c>. Null in
    /// unit tests that do not configure it; consumers treat null as idle.
    /// </summary>
    public static Synchronization.SynchronizationAnalysisQueue? SynchronizationAnalysisQueue { get; set; }

    /// <summary>
    /// Wave 3: persistent summary statistics store
    /// (<c>analysis-stats.json</c>). Null in unit tests / before plugin init.
    /// </summary>
    public static Synchronization.SynchronizationAnalysisStatsStore? SynchronizationAnalysisStats { get; set; }

    /// <summary>
    /// Wave 5: benchmark coordinator (job files + bounded reports under
    /// <c>DataPath/angelfin/synchronization/benchmark/</c>). Null in unit
    /// tests that do not configure it; consumers treat null as idle.
    /// </summary>
    public static Synchronization.SyncBenchmarkCoordinator? SynchronizationBenchmark { get; set; }

    /// <summary>
    /// PLG-073: nullable filtered-playback telemetry reporter slot used by the
    /// playback enforcement hook. Null in unit tests / when telemetry is not
    /// wired; Record never throws and a disabled reporter makes zero outbound
    /// calls.
    /// </summary>
    public static Telemetry.IFilteredPlaybackReporter? FilteredPlaybackReporter { get; set; }

    /// <summary>
    /// Best-effort reconcile after a filter-affecting action (community fetch
    /// deploy, local filter delete, generation draft deploy). Never throws into
    /// the caller; a null service is a no-op.
    /// </summary>
    public static void ReconcileTaglinesBestEffort()
    {
        try
        {
            TaglineIndicator?.Reconcile();
        }
        catch
        {
            // Tagline indicator bookkeeping is best-effort; never break the action.
        }
    }
}
