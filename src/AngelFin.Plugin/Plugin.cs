using System;
using System.IO;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Scheduling;

namespace AngelFin.Plugin;

/// <summary>
/// AngelFin plugin entry point (PLG-001). Owns the filter-document loader
/// (PLG-002) and, since PLG-012/PLG-014, the live playback enforcement
/// pipeline: session events → playback clock → plan compiler → mute/skip
/// engines → Jellyfin session commands (Mute/Unmute/Seek).
/// </summary>
public class AngelFinPlugin :
    BasePlugin<PluginConfiguration>,
    IHasWebPages,
    IPluginServiceRegistrator
{
    public const string PluginGuid = "b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10";

    private readonly ILogger<AngelFinPlugin> _logger;
    private readonly FilterLoader _filterLoader;
    private readonly PlaybackEnforcementCoordinator? _coordinator;

    public AngelFinPlugin(
        MediaBrowser.Controller.IServerApplicationPaths applicationPaths,
        MediaBrowser.Model.Serialization.IXmlSerializer xmlSerializer,
        ISessionManager sessionManager,
        ILoggerFactory loggerFactory,
        ILogger<AngelFinPlugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        _filterLoader = new FilterLoader(logger, new FilterLoadOptions
        {
            FilterDataDirectory = Path.Combine(applicationPaths.DataPath, "angelfin", "filters")
        });

        // PLG-105: dashboard deploy writes fetched Community documents here
        // (the loader hot-picks them up) and Community actions resolve their
        // client from live configuration (local-only mode returns null).
        Api.AngelFinRuntime.FilterDataDirectory = Path.Combine(applicationPaths.DataPath, "angelfin", "filters");
        Api.AngelFinRuntime.CommunityDraftClientFactory = CreateCommunityDraftClientFactory();
        Api.AngelFinRuntime.CommunityReportClientFactory = CreateCommunityReportClientFactory();

        // PLG-053: local persistence for returned Community publication
        // identities (dashboard Filters section) and the fail-closed publish
        // scope resolver (publish requires a publish-scoped device token; a
        // missing/revoked/read-only token never reaches the network).
        Api.AngelFinRuntime.CommunityPublicationStore = new Registry.CommunityPublicationStore(
            Path.Combine(applicationPaths.DataPath, "angelfin", "community"),
            msg => logger.LogWarning("AngelFin community publications: {Message}", msg));
        Api.AngelFinRuntime.PublishTokenResolver = ResolvePublishToken;

        logger.LogInformation(
            "AngelFin plugin initialized. studioBaseUrl={StudioBaseUrl} registryBaseUrl={RegistryBaseUrl} deviceToken={HasToken}",
            Configuration.StudioBaseUrl,
            Configuration.RegistryBaseUrl,
            !string.IsNullOrWhiteSpace(Configuration.DeviceToken));

        // Eager-load filter documents from the plugin data dir; invalid docs are quarantined.
        var loadResult = _filterLoader.LoadFromDirectory();
        logger.LogInformation(
            "AngelFin filters loaded: {Loaded} valid, {Quarantined} quarantined",
            loadResult.Loaded.Count,
            loadResult.Quarantined.Count);

        if (Configuration.EnablePlaybackEnforcement)
        {
            var prefs = new FilterPreferences
            {
                Mode = Configuration.EnforcementMode,
                MuteLeadMs = Configuration.MuteLeadMs,
                MuteTailMs = Configuration.MuteTailMs,
                SkipLeadMs = Configuration.SkipLeadMs,
                SkipLandingMs = Configuration.SkipLandingMs,
                UserSeekGraceMs = (int)Math.Clamp(Configuration.UserSeekGraceMs, 0, 60_000),
                ClusterSkipGapMs = Configuration.ClusterSkipGapMs,
                Categories = new CategoryToggles
                {
                    Language = Configuration.EnableLanguage,
                    SexNudity = Configuration.EnableSexNudity,
                    Violence = Configuration.EnableViolence,
                    Substances = Configuration.EnableSubstances,
                    Misc = Configuration.EnableMisc
                }
            };

            var source = new JellyfinSessionEventSource(
                new JellyfinSessionPlaybackEvents(sessionManager),
                loggerFactory.CreateLogger<JellyfinSessionEventSource>());

            // PLG-030: per-user preference store under data/angelfin/prefs;
            // server defaults are seeded from the plugin configuration (and
            // still overridden by server-defaults.json when present).
            var seekOptions = new SeekTransportOptions
            {
                Strategy = ParseSeekStrategy(Configuration.SeekStrategy, logger),
                HttpBaseUrl = string.IsNullOrWhiteSpace(Configuration.SeekHttpBaseUrl)
                    ? null
                    : Configuration.SeekHttpBaseUrl,
                ApiKey = string.IsNullOrWhiteSpace(Configuration.JellyfinApiKey)
                    ? null
                    : Configuration.JellyfinApiKey
            };
            var bindingStore = new JsonBindingStore(
                Path.Combine(applicationPaths.DataPath, "angelfin", "bindings"),
                message => loggerFactory.CreateLogger<AngelFinPlugin>().LogWarning(
                    "AngelFin bindings: {Message}", message));
            var serverDefaults = new Preferences.FilterPreferences
            {
                MuteLeadMs = (int)Configuration.MuteLeadMs,
                MuteTailMs = (int)Configuration.MuteTailMs,
                SkipLeadMs = (int)Configuration.SkipLeadMs,
                SkipLandingMs = (int)Configuration.SkipLandingMs,
                UserSeekGraceMs = (int)Math.Clamp(Configuration.UserSeekGraceMs, 0, 60_000),
                ClusterSkipGapMs = (int)Configuration.ClusterSkipGapMs,
                Categories = new Dictionary<string, bool>
                {
                    ["language"] = Configuration.EnableLanguage,
                    ["sexNudity"] = Configuration.EnableSexNudity,
                    ["violence"] = Configuration.EnableViolence,
                    ["substances"] = Configuration.EnableSubstances,
                    ["misc"] = Configuration.EnableMisc
                },
                Mode = ParseFilterMode(Configuration.EnforcementMode)
            };
            var preferencesStore = new Preferences.JsonUserPreferencesStore(
                Path.Combine(applicationPaths.DataPath, "angelfin", "prefs"),
                serverDefaults,
                message => loggerFactory.CreateLogger<AngelFinPlugin>().LogWarning(
                    "AngelFin preferences: {Message}", message));

            // PLG-024: enable the pending-binding registry for the manual binding flow.
            PendingBindingRegistry.Shared.Configure(enabled: true);

            // PLG-024/PLG-025: expose runtime handles to the plugin API surface.
            Api.AngelFinRuntime.BindingStore = bindingStore;
            Api.AngelFinRuntime.PreferencesStore = preferencesStore;
            Api.AngelFinRuntime.Filters = _filterLoader;

            // PLG-100: dashboard Generation section reads the persisted job queue.
            Api.AngelFinRuntime.GenerationDirectory = Path.Combine(
                applicationPaths.DataPath, "angelfin", "generation");

            var coordinator = new PlaybackEnforcementCoordinator(
                source,
                _filterLoader,
                new JellyfinPlaybackCommandAdapter(
                    new JellyfinSessionCommandSurface(sessionManager),
                    loggerFactory.CreateLogger<JellyfinPlaybackCommandAdapter>(),
                    seekOptions),
                prefs,
                loggerFactory.CreateLogger<PlaybackEnforcementCoordinator>(),
                timeProvider: null,
                bindingStore: bindingStore,
                claimRegistry: ConfigureClaims(logger),
                userPreferencesStore: preferencesStore);

            coordinator.Start();
            _coordinator = coordinator;
        }
        else
        {
            logger.LogInformation("AngelFin playback enforcement is DISABLED by configuration.");
        }
    }

    /// <summary>
    /// PLG-044: plugin scheduled-task host wiring. Registers the shared
    /// scheduling core (serialization gate + dashboard progress registry) and
    /// every plugin-owned task as a Jellyfin <c>IScheduledTask</c> via the
    /// reusable <see cref="ScheduledTaskAdapter"/> wrapper pattern. New tasks
    /// are added by writing a Jellyfin-agnostic <c>IPluginScheduledTask</c>
    /// and calling <c>AddAngelFinScheduledTask&lt;T&gt;</c> here.
    /// </summary>
    public void RegisterServices(IServiceCollection services, MediaBrowser.Controller.IServerApplicationHost applicationHost)
    {
        services.AddAngelFinSchedulingCore();

        // PLG-043 consumer: library inventory scan runs as a scheduled task.
        // Paths resolve from the built provider (IServerApplicationPaths).
        services.AddSingleton<IJellyfinLibrarySource, JellyfinLibrarySource>();
        services.AddSingleton(sp => new LibraryInventoryService(
            sp.GetRequiredService<IJellyfinLibrarySource>(),
            Path.Combine(
                sp.GetRequiredService<MediaBrowser.Controller.IServerApplicationPaths>().DataPath,
                "angelfin",
                "inventory"),
            msg => sp.GetRequiredService<ILogger<AngelFinPlugin>>().LogWarning(
                "AngelFin inventory: {Message}", msg)));
        services.AddAngelFinScheduledTask<LibraryInventoryScanTask>();

        // PLG-100: real generation pipeline FIRST (AddAngelFinGenerationRunner
        // only TryAdds its not-configured placeholder, so this wins), then the
        // PLG-106 runner shell — persisted job queue + scheduled task driving
        // IGenerationPipeline stage by stage.
        services.AddAngelFinGenerationPipeline(
            sp => sp.GetRequiredService<MediaBrowser.Controller.IServerApplicationPaths>().DataPath,
            sp => (Configuration.SeekHttpBaseUrl.TrimEnd('/'), Configuration.JellyfinApiKey));
        services.AddAngelFinGenerationRunner(
            sp => Path.Combine(
                sp.GetRequiredService<MediaBrowser.Controller.IServerApplicationPaths>().DataPath,
                "angelfin",
                "generation"),
            sp => CreateCommunityDraftClientFactory());
    }

    public override string Name => "AngelFin";

    /// <summary>
    /// PLG-105: Community draft client factory for the generation ingest hook
    /// and the dashboard deploy/publish actions. Returns a client when the
    /// registry URL + token are configured, null in local-only mode (zero
    /// outbound calls). Evaluated per call so configuration changes take
    /// effect without a restart; the token is attached but never logged.
    /// </summary>
    private Func<Registry.ICommunityDraftClient?> CreateCommunityDraftClientFactory() => () =>
    {
        var baseUrl = Configuration.RegistryBaseUrl?.Trim().TrimEnd('/');
        var token = Configuration.DeviceToken?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) ||
            !Uri.TryCreate(baseUrl + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var http = new System.Net.Http.HttpClient { BaseAddress = baseUri };
        Registry.JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new Security.DeviceToken { Token = token });
        return new Registry.JellyfinCommunityDraftClient(http);
    };

    /// <summary>
    /// PLG-055: Community report client factory for the dashboard Activity
    /// report action. Returns a client when the registry URL + token are
    /// configured, null in local-only mode (zero outbound report calls).
    /// Evaluated per call so configuration changes take effect without a
    /// restart; the token is attached but never logged.
    /// </summary>
    private Func<Registry.ICommunityReportClient?> CreateCommunityReportClientFactory() => () =>
    {
        var baseUrl = Configuration.RegistryBaseUrl?.Trim().TrimEnd('/');
        var token = Configuration.DeviceToken?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) ||
            !Uri.TryCreate(baseUrl + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var http = new System.Net.Http.HttpClient { BaseAddress = baseUri };
        return new Registry.JellyfinCommunityReportClient(http, new Security.DeviceToken { Token = token });
    };

    /// <summary>
    /// PLG-053: resolves the device token the dashboard publish action
    /// authorizes with, including its scope/state (ScopeGate). The token
    /// value is never logged. Scope comes from the DeviceTokenScope config
    /// (default "read" — publish fails closed until the admin grants it).
    /// </summary>
    private Security.DeviceToken? ResolvePublishToken()
    {
        var token = Configuration.DeviceToken?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return new Security.DeviceToken
        {
            Token = token,
            Scope = string.Equals(Configuration.DeviceTokenScope?.Trim(), "publish", StringComparison.OrdinalIgnoreCase)
                ? Security.TokenScope.Publish
                : Security.TokenScope.Read
        };
    }

    /// <summary>PLG-061: configure the session-claim registry (watcher mutual exclusion).</summary>
    private SessionClaimRegistry ConfigureClaims(ILogger logger)
    {
        SessionClaimRegistry.Shared.Configure(
            Configuration.ClaimSessions,
            Path.Combine(ApplicationPaths.DataPath, "angelfin"));
        logger.LogInformation(
            "AngelFin session claims {State} (watcher mutual exclusion, PLG-061)",
            Configuration.ClaimSessions ? "ENABLED" : "DISABLED");
        return SessionClaimRegistry.Shared;
    }

    /// <summary>Parses the EnforcementMode config string into the preferences FilterMode (PLG-030).</summary>
    private static Preferences.FilterMode ParseFilterMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "report-only" or "reportonly" or "report_only" => Preferences.FilterMode.ReportOnly,
        "notify" => Preferences.FilterMode.Notify,
        _ => Preferences.FilterMode.Enforce
    };

    /// <summary>Parses the SeekStrategy config string (BUG 2).</summary>
    private static SeekStrategy ParseSeekStrategy(string? value, ILogger logger)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "auto":
            case null:
            case "":
                return SeekStrategy.Auto;
            case "command":
                return SeekStrategy.Command;
            case "queryparam":
            case "query-param":
                return SeekStrategy.QueryParam;
            default:
                logger.LogWarning(
                    "AngelFin unknown SeekStrategy '{Value}' — falling back to 'auto'", value);
                return SeekStrategy.Auto;
        }
    }

    public override string Description =>
        "Community-powered content filtering: mute or skip unwanted content during playback.";
    public override Guid Id => new(PluginGuid);

    /// <summary>The live enforcement pipeline, when enabled (null when disabled).</summary>
    public PlaybackEnforcementCoordinator? Coordinator => _coordinator;

    /// <summary>
    /// Jellyfin Dashboard integration: the "AngelFin Settings" page is the
    /// standard plugin configuration form (Dashboard → Plugins → AngelFin),
    /// and the "AngelFin Dashboard" page is the Dashboard-sidebar nav item
    /// (EnableInMainMenu) that redirects into the plugin's management UI at
    /// <c>/AngelFin</c>.
    /// </summary>
    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "AngelFinSettings",
            DisplayName = "AngelFin Settings",
            EnableInMainMenu = true,
            MenuIcon = "settings",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.AngelFinSettingsPage.html"
        },
        // The settings page's behavior lives in a separate JS module loaded via
        // data-controller="__plugin/angelfinsettingsjs" (OpenSubtitles convention).
        new PluginPageInfo
        {
            Name = "angelfinsettingsjs",
            DisplayName = "AngelFin Settings JS",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.AngelFinSettingsPage.js"
        },
        new PluginPageInfo
        {
            Name = "AngelFin",
            DisplayName = "AngelFin Dashboard",
            EnableInMainMenu = true,
            MenuIcon = "filter_alt",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.AngelFinDashboardPage.html"
        }
    ];
}

/// <summary>
/// Plugin configuration page fields (PLG-001) plus the PLG-012/PLG-014
/// enforcement toggle and playback preferences.
/// NOTE: EnablePlaybackEnforcement currently defaults to TRUE for the live
/// PLG-012/PLG-014 test phase — flip to false before general release.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Base URL of the local AngelFin Studio instance (authoring).</summary>
    public string StudioBaseUrl { get; set; } = string.Empty;

    /// <summary>Base URL of the AngelFin Community registry (placeholder in v1 skeleton).</summary>
    public string RegistryBaseUrl { get; set; } = string.Empty;

    /// <summary>Scoped device token for registry authentication (PLG-051).</summary>
    public string DeviceToken { get; set; } = string.Empty;

    /// <summary>
    /// PLG-053: scope granted to the configured device token — "read" (default;
    /// publishing to Community fails closed) or "publish" (also allows the
    /// dashboard publish action). Unknown values are treated as read.
    /// </summary>
    public string DeviceTokenScope { get; set; } = "read";

    /// <summary>Master toggle for live mute/skip enforcement. TRUE while testing (PLG-012/PLG-014).</summary>
    public bool EnablePlaybackEnforcement { get; set; } = true;

    /// <summary>
    /// Global enforcement mode (PLG-031, spec §4): "enforce" (default) executes
    /// commands; "report-only" logs every would-be action and sends nothing;
    /// "notify" is reserved (behaves as report-only until a client-capability
    /// probe exists). Unknown values fall back to enforce with a warning.
    /// </summary>
    public string EnforcementMode { get; set; } = "enforce";

    /// <summary>
    /// PLG-061: when true (default), the plugin claims sessions it owns so the
    /// Angelfin app's Node mute-watcher stands down (docs/MUTUAL-EXCLUSION.md).
    /// Set false only when the watcher is disabled.
    /// </summary>
    public bool ClaimSessions { get; set; } = true;

    public long MuteLeadMs { get; set; } = 1500;
    public long MuteTailMs { get; set; } = 200;
    public long SkipLeadMs { get; set; } = 800;
    public long SkipLandingMs { get; set; } = 500;
    public long ClusterSkipGapMs { get; set; } = 60000;

    /// <summary>
    /// Grace period (ms) after a manual user seek during which skip firing is
    /// suppressed, so user seeks inside/near skip blocks are not bounced (BUG 1).
    /// </summary>
    public long UserSeekGraceMs { get; set; } = 10_000;

    /// <summary>
    /// Seek command strategy (BUG 2, Fire TV): "auto" (default) = internal
    /// command, switching a session to query-param HTTP on a detected
    /// stop/restart failure; "command" = always internal; "queryParam" =
    /// always POST /Sessions/{id}/Playing/Seek?seekPositionTicks=N.
    /// </summary>
    public string SeekStrategy { get; set; } = "auto";

    /// <summary>Loopback base URL of the local Jellyfin API for the query-param seek leg.</summary>
    public string SeekHttpBaseUrl { get; set; } = string.Empty;

    /// <summary>Jellyfin API key used for the query-param seek leg (do not commit real keys).</summary>
    public string JellyfinApiKey { get; set; } = string.Empty;

    public bool EnableLanguage { get; set; } = true;
    public bool EnableSexNudity { get; set; } = true;
    public bool EnableViolence { get; set; } = true;
    public bool EnableSubstances { get; set; } = false;
    public bool EnableMisc { get; set; } = true;
}
