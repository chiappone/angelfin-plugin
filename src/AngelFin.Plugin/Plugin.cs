using System;
using System.IO;
using AngelFin.Plugin.Execution;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Filters.Jcf;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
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
    IHasWebPages
{
    public const string PluginGuid = "b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10";

    /// <summary>
    /// Production AngelFin Community registry origin. Not user-configurable —
    /// all registry communication (browse, fetch, match, publish, reports,
    /// connection test) targets this single hosted app.
    /// </summary>
    public const string CommunityRegistryBaseUrl = "https://angelfin.media";

    private readonly ILogger<AngelFinPlugin> _logger;
    private readonly FilterLoader _filterLoader;
    private readonly PlaybackEnforcementCoordinator? _coordinator;

    /// <summary>
    /// PLG-073: random local installation identity sent as
    /// <c>X-AngelFin-Installation</c> on every Community API call (null when
    /// the identity could not be loaded/created — fail-open).
    /// </summary>
    private readonly string? _installationId;

    /// <summary>PLG-073: assembly informational version sent as <c>X-AngelFin-Version</c>.</summary>
    private readonly string _pluginVersion;

    public AngelFinPlugin(
        MediaBrowser.Controller.IServerApplicationPaths applicationPaths,
        MediaBrowser.Model.Serialization.IXmlSerializer xmlSerializer,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        ILogger<AngelFinPlugin> logger,
        IMediaEncoder? mediaEncoder = null,
        MediaBrowser.Model.Tasks.ITaskManager? taskManager = null)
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

        // PLG-108: generation configuration API uses this static handle (the
        // controller degrades to 503 without it — found in live validation
        // 0.4.18.0). Same directory the runner's IGenerationConfigStore uses.
        Api.AngelFinGenerationConfigRuntime.ConfigStore = new Generation.Config.GenerationConfigStore(
            Path.Combine(applicationPaths.DataPath, "angelfin", "generation"),
            msg => logger.LogWarning("AngelFin generation config: {Message}", msg));

        Api.AngelFinRuntime.CommunityDraftClientFactory = CreateCommunityDraftClientFactory();
        Api.AngelFinRuntime.CommunityReportClientFactory = CreateCommunityReportClientFactory();

        // PLG-073 analytics: persistent random installation identity under
        // DataPath/angelfin/installation-id.json (fail-open — telemetry off when
        // the identity cannot load/create). The id + version ride EVERY
        // Community request through the shared header handler regardless of
        // whether telemetry is enabled.
        var installationIdentity = Telemetry.InstallationIdentity.LoadOrCreate(
            applicationPaths.DataPath,
            msg => logger.LogWarning("AngelFin {Message}", msg));
        _installationId = installationIdentity.Id;
        _pluginVersion = Telemetry.TelemetryVersion.GetPluginVersion();

        // Telemetry is ENABLED by default (TelemetryEnabled defaults to true,
        // opt-out): when the user turns it off, both reporters make ZERO
        // outbound calls. The assembly informational version is reported
        // alongside the random installation id.
        var telemetryHttp = CreateCommunityHttpClient();
        var telemetryPlaybackReporter = new Telemetry.FilteredPlaybackReporter(
            telemetryHttp,
            () => Configuration.TelemetryEnabled,
            () => _installationId,
            _pluginVersion,
            TimeSpan.FromSeconds(60),
            msg => logger.LogWarning("AngelFin telemetry: {Message}", msg));
        Api.AngelFinRuntime.FilteredPlaybackReporter = telemetryPlaybackReporter;

        var telemetryHeartbeat = new Telemetry.TelemetryHeartbeatReporter(
            telemetryHttp,
            () => Configuration.TelemetryEnabled,
            () => _installationId,
            _pluginVersion,
            jellyfinVersion: null,
            msg => logger.LogWarning("AngelFin telemetry: {Message}", msg));
        telemetryHeartbeat.Start(Telemetry.TelemetryHeartbeatReporter.DefaultInterval);
        logger.LogInformation(
            "AngelFin telemetry {State} (installationId {InstallationId})",
            Configuration.TelemetryEnabled ? "ENABLED by default (opt-out)" : "disabled (checkbox off)",
            installationIdentity.IsAvailable ? "available" : "unavailable");

        // PLG-053: local persistence for returned Community publication
        // identities (dashboard Filters section) and the fail-closed publish
        // scope resolver (publish requires a publish-scoped device token; a
        // missing/revoked/read-only token never reaches the network).
        Api.AngelFinRuntime.CommunityPublicationStore = new Registry.CommunityPublicationStore(
            Path.Combine(applicationPaths.DataPath, "angelfin", "community"),
            msg => logger.LogWarning("AngelFin community publications: {Message}", msg));
        Api.AngelFinRuntime.PublishTokenResolver = ResolvePublishToken;

        // Filter timing synchronization (W1): persistent results/manual records/
        // settings + the playback hook. Created regardless of enforcement mode
        // so the dashboard manual-timing controls work; the playback correction
        // only applies when the coordinator is active.
        var synchronizationDirectory = Path.Combine(applicationPaths.DataPath, "angelfin", "synchronization");
        var synchronizationStore = new Synchronization.JsonSynchronizationStore(
            synchronizationDirectory,
            msg => logger.LogWarning("AngelFin synchronization: {Message}", msg));
        var synchronizationWarn = new Action<string>(
            msg => logger.LogWarning("AngelFin synchronization: {Message}", msg));

        // Wave 3: persistent analysis queue + stats store (used by the
        // scheduled task and the admin queue endpoints).
        Api.AngelFinRuntime.SynchronizationAnalysisQueue ??= new Synchronization.SynchronizationAnalysisQueue(
            synchronizationDirectory, synchronizationWarn);
        Api.AngelFinRuntime.SynchronizationAnalysisStats ??= new Synchronization.SynchronizationAnalysisStatsStore(
            synchronizationDirectory, synchronizationWarn);

        // Analysis resolves filter documents through this loader regardless of
        // whether playback enforcement is enabled.
        Api.AngelFinRuntime.Filters = _filterLoader;

        Func<Guid, string?> syncPathResolver = id =>
        {
            try
            {
                return libraryManager?.GetItemById(id)?.Path;
            }
            catch
            {
                return null;
            }
        };
        Func<Guid, long?> syncRuntimeResolver = id =>
        {
            try
            {
                var item = libraryManager?.GetItemById(id);
                if (item is MediaBrowser.Controller.Entities.IHasMediaSources hasSources)
                {
                    var sources = hasSources.GetMediaSources(false);
                    if (sources is not null)
                    {
                        foreach (var source in sources)
                        {
                            if (source?.RunTimeTicks is long ticks && ticks > 0)
                            {
                                return ticks / TimeSpan.TicksPerMillisecond;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Runtime resolution is best-effort.
            }

            return null;
        };
        Func<Guid, string?> syncTmdbResolver = id =>
        {
            try
            {
                var providerIds = libraryManager?.GetItemById(id)?.ProviderIds;
                if (providerIds is null)
                {
                    return null;
                }

                if (providerIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
                {
                    return tmdb;
                }

                foreach (var pair in providerIds)
                {
                    if (string.Equals(pair.Key, "tmdb", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        return pair.Value;
                    }
                }
            }
            catch
            {
                // TMDB id resolution is best-effort.
            }

            return null;
        };
        var synchronizationSubtitleSource = BuildSynchronizationSubtitleSource(
            Configuration, syncPathResolver, logger, synchronizationWarn);
        Api.AngelFinRuntime.SynchronizationSubtitleSource = synchronizationSubtitleSource;

        // Wave 5: optional audio sample provider (disabled by default behind
        // settings.EnableAudioAnalysis). Resolves Jellyfin's FFmpeg through
        // IMediaEncoder.EncoderPath and falls back to the configurable
        // ffmpegPath setting; the provider is only ever called from the
        // analysis path, never from playback.
        var synchronizationAudioSamples = new Synchronization.Audio.FfmpegAudioSampleProvider(
            () => mediaEncoder?.EncoderPath,
            () => synchronizationStore.LoadSettings().FfmpegPath,
            synchronizationWarn);

        var synchronizationService = new Synchronization.FilterSynchronizationService(
            synchronizationStore,
            settings: null,
            warn: synchronizationWarn,
            subtitleSource: synchronizationSubtitleSource,
            pathResolver: syncPathResolver,
            runtimeResolver: syncRuntimeResolver,
            audioSamples: synchronizationAudioSamples,
            tmdbResolver: syncTmdbResolver,
            analysisQueue: Api.AngelFinRuntime.SynchronizationAnalysisQueue,
            analysisTaskKicker: () =>
            {
                try
                {
                    taskManager?.QueueScheduledTask<SynchronizationAnalysisJellyfinTask>();
                }
                catch
                {
                    // Fail-open: the interval trigger still drains the queue.
                }
            });
        Api.AngelFinRuntime.SynchronizationStore = synchronizationStore;
        Api.AngelFinRuntime.SynchronizationService = synchronizationService;

        logger.LogInformation(
            "AngelFin plugin initialized. registryBaseUrl={RegistryBaseUrl} deviceToken={HasToken}",
            CommunityRegistryBaseUrl,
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
                MinSeverity = Math.Clamp(Configuration.MinSeverity, 1, 5),
                OnlyReviewed = Configuration.OnlyReviewed,
                EnforceLanguageMutesOnUnknownAudioTrack = Configuration.EnforceLanguageMutesOnUnknownAudioTrack,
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
                loggerFactory.CreateLogger<JellyfinSessionEventSource>(),
                libraryManager);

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
                MinSeverity = Math.Clamp(Configuration.MinSeverity, 1, 5),
                OnlyReviewed = Configuration.OnlyReviewed,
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

            // PLG-100: dashboard Generation section reads the persisted job queue.
            Api.AngelFinRuntime.GenerationDirectory = Path.Combine(
                applicationPaths.DataPath, "angelfin", "generation");

            // JCF sidecar fallback: resolve the playing item's file path via
            // ILibraryManager and import the sibling .jcf file (pure local
            // import — no external fetching).
            var jcfSidecarResolver = new JcfSidecarResolver(
                itemId =>
                {
                    try
                    {
                        return libraryManager.GetItemById(itemId)?.Path;
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "AngelFin JCF sidecar: failed to resolve item path for {ItemId}", itemId);
                        return null;
                    }
                },
                _filterLoader,
                loggerFactory.CreateLogger<JcfSidecarResolver>());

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
                userPreferencesStore: preferencesStore,
                jcfSidecarProvider: jcfSidecarResolver,
                synchronization: synchronizationService);

            coordinator.Start();
            _coordinator = coordinator;
        }
        else
        {
            logger.LogInformation("AngelFin playback enforcement is DISABLED by configuration.");
        }
    }

    // NOTE (live validation, 0.4.18.0): AngelFinPlugin deliberately does NOT
    // implement IPluginServiceRegistrator. Jellyfin 12.x PluginManager
    // .RegisterServices() Activator.CreateInstance()es EVERY
    // IPluginServiceRegistrator implementer in the assembly, which throws
    // MissingMethodException for this DI-only constructor and marks the whole
    // plugin Malfunctioned/Disabled. The registrations that used to live in
    // AngelFinPlugin.RegisterServices moved to Api/AngelFinServiceRegistrator
    // (which has a parameterless constructor).

    public override string Name => "AngelFin";

    public Func<Registry.ICommunityDraftClient?> CreateCommunityDraftClientFactory() => () =>
    {
        var token = Configuration.DeviceToken?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var http = CreateCommunityHttpClient();
        Registry.JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new Security.DeviceToken { Token = token });
        return new Registry.JellyfinCommunityDraftClient(http);
    };

    /// <summary>
    /// PLG-073: builds every plugin→Community HttpClient with the shared
    /// <see cref="Telemetry.CommunityHeaderHandler"/> (installation id, plugin
    /// version, background/user activity) so drafts, registry lookup, reports
    /// and telemetry clients all carry the headers. The bearer token is applied
    /// by the caller as before. Never throws.
    /// </summary>
    private System.Net.Http.HttpClient CreateCommunityHttpClient()
    {
        var handler = new Telemetry.CommunityHeaderHandler(() => _installationId, _pluginVersion)
        {
            InnerHandler = new System.Net.Http.HttpClientHandler()
        };
        return new System.Net.Http.HttpClient(handler)
        {
            BaseAddress = new Uri(CommunityRegistryBaseUrl + "/")
        };
    }

    /// <summary>
    /// PLG-055: Community report client factory for the dashboard Activity
    /// report action. Returns a client when the registry URL + token are
    /// configured, null in local-only mode (zero outbound report calls).
    /// Evaluated per call so configuration changes take effect without a
    /// restart; the token is attached but never logged.
    /// </summary>
    private Func<Registry.ICommunityReportClient?> CreateCommunityReportClientFactory() => () =>
    {
        var token = Configuration.DeviceToken?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var http = CreateCommunityHttpClient();
        return new Registry.JellyfinCommunityReportClient(http, new Security.DeviceToken { Token = token });
    };

    /// <summary>
    /// PLG-053: resolves the device token the dashboard publish action
    /// authorizes with, including its scope/state (ScopeGate). The token
    /// value is never logged. The plugin always claims read+publish for its
    /// device token (user decision — the scope select was removed); the
    /// registry still enforces the token's REAL scopes server-side, and a
    /// read-only token fails there with 403.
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
            Scope = Security.TokenScope.Publish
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

    /// <summary>
    /// Builds the wave-2 local subtitle source for synchronization analysis:
    /// embedded text tracks + sidecars via <see cref="Synchronization.JellyfinLocalSubtitleSource"/>,
    /// plus the subtitlecat acquisition fallback (used only when
    /// <c>enableSubtitlecatFallbackForSync</c> is set). Never throws.
    /// </summary>
    private static Synchronization.JellyfinLocalSubtitleSource BuildSynchronizationSubtitleSource(
        PluginConfiguration? configuration,
        Func<Guid, string?> pathResolver,
        ILogger logger,
        Action<string> warn)
    {
        try
        {
            var baseUrl = configuration?.SeekHttpBaseUrl?.TrimEnd('/') ?? string.Empty;
            var apiKey = configuration?.JellyfinApiKey ?? string.Empty;
            Generation.Subtitles.IMultiTrackEmbeddedSubtitleProvider? embedded = null;
            Generation.Subtitles.ISubtitleAcquisitionService? acquisition = null;
            if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(apiKey))
            {
                var http = new HttpClient();
                embedded = new Generation.Subtitles.JellyfinEmbeddedSubtitleProvider(http, baseUrl, apiKey, warn);
                acquisition = new Generation.Subtitles.SubtitleAcquisitionService(
                    embedded,
                    new Generation.Subtitles.SubtitlecatClient(http, log: warn),
                    new Generation.Subtitles.SubtitleAcquisitionOptions(),
                    warn);
            }

            return new Synchronization.JellyfinLocalSubtitleSource(embedded, acquisition, pathResolver, warn);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "AngelFin synchronization: subtitle source init failed ({Type})", ex.GetType().Name);
            return new Synchronization.JellyfinLocalSubtitleSource();
        }
    }

    public override string Description =>
        "Community-powered content filtering: mute or skip unwanted content during playback.";
    public override Guid Id => new(PluginGuid);

    /// <summary>The live enforcement pipeline, when enabled (null when disabled).</summary>
    public PlaybackEnforcementCoordinator? Coordinator => _coordinator;

    /// <summary>
    /// Jellyfin Dashboard integration: a single "AngelFin Settings" page —
    /// the standard plugin configuration form (Dashboard → Plugins → AngelFin,
    /// also a Dashboard-sidebar nav item). The former AngelFin Dashboard and
    /// Generate Filters menu items were merged into the settings page as the
    /// "Dashboard" and "Generate" sections, which populate themselves live
    /// from the plugin's MVC management UI (<c>/AngelFin</c>,
    /// <c>/AngelFin/generate</c> — routes and API endpoints unchanged).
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
        // It also carries the merged Dashboard/Generate sections' behavior
        // (card fetch, movie picker, queue polling, plugin form posts).
        new PluginPageInfo
        {
            Name = "angelfinsettingsjs",
            DisplayName = "AngelFin Settings JS",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.AngelFinSettingsPage.js"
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
    /// <summary>Scoped device token for registry authentication (PLG-051).</summary>
    public string DeviceToken { get; set; } = string.Empty;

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

    /// <summary>
    /// Minimum severity (1–5) enforced server-wide (default 1 = enforce all).
    /// </summary>
    public int MinSeverity { get; set; } = 1;

    /// <summary>
    /// When true, only entries marked <c>provenance.reviewed = true</c> are enforced.
    /// </summary>
    public bool OnlyReviewed { get; set; } = false;

    /// <summary>
    /// When true (default), language-category mutes continue enforcing when the
    /// active audio track language is unknown or tagged <c>und</c> instead of
    /// degrading to report-only (0 mute intervals).
    /// </summary>
    public bool EnforceLanguageMutesOnUnknownAudioTrack { get; set; } = true;

    public bool EnableLanguage { get; set; } = true;
    public bool EnableSexNudity { get; set; } = true;
    public bool EnableViolence { get; set; } = true;
    public bool EnableSubstances { get; set; } = false;
    public bool EnableMisc { get; set; } = true;

    /// <summary>
    /// PLG-073: anonymous usage telemetry, ENABLED by default (opt-out). When
    /// false the plugin sends ZERO telemetry requests (no heartbeat, no
    /// filtered-playback events). Normal Community API calls still carry the
    /// random installation id header (no hostname/IP/file paths/user identity).
    /// </summary>
    public bool TelemetryEnabled { get; set; } = true;
}
