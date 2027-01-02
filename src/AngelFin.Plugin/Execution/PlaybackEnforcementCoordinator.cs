using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Filters.Jcf;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Preferences;
using FilterPreferences = AngelFin.Plugin.Planning.FilterPreferences;
using AngelFin.Plugin.Session;
using AngelFin.Plugin.Synchronization;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Execution;

/// <summary>
/// Wires the full enforcement pipeline (PLG-012/PLG-014):
///
///   ISessionEventSource → (coordinator) → per-session PlaybackClock →
///   PlaybackPlanCompiler (+ category-aware skip clustering) →
///   Mute/SkipExecutionEngines → IPlaybackCommandAdapter.
///
/// One instance per server. Maintains per-session engine/clock state; a
/// session picks up a compiled plan on PlaybackStart (or lazily on the first
/// progress event, covering sessions already running at plugin start) when a
/// filter document matches the playing item by TMDB/IMDB provider id.
///
/// Timing/pause/seek semantics:
/// - progress reports reconcile the per-session clock; the skip engine gets
///   OnPositionReport (clears seek-in-flight, re-arms backward-seek intervals)
///   before Evaluate;
/// - a clock-detected seek resets the mute engine (releasing any plugin-owned
///   mute — reconciliation after our own skip seeks or user seeks);
/// - pause holds the clock; stopped tears the session state down and releases
///   plugin-owned mutes (engine Reset → Unmute intent).
/// </summary>
public sealed class PlaybackEnforcementCoordinator : IDisposable
{
    private readonly ISessionEventSource _source;
    private readonly FilterLoader _filterLoader;
    private readonly IPlaybackCommandAdapter _adapter;
    private readonly FilterPreferences _prefs;
    private readonly EnforcementMode _mode;
    private readonly ILogger<PlaybackEnforcementCoordinator> _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, SessionEnforcementState> _sessions = new(StringComparer.Ordinal);
    private readonly AudioTrackBindingService _audioBinding = new();
    private readonly SessionLifecycleManager _lifecycle = new();
    private readonly ITimeProvider _timeProvider;

    /// <summary>PLG-022: persisted filter↔media-source bindings (null disables persistence).</summary>
    private readonly IBindingStore? _bindings;

    /// <summary>PLG-061: claimed (plugin-owned) sessions for watcher mutual exclusion.</summary>
    private readonly SessionClaimRegistry _claims;

    /// <summary>PLG-030: per-user preference resolution (null = server-wide preferences only).</summary>
    private readonly IUserPreferencesStore? _userPrefs;

    /// <summary>Per-item JCF sidecar fallback (null disables sidecar matching).</summary>
    private readonly IJcfSidecarProvider? _jcfSidecarProvider;

    /// <summary>Filter timing synchronization (null = feature off, no correction applied).</summary>
    private readonly IFilterSynchronizationService? _synchronization;

    /// <summary>Stop within this window after a plugin seek, followed by a restart from ~0, is the Fire TV seek-failure signature (BUG 2).</summary>
    private static readonly TimeSpan SeekFailureWindow = TimeSpan.FromSeconds(15);

    /// <summary>BUG 2: per-session seek-failure tracking (survives lifecycle teardown so stop→restart is visible).</summary>
    private readonly Dictionary<string, (DateTimeOffset SeekIssuedUtc, bool Pending)> _seekFailureTracker =
        new(StringComparer.Ordinal);

    public PlaybackEnforcementCoordinator(
        ISessionEventSource source,
        FilterLoader filterLoader,
        IPlaybackCommandAdapter adapter,
        FilterPreferences? preferences,
        ILogger<PlaybackEnforcementCoordinator> logger,
        ITimeProvider? timeProvider = null,
        IBindingStore? bindingStore = null,
        SessionClaimRegistry? claimRegistry = null,
        IUserPreferencesStore? userPreferencesStore = null,
        IJcfSidecarProvider? jcfSidecarProvider = null,
        IFilterSynchronizationService? synchronization = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _filterLoader = filterLoader ?? throw new ArgumentNullException(nameof(filterLoader));
        _prefs = preferences ?? new FilterPreferences();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? SystemTimeProvider.Instance;
        _bindings = bindingStore;
        _claims = claimRegistry ?? new SessionClaimRegistry();
        _userPrefs = userPreferencesStore;
        _jcfSidecarProvider = jcfSidecarProvider;
        _synchronization = synchronization;

        // PLG-031 (spec §4): mode support. Mode filtering happens at the
        // adapter boundary — the engines stay pure and evaluate identically
        // in every mode. Non-enforce modes wrap the adapter in a gate that
        // logs "would have ..." intents and executes nothing.
        if (!EnforcementModeParser.TryParse(_prefs.Mode, out var mode))
        {
            _logger.LogWarning(
                "AngelFin unknown enforcement mode '{Mode}' — falling back to 'enforce'", _prefs.Mode);
        }

        _mode = mode;
        if (_mode == EnforcementMode.Enforce)
        {
            _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        }
        else
        {
            _adapter = new EnforcementModeGate(
                adapter ?? throw new ArgumentNullException(nameof(adapter)), _mode, _logger);
            _logger.LogInformation(
                "AngelFin enforcement mode '{Mode}' active — commands are logged, never executed",
                _mode);
        }
        // PLG-042: lifecycle state machine drives teardown exactly once per
        // session — on stop, session end, or plugin unload (TearDownAll).
        _lifecycle.SessionTornDown += OnLifecycleTornDown;
    }

    private void OnLifecycleTornDown(string sessionId, SessionLifecycleState reason)
    {
        SessionEnforcementState? state;
        lock (_lock)
        {
            _sessions.Remove(sessionId, out state);
        }

        if (state is not null)
        {
            _logger.LogInformation(
                "AngelFin enforcement torn down for session {SessionId} (lifecycle={Lifecycle})",
                sessionId, reason);
            state.TearDown(_adapter, _logger);
        }

        // PLG-061: we no longer own this session — release the watcher claim.
        _claims.Release(sessionId);
    }

    /// <summary>Resolved enforcement mode (diagnostics/tests).</summary>
    public EnforcementMode Mode => _mode;

    /// <summary>Session ids currently being enforced (diagnostics/tests).</summary>
    public IReadOnlyList<string> ActiveSessions
    {
        get
        {
            lock (_lock)
            {
                return _sessions.Keys.ToList();
            }
        }
    }

    public void Start()
    {
        _source.SnapshotReceived += OnSnapshot;
        _source.Start();
        _logger.LogInformation(
            "AngelFin enforcement active: muteLead={MuteLeadMs}ms muteTail={MuteTailMs}ms " +
            "skipLead={SkipLeadMs}ms landing={SkipLandingMs}ms clusterGap={ClusterSkipGapMs}ms " +
            "categories=[{Categories}]",
            _prefs.MuteLeadMs, _prefs.MuteTailMs, _prefs.SkipLeadMs, _prefs.SkipLandingMs,
            _prefs.ClusterSkipGapMs,
            string.Join(",", _prefs.Categories is null
                ? Array.Empty<string>()
                : new[] { "language", "sexNudity", "violence", "substances", "misc" }
                    .Where(_prefs.Categories.IsEnabled)));
    }

    private void OnSnapshot(SessionSnapshot snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        // PLG-042: advance the per-session lifecycle state machine first; a
        // terminal transition (stop / session end) synchronously tears the
        // enforcement state down via OnLifecycleTornDown (exactly once).
        _lifecycle.Observe(snapshot);

        try
        {
            switch (snapshot.EventType)
            {
                case SessionEventType.PlaybackStart:
                    HandleStart(snapshot);
                    break;
                case SessionEventType.PlaybackProgress:
                    HandleProgress(snapshot);
                    break;
                case SessionEventType.PlaybackStopped:
                    HandleStopped(snapshot);
                    break;
            }
        }
        catch (Exception ex)
        {
            // A coordinator bug must never break the host's event pipeline.
            _logger.LogError(ex, "AngelFin enforcement error on {EventType} for session {SessionId}",
                snapshot.EventType, snapshot.SessionId);
        }
    }

    private void HandleStart(SessionSnapshot snapshot)
    {
        // BUG 2 failure signature, phase 2: a PlaybackStart shortly after a
        // stop that followed a plugin seek, restarting from ~0, is the Fire TV
        // stop/restart response to the internal playstate-command seek.
        bool reportFailure;
        lock (_lock)
        {
            reportFailure = _seekFailureTracker.TryGetValue(snapshot.SessionId, out var tracker)
                && tracker.Pending
                && (snapshot.PositionTicks is null || snapshot.PositionTicks < 10_000_000); // < 1 s
            _seekFailureTracker.Remove(snapshot.SessionId);
        }

        if (reportFailure)
        {
            _logger.LogWarning(
                "AngelFin seek failure signature on session {SessionId}: playback stopped and restarted from ~0 "
                + "after a plugin seek (Moonfin Android TV known issue)",
                snapshot.SessionId);
            if (_adapter is ISeekFailureSink sink)
            {
                sink.ReportSeekFailure(snapshot.SessionId);
            }
        }

        SessionEnforcementState? previous;
        lock (_lock)
        {
            previous = DetachLocked(snapshot.SessionId);
        }

        previous?.TearDown(_adapter, _logger);
        EnsureState(snapshot, reset: true);
    }

    private void HandleProgress(SessionSnapshot snapshot)
    {
        var state = EnsureState(snapshot, reset: false);
        if (state is null)
        {
            return;
        }

        // PLG-042: progress for a session that already stopped/ended (late
        // duplicate events) must not resurrect enforcement state.
        var lifecycleState = _lifecycle.GetState(snapshot.SessionId);
        if (lifecycleState is SessionLifecycleState.Stopped or SessionLifecycleState.Ended)
        {
            return;
        }

        // PLG-023: an audio track change mid-session re-evaluates the language
        // binding; a flipped decision rebuilds the plan (degraded language
        // mutes are dropped report-only, or reinstated when it recovers).
        if (state.AudioStreamIndex != snapshot.AudioStreamIndex
            || !state.AudioLanguages.SequenceEqual(
                snapshot.AudioLanguages, StringComparer.OrdinalIgnoreCase)
            || !state.AudioTracks.SequenceEqual(snapshot.AudioTracks))
        {
            var m = ResolveMatch(snapshot);
            var newStatus = m is null
                ? state.BindingStatus
                : _audioBinding.Evaluate(
                    snapshot,
                    (m.Episode is null ? m.Document : EffectiveTimeline.ForEpisode(m.Document, m.Episode))
                        .Edition?.AudioLanguage,
                    _prefs.EnforceLanguageMutesOnUnknownAudioTrack).Status;

            if (newStatus != state.BindingStatus)
            {
                _logger.LogInformation(
                    "AngelFin audio track changed on session {SessionId} — binding {Old} → {New}, rebuilding plan",
                    snapshot.SessionId, state.BindingStatus, newStatus);

                SessionEnforcementState? old;
                lock (_lock)
                {
                    _sessions.Remove(snapshot.SessionId, out old);
                }

                old?.TearDown(_adapter, _logger);
                state = EnsureState(snapshot, reset: true);
                if (state is null)
                {
                    return;
                }
            }
            else
            {
                state.AudioStreamIndex = snapshot.AudioStreamIndex;
                state.AudioLanguages = snapshot.AudioLanguages.ToList();
                state.AudioTracks = snapshot.AudioTracks.ToList();
            }
        }

        // BUG 2 (Fire TV seek fallback): capture whether a PLUGIN seek was in
        // flight before any reconciliation — if the clock then flags a seek,
        // it was caused by us, not by the user.
        var pluginSeekInFlight = state.Skip.SeekInFlight;

        if (snapshot.PositionTicks is long reportedTicksForClock)
        {
            state.Clock.OnReport(reportedTicksForClock, snapshot.ObservedAtUtc);
        }

        if (snapshot.IsPaused == true)
        {
            state.Clock.Pause();
        }

        // A clock-detected seek reconciles the mute engine: release any
        // plugin-owned mute and clear segment memory. Distinguish USER seeks
        // (skip engine had nothing in flight) from our own skip seeks: a user
        // seek starts the skip-engine grace period (BUG 1) so manual seeks
        // inside/near skip blocks are not bounced forward.
        if (state.Clock.SeekCount != state.LastSeekCount)
        {
            state.LastSeekCount = state.Clock.SeekCount;
            _logger.LogInformation("AngelFin seek detected on session {SessionId} — resetting mute state", snapshot.SessionId);
            state.Mute.Reset();

            if (!pluginSeekInFlight)
            {
                var landedMs = snapshot.PositionTicks is long landedTicks
                    ? landedTicks / TimeSpan.TicksPerMillisecond
                    : (state.Clock.EstimateTicks() ?? 0) / TimeSpan.TicksPerMillisecond;
                _logger.LogInformation(
                    "AngelFin user seek on session {SessionId} → {LandedMs} ms — skip grace {GraceMs} ms active",
                    snapshot.SessionId, landedMs, _prefs.UserSeekGraceMs);
                state.Skip.OnUserSeek(landedMs);
            }
        }

        var estimateTicks = state.Clock.EstimateTicks();
        if (estimateTicks is not long estimate)
        {
            return; // invalid clock (no anchor yet / stale / invalidated)
        }

        var positionMs = estimate / TimeSpan.TicksPerMillisecond;

        if (snapshot.PositionTicks is long reportedTicks)
        {
            state.Skip.OnPositionReportTicks(reportedTicks);
        }

        var seek = state.Skip.Evaluate(positionMs);
        if (seek is SeekCommand command)
        {
            _logger.LogInformation(
                "AngelFin SKIP: session {SessionId} seek → {TargetMs} ms (trigger position {PositionMs} ms)",
                snapshot.SessionId, command.TargetMs, positionMs);
            RecordActivity("SKIP", snapshot.SessionId, state.FilterTitle, positionMs, state.ReportOnly);
            RecordSeekIssued(snapshot.SessionId);
            state.Adapter.ExecuteSeek(snapshot.SessionId, command.TargetMs);
        }

        state.Mute.Evaluate(positionMs);
    }

    private void HandleStopped(SessionSnapshot snapshot)
    {
        // BUG 2 failure signature, phase 1: playback stopped within the
        // detection window after a plugin-issued seek. If the next
        // PlaybackStart restarts from ~0, ReportSeekFailure switches the
        // session to the query-param seek strategy (Moonfin Android TV).
        lock (_lock)
        {
            if (_seekFailureTracker.TryGetValue(snapshot.SessionId, out var tracker)
                && _timeProvider.UtcNow - tracker.SeekIssuedUtc <= SeekFailureWindow)
            {
                tracker.Pending = true;
                _seekFailureTracker[snapshot.SessionId] = tracker;
            }
        }

        // Teardown already happened synchronously via the lifecycle manager's
        // SessionTornDown event (PLG-042) — exactly once, idempotent on
        // repeated stop events.
        _logger.LogInformation("AngelFin enforcement stopped for session {SessionId}", snapshot.SessionId);
    }

    /// <summary>
    /// Create per-session state if a filter matches the playing item.
    /// <paramref name="reset"/> (PlaybackStart) always tears down any previous
    /// state first; progress events only create state when none exists (covers
    /// sessions already playing when the plugin started).
    /// </summary>
    private SessionEnforcementState? EnsureState(SessionSnapshot snapshot, bool reset)
    {
        lock (_lock)
        {
            if (!reset && _sessions.TryGetValue(snapshot.SessionId, out var existing))
            {
                return existing;
            }

            var match = ResolveMatch(snapshot);
            if (match is null)
            {
                return null;
            }

            var document = match.Document;
            var episode = match.Episode;
            var decision = match.Decision;
            // v3 series documents enforce through the matched episode block:
            // EffectiveTimeline projects it onto a movie-shaped document so all
            // edition-dependent behavior (plan compile, warnings, audio binding,
            // bindings, title) uses the episode's edition/entries.
            var timeline = episode is null ? document : EffectiveTimeline.ForEpisode(document, episode);
            // Filter synchronization (W1): resolve + apply the effective timing
            // correction to a COPY of the timeline before the plan is compiled.
            // `timeline` stays the pre-sync timeline for bindings/title/audio;
            // only the plan compile consumes `enforceTimeline`.
            var enforceTimeline = timeline;
            var syncState = SynchronizationState.NotAnalyzed;
            if (_synchronization is not null)
            {
                var episodeKey = episode is not null
                    && episode.SeasonNumber is int seasonNumber
                    && episode.EpisodeNumber is int episodeNumber
                    ? $"S{seasonNumber:00}E{episodeNumber:00}"
                    : string.Empty;
                var syncContext = new AngelFin.Plugin.Synchronization.SynchronizationContext(
                    snapshot.ItemId,
                    snapshot.MediaSourceId ?? string.Empty,
                    episodeKey,
                    snapshot.RuntimeMs,
                    snapshot.AudioStreamIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    string.Empty);

                SynchronizationApplication applied;
                try
                {
                    applied = _synchronization.ApplyForPlayback(syncContext, timeline);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "AngelFin synchronization failed for session {SessionId} — degrading to identity",
                        snapshot.SessionId);
                    applied = SynchronizationApplication.Identity(timeline, "synchronization error");
                }

                enforceTimeline = applied.Document ?? timeline;
                syncState = applied.State;
                _logger.LogInformation(
                    "AngelFin synchronization: session {SessionId} {State} method={Method} offset={OffsetMs}ms scale={ScaleFactor:0.######} applied={Applied} adjustments={Adjustments} note={Note}",
                    snapshot.SessionId, applied.State, applied.Method, applied.OffsetMs, applied.ScaleFactor,
                    applied.Applied, applied.AdjustmentCount, applied.Note ?? string.Empty);
                if (applied.RequiresReview)
                {
                    _logger.LogWarning(
                        "AngelFin synchronization requires review for session {SessionId}: {State} method={Method} offset={OffsetMs}ms scale={ScaleFactor:0.000000} note={Note}",
                        snapshot.SessionId, applied.State, applied.Method, applied.OffsetMs, applied.ScaleFactor,
                        applied.Note ?? string.Empty);
                }

                // Wave 7: when a match has no current analysis result, queue it
                // for background analysis (cheap; never analyzes inline).
                try
                {
                    _synchronization.TryEnqueueForPlayback(syncContext, timeline, episodeKey, document);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex,
                        "AngelFin synchronization playback enqueue failed for session {SessionId}",
                        snapshot.SessionId);
                }
            }

            var filterTitle = episode is not null
                ? $"{document.Work.Title} S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}"
                : document.Work.Title ?? document.FilterId;

            // PLG-030: resolve the effective preferences for this session's user
            // (per-user file merged over server defaults; falls back to the
            // server-wide preferences when no store/user is known).
            var prefs = ResolveEffectivePrefs(snapshot.UserId);
            var sessionMode = EnforcementModeParser.TryParse(prefs.Mode, out var parsedMode)
                ? parsedMode
                : EnforcementMode.Enforce;

            // PLG-021: an unconfirmed match NEVER enforces — report-only mode
            // (log what would fire, act on nothing) until the user accepts a
            // manual binding (PLG-022/PLG-024). PLG-030: a user mode other than
            // enforce gates this session at the adapter boundary the same way.
            var enforceAllowed = decision.EnforceAllowed && sessionMode == EnforcementMode.Enforce;
            IPlaybackCommandAdapter sessionAdapter = _adapter;
            if (!enforceAllowed)
            {
                // Unconfirmed match (or user preference / server mode != enforce):
                // intercept all commands at the adapter boundary.
                var gateMode = sessionMode == EnforcementMode.Enforce
                    ? EnforcementMode.ReportOnly
                    : sessionMode;
                sessionAdapter = new EnforcementModeGate(_adapter, gateMode, _logger);
            }

            if (!decision.EnforceAllowed)
            {
                _logger.LogWarning(
                    "AngelFin match UNCONFIRMED for session {SessionId} (filter {FilterId}): {Reason} — " +
                    "REPORT-ONLY: would-be actions are logged, no commands are sent until a binding is accepted",
                    snapshot.SessionId, document.FilterId, decision.Reason);
            }

            var plan = CompilePlan(enforceTimeline, snapshot, prefs);
            if (plan.MuteIntervals.Count == 0 && plan.SkipIntervals.Count == 0)
            {
                return null;
            }

            foreach (var warning in plan.Warnings)
            {
                _logger.LogWarning("AngelFin plan warning ({Title}): {Warning}", timeline.Work.Title, warning);
            }

            var state = new SessionEnforcementState
            {
                Clock = new PlaybackClock(time: _timeProvider),
                Mute = new MuteExecutionEngine(
                    plan.MuteIntervals.Select(i => new MuteInterval { StartMs = i.StartMs, EndMs = i.EndMs }),
                    new MutePreferences { MuteLeadMs = prefs.MuteLeadMs, MuteTailMs = prefs.MuteTailMs }),
                Skip = new SkipExecutionEngine(
                    plan.SkipIntervals.Select(i => new SkipInterval(i.StartMs, i.EndMs, string.Empty)),
                    new SkipExecutionEngineOptions
                    {
                        SkipLeadMs = prefs.SkipLeadMs,
                        SkipLandingMs = prefs.SkipLandingMs,
                        UserSeekGraceMs = prefs.UserSeekGraceMs
                    },
                    _timeProvider),
                FilterTitle = filterTitle,
                AudioStreamIndex = snapshot.AudioStreamIndex,
                AudioLanguages = snapshot.AudioLanguages.ToList(),
                AudioTracks = snapshot.AudioTracks.ToList(),
                BindingStatus = _audioBinding.Evaluate(
                    snapshot,
                    timeline.Edition?.AudioLanguage,
                    prefs.EnforceLanguageMutesOnUnknownAudioTrack).Status,
                Adapter = sessionAdapter,
                ReportOnly = !enforceAllowed,
                PendingBinding = enforceAllowed || decision.Outcome == MatchOutcome.Confirmed
                    ? null
                    : new BindingCandidate(
                        timeline, snapshot.ItemId, snapshot.MediaSourceId ?? string.Empty, snapshot.RuntimeMs)
            };

            state.Mute.CommandRequested += (_, args) =>
            {
                if (args.Intent == MuteCommandIntent.Mute)
                {
                    _logger.LogInformation(
                        "AngelFin MUTE: session {SessionId} (interval {Start}–{End} ms)",
                        snapshot.SessionId, args.IntervalStartMs, args.IntervalEndMs);
                    RecordActivity("MUTE", snapshot.SessionId, state.FilterTitle, args.IntervalStartMs, state.ReportOnly);
                    state.Adapter.ExecuteMute(snapshot.SessionId);
                }
                else
                {
                    _logger.LogInformation(
                        "AngelFin UNMUTE: session {SessionId} (interval {Start}–{End} ms)",
                        snapshot.SessionId, args.IntervalStartMs, args.IntervalEndMs);
                    RecordActivity("UNMUTE", snapshot.SessionId, state.FilterTitle, args.IntervalEndMs, state.ReportOnly);
                    state.Adapter.ExecuteUnmute(snapshot.SessionId);
                }
            };

            _sessions[snapshot.SessionId] = state;

            // PLG-024: surface the unconfirmed match for the manual binding flow.
            if (state.PendingBinding is not null)
            {
                SurfacePendingCandidate(document, snapshot);
            }

            // PLG-022: capture edition metadata + persist the binding on a confirmed match.
            if (decision.Outcome == MatchOutcome.Confirmed)
            {
                SaveBinding(timeline, snapshot);
            }

            // PLG-061: while we own (enforce) this session, the Node mute-watcher
            // must stand down — publish the claim.
            if (enforceAllowed)
            {
                _claims.Claim(snapshot.SessionId);
            }

            // PLG-073 (telemetry): best-effort filtered-playback report for a
            // state created from a Confirmed match with a non-empty plan
            // (report-only sessions are reported with reportOnly=true). The
            // reporter is a nullable static slot — null in unit tests or when
            // telemetry is unwired; Record never throws.
            if (decision.Outcome == MatchOutcome.Confirmed)
            {
                RecordFilteredPlaybackBestEffort(snapshot, document, plan, enforceAllowed);
            }

            _logger.LogInformation(
                "AngelFin enforcing plan for session {SessionId}: {Title} — {Mutes} mute interval(s), {Skips} skip interval(s) ({Mode}) sync={SyncState}",
                snapshot.SessionId, state.FilterTitle, plan.MuteIntervals.Count, plan.SkipIntervals.Count,
                state.ReportOnly ? "report-only" : "enforce", syncState);
            return state;
        }
    }

    private SessionEnforcementState? DetachLocked(string sessionId)
    {
        _sessions.Remove(sessionId, out var state);
        return state;
    }

    /// <summary>
    /// PLG-073: hand a Confirmed-match filtered-playback event to the nullable
    /// telemetry reporter slot. Best-effort — any failure (or a null reporter /
    /// unusable TMDB id) is swallowed and never affects playback.
    /// </summary>
    private void RecordFilteredPlaybackBestEffort(
        SessionSnapshot snapshot, FilterDocument document, PlaybackPlan plan, bool enforceAllowed)
    {
        try
        {
            var reporter = Api.AngelFinRuntime.FilteredPlaybackReporter;
            if (reporter is null)
            {
                return;
            }

            if (document.Work.TmdbId is not long tmdbId || tmdbId <= 0 || tmdbId > int.MaxValue)
            {
                return;
            }

            var startedAtUtc = _timeProvider.UtcNow;
            reporter.Record(new Telemetry.FilteredPlaybackEvent
            {
                SessionKey = Telemetry.FilteredPlaybackEvent.BuildSessionKey(
                    snapshot.SessionId, snapshot.ItemId, startedAtUtc),
                WorkTmdbId = (int)tmdbId,
                FilterId = document.FilterId,
                RevisionId = document.RevisionId,
                MediaType = string.IsNullOrWhiteSpace(document.Work.MediaType) ? "movie" : document.Work.MediaType,
                ReportOnly = !enforceAllowed,
                MuteIntervals = plan.MuteIntervals.Count,
                SkipIntervals = plan.SkipIntervals.Count,
                PlanEntries = plan.MuteIntervals.Count + plan.SkipIntervals.Count,
                StartedAtUtc = startedAtUtc
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "AngelFin telemetry playback record failed for session {SessionId}", snapshot.SessionId);
        }
    }

    /// <summary>BUG 2: note that a plugin seek was just issued on this session (failure-signature tracking).</summary>
    private void RecordSeekIssued(string sessionId)
    {
        lock (_lock)
        {
            _seekFailureTracker[sessionId] = (_timeProvider.UtcNow, Pending: false);
        }
    }

    private sealed record FilterMatch(FilterDocument Document, EditionMatchDecision Decision, FilterEpisode? Episode);

    /// <summary>
    /// PLG-020/021 (spec §3.3): resolve the playing item to a work and select a
    /// filter document via the strict edition predicate. ProviderIds are
    /// authoritative; the title+year fallback is low-confidence only (logged,
    /// never enforced). A CONFIRMED match (TMDB + runtime ±60s) wins outright;
    /// otherwise the best UNCONFIRMED candidate is returned — enforcing it
    /// requires a still-valid accepted binding (PLG-022), else report-only.
    /// </summary>
    private FilterMatch? ResolveMatch(SessionSnapshot snapshot)
    {
        var documents = _filterLoader.LoadFromDirectory().Loaded
            .Select(l => l.Document)
            .ToList();

        if (documents.Count == 0 && _jcfSidecarProvider is null)
        {
            return null;
        }

        var lowConfidenceLogged = false;
        var rejected = new List<(FilterDocument Document, string Reason)>();
        FilterMatch? best = null;
        foreach (var document in documents)
        {
            var binding = _bindings?.Get(snapshot.ItemId, snapshot.MediaSourceId ?? string.Empty);
            var decision = EditionMatchService.Decide(
                snapshot,
                document,
                binding,
                onLowConfidence: message =>
                {
                    if (!lowConfidenceLogged)
                    {
                        lowConfidenceLogged = true;
                        _logger.LogInformation(
                            "AngelFin {Message} session={SessionId}", message, snapshot.SessionId);
                    }
                });

            if (decision.Outcome == MatchOutcome.Confirmed)
            {
                return new FilterMatch(document, decision, decision.Episode); // confirmed wins outright
            }

            if (decision.Outcome == MatchOutcome.Incompatible)
            {
                rejected.Add((document, decision.Reason));
                continue;
            }

            if (best is null || (decision.FromAcceptedBinding && !best.Decision.FromAcceptedBinding))
            {
                best = new FilterMatch(document, decision, decision.Episode);
            }
        }

        // JSON filter documents keep precedence: the per-item JCF sidecar is
        // evaluated only when no JSON document produced a Confirmed match.
        if (_jcfSidecarProvider is not null)
        {
            var sidecar = _jcfSidecarProvider.Resolve(snapshot);
            if (sidecar is not null)
            {
                var sidecarBinding = _bindings?.Get(snapshot.ItemId, snapshot.MediaSourceId ?? string.Empty);
                var sidecarDecision = EditionMatchService.Decide(
                    snapshot,
                    sidecar.Document,
                    sidecarBinding,
                    onLowConfidence: message =>
                    {
                        if (!lowConfidenceLogged)
                        {
                            lowConfidenceLogged = true;
                            _logger.LogInformation(
                                "AngelFin {Message} session={SessionId}", message, snapshot.SessionId);
                        }
                    });

                if (sidecarDecision.Outcome == MatchOutcome.Confirmed)
                {
                    var entryCount = sidecarDecision.Episode?.Entries?.Count
                        ?? sidecar.Document.Entries?.Count ?? 0;
                    _logger.LogInformation(
                        "AngelFin JCF sidecar filter matched for session {SessionId}: filter {FilterId} " +
                        "({EntryCount} entries) from {Path}",
                        snapshot.SessionId, sidecar.Document.FilterId, entryCount, sidecar.SidecarPath);
                    return new FilterMatch(sidecar.Document, sidecarDecision, sidecarDecision.Episode);
                }

                _logger.LogWarning(
                    "AngelFin JCF sidecar filter {FilterId} from {Path} did not confirm for session {SessionId}: " +
                    "{Reason} — sidecar not enforced (report-only/no enforcement behavior preserved)",
                    sidecar.Document.FilterId, sidecar.SidecarPath, snapshot.SessionId, sidecarDecision.Reason);

                if (best is null && sidecarDecision.Outcome == MatchOutcome.Unconfirmed)
                {
                    best = new FilterMatch(sidecar.Document, sidecarDecision, sidecarDecision.Episode);
                }
            }
        }

        if (best is not null)
        {
            _logger.LogInformation(
                "AngelFin match {Status} for session {SessionId}: filter {FilterId} — {Reason}",
                best.Decision.EnforceAllowed ? "confirmed" : "UNCONFIRMED",
                snapshot.SessionId, best.Document.FilterId, best.Decision.Reason);
        }
        else if (rejected.Count > 0)
        {
            // A rejected candidate must never be silent: the #1 live failure
            // mode is a filter document missing work.tmdbId, which is
            // incompatible against EVERY session with no other symptom.
            foreach (var (document, _) in rejected)
            {
                if (document.Work.TmdbId is null)
                {
                    _logger.LogWarning(
                        "AngelFin filter {FilterId} can NEVER match: the document has no work.tmdbId " +
                        "(edition matching requires it on both sides) — redeploy the filter or stamp work.tmdbId in its JSON",
                        document.FilterId);
                }
            }

            _logger.LogInformation(
                "AngelFin no enforceable filter for session {SessionId}: {Count} candidate document(s) rejected — {Reasons}",
                snapshot.SessionId,
                rejected.Count,
                string.Join("; ", rejected.Select(r => $"{r.Document.FilterId} ({r.Reason})")));
        }
        else
        {
            _logger.LogDebug(
                "AngelFin no matching filter for session {SessionId} (tmdb={TmdbId} imdb={ImdbId} runtime={RuntimeMs}ms)",
                snapshot.SessionId, snapshot.TmdbId, snapshot.ImdbId, snapshot.RuntimeMs);
        }

        return best;
    }

    /// <summary>PLG-022: capture edition metadata + persist the filter↔media-source binding.</summary>
    private void SaveBinding(FilterDocument document, SessionSnapshot snapshot)
    {
        if (_bindings is null)
        {
            return;
        }

        try
        {
            _bindings.Save(new EditionBinding
            {
                ItemGuid = snapshot.ItemId,
                MediaSourceId = snapshot.MediaSourceId ?? string.Empty,
                FilterId = document.FilterId,
                RevisionId = document.RevisionId,
                MatchOutcome = MatchOutcome.Confirmed,
                BoundAtUtc = _timeProvider.UtcNow,
                Edition = new EditionDetails
                {
                    RuntimeMs = document.Edition.RuntimeMs,
                    ItemRuntimeMs = snapshot.RuntimeMs,
                    Label = document.Edition.Name,
                    TmdbId = document.Work.TmdbId?.ToString(CultureInfo.InvariantCulture)
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin failed to persist binding for item {ItemId}", snapshot.ItemId);
        }
    }

    /// <summary>
    /// PLG-022/PLG-024: persist a user-accepted binding for a session's current
    /// unconfirmed match, promoting it to enforce on the next playback start.
    /// Returns false when the session has no unconfirmed match (or persistence
    /// is disabled).
    /// </summary>
    public bool AcceptBinding(string sessionId)
    {
        SessionEnforcementState? state;
        lock (_lock)
        {
            _sessions.TryGetValue(sessionId, out state);
        }

        var candidate = state?.PendingBinding;
        if (candidate is null || _bindings is null)
        {
            return false;
        }

        try
        {
            _bindings.Save(new EditionBinding
            {
                ItemGuid = candidate.ItemId,
                MediaSourceId = candidate.MediaSourceId,
                FilterId = candidate.Document.FilterId,
                RevisionId = candidate.Document.RevisionId,
                MatchOutcome = MatchOutcome.Unconfirmed, // user-accepted despite predicate mismatch
                BoundAtUtc = _timeProvider.UtcNow,
                Edition = new EditionDetails
                {
                    RuntimeMs = candidate.Document.Edition.RuntimeMs,
                    ItemRuntimeMs = candidate.RuntimeMs,
                    Label = candidate.Document.Edition.Name,
                    TmdbId = candidate.Document.Work.TmdbId?.ToString(CultureInfo.InvariantCulture)
                }
            });
            _logger.LogInformation(
                "AngelFin binding accepted for item {ItemId}: filter {FilterId} (media source {MediaSourceId})",
                candidate.ItemId, candidate.Document.FilterId, candidate.MediaSourceId);
            PendingBindingRegistry.Shared.MarkAccepted(candidate.ItemId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin failed to persist accepted binding for item {ItemId}", candidate.ItemId);
            return false;
        }
    }

    /// <summary>
    /// Compile the playback plan. The §7 skip hard cap (50%) is measured on
    /// the UNION of the UNCLUSTERED eligible skip cues; only after the cap
    /// decision are same-category skip cues clustered (prefs.ClusterSkipGapMs,
    /// language never merges, max block span 120 s), so cluster-expanded
    /// spans can never inflate the cap basis and drop legitimate skips.
    ///
    /// PLG-023: when the audio-track binding degrades (unknown or mismatched
    /// active track language), language-category MUTE entries are dropped to
    /// report-only (logged, never fired); language-category skips and all
    /// visual-category intervals are unaffected.
    /// </summary>
    private PlaybackPlan CompilePlan(FilterDocument document, SessionSnapshot snapshot, Planning.FilterPreferences prefs)
    {
        var binding = _audioBinding.Evaluate(
            snapshot,
            document.Edition?.AudioLanguage,
            prefs.EnforceLanguageMutesOnUnknownAudioTrack);
        var degradeLanguageMutes = binding.Status == AudioBindingStatus.DegradeLanguageMutesToReportOnly;

        if (!degradeLanguageMutes
            && AudioTrackBindingService.IsUnknownLanguage(binding.ActiveLanguage)
            && prefs.EnforceLanguageMutesOnUnknownAudioTrack)
        {
            _logger.LogInformation(
                "AngelFin audio binding fallback for session {SessionId}: active audio track language " +
                "'{Active}' is unknown/und — enforcing language mutes via fallback setting",
                snapshot.SessionId, binding.ActiveLanguage ?? "(none)");
        }

        if (degradeLanguageMutes)
        {
            _logger.LogWarning(
                "AngelFin audio binding degraded for session {SessionId}: {Reason} — "
                + "language-category mutes are report-only for this session",
                snapshot.SessionId, binding.Reason);
        }

        var eligible = document.Entries
            .Where(e => e.EndMs > e.StartMs)
            .Where(e => e.Severity >= prefs.MinSeverity)
            .Where(e => prefs.Categories.IsEnabled(e.Category))
            .Where(e => !prefs.OnlyReviewed || e.Provenance?.Reviewed == true)
            .Where(e => ResolveAction(e, prefs) != "none")
            // PLG-023 degraded language mutes never fire (report-only).
            .Where(e => !degradeLanguageMutes
                || e.Category != "language"
                || ResolveAction(e, prefs) != "mute")
            .ToList();

        var compiled = new FilterDocument
        {
            SchemaVersion = document.SchemaVersion,
            FilterId = document.FilterId,
            Work = document.Work,
            Edition = document.Edition ?? new Filters.EditionInfo(),
            Entries = eligible
        };

        return new PlaybackPlanCompiler().Compile(
            compiled,
            prefs,
            new PlaybackPlanCompileOptions
            {
                ClusterSkipGapMs = prefs.ClusterSkipGapMs,
                MaxClusterBlockSpanMs = Clustering.MaxBlockSpanMs
            });
    }

    private string ResolveAction(FilterEntry entry, Planning.FilterPreferences prefs)
    {
        var sub = entry.Subcategory;
        if (!string.IsNullOrEmpty(sub)
            && prefs.ActionOverrides.TryGetValue($"{entry.Category}/{sub}", out var subAction))
        {
            return subAction.Trim().ToLowerInvariant();
        }

        if (prefs.ActionOverrides.TryGetValue(entry.Category, out var action))
        {
            return action.Trim().ToLowerInvariant();
        }

        return entry.RecommendedAction.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// PLG-030: resolve the effective preference document for a user — the
    /// per-user file (merged over the server default, which is seeded from the
    /// plugin configuration) mapped onto the compile-engine shape; falls back
    /// to the server-wide preferences when no store is configured or the
    /// snapshot has no user id. Never throws.
    /// </summary>
    private Planning.FilterPreferences ResolveEffectivePrefs(string? userId)
    {
        if (_userPrefs is null || string.IsNullOrWhiteSpace(userId))
        {
            return _prefs;
        }

        try
        {
            var user = _userPrefs.Get(userId);
            var effective = UserPreferenceResolver.ToPlanning(user, _prefs.Mode) with
            {
                EnforceLanguageMutesOnUnknownAudioTrack = _prefs.EnforceLanguageMutesOnUnknownAudioTrack
            };
            _logger.LogInformation(
                "AngelFin user preferences resolved for user {UserId}: mode={Mode} categories=[{Categories}] " +
                "minSeverity={MinSeverity} muteLead={MuteLeadMs} seekGrace={GraceMs}",
                userId, effective.Mode,
                string.Join(",", new[] { "language", "sexNudity", "violence", "substances", "misc" }
                    .Where(effective.Categories.IsEnabled)),
                effective.MinSeverity, effective.MuteLeadMs, effective.UserSeekGraceMs);
            return effective;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "AngelFin failed to resolve per-user preferences for {UserId} — using server defaults", userId);
            return _prefs;
        }
    }

    /// <summary>
    /// PLG-024: surface the session's unconfirmed match as a pending candidate
    /// for the manual binding flow (dashboard + REST endpoints). Rejected
    /// candidates with an unchanged detection signature are not re-surfaced.
    /// </summary>
    private void SurfacePendingCandidate(FilterDocument document, SessionSnapshot snapshot)
    {
        var registry = PendingBindingRegistry.Shared;
        if (!registry.Enabled)
        {
            return;
        }

        try
        {
            var revisions = _filterLoader.LoadFromDirectory().Loaded
                .Select(l => l.Document)
                .Select(d => new CandidateRevision
                {
                    FilterId = d.FilterId,
                    RevisionId = d.RevisionId,
                    Title = d.Work.Title,
                    EditionLabel = d.Edition?.Name,
                    EditionRuntimeMs = d.Edition?.RuntimeMs
                })
                .ToList();

            var surfaced = registry.Surface(
                snapshot.ItemId,
                snapshot.MediaSourceId ?? string.Empty,
                snapshot.RuntimeMs,
                snapshot.TmdbId,
                snapshot.ImdbId,
                revisions,
                _timeProvider.UtcNow);

            if (surfaced is not null)
            {
                _logger.LogInformation(
                    "AngelFin pending binding candidate surfaced for item {ItemId}: filter {FilterId} — awaiting accept/reject (PLG-024)",
                    snapshot.ItemId, document.FilterId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AngelFin failed to surface pending binding candidate for item {ItemId}", snapshot.ItemId);
        }
    }

    /// <summary>PLG-025: append an enforcement event to the shared activity ring buffer.</summary>
    private void RecordActivity(string eventType, string sessionId, string? title, long? positionMs, bool reportOnly)
    {
        try
        {
            ActivityLog.Shared.Record(new ActivityEvent
            {
                TimestampUtc = _timeProvider.UtcNow,
                EventType = eventType,
                SessionId = sessionId,
                ItemTitle = title,
                PositionMs = positionMs,
                ReportOnly = reportOnly
            });
        }
        catch
        {
            // Activity logging must never affect enforcement.
        }
    }

    public void Dispose()
    {
        _source.SnapshotReceived -= OnSnapshot;

        // PLG-042: plugin disable/unload — tear down ALL sessions through the
        // lifecycle manager (raises exactly one teardown per active session).
        _lifecycle.TearDownAll("plugin unloaded");

        // PLG-061: releasing every claim so the watcher can resume.
        _claims.ReleaseAll();

        SessionEnforcementState[] states;
        lock (_lock)
        {
            states = _sessions.Values.ToArray();
            _sessions.Clear();
        }

        foreach (var state in states)
        {
            state.TearDown(_adapter, _logger);
        }
    }

    private sealed record BindingCandidate(
        FilterDocument Document,
        Guid ItemId,
        string MediaSourceId,
        long? RuntimeMs);

    private sealed class SessionEnforcementState
    {
        public required PlaybackClock Clock { get; init; }
        public required MuteExecutionEngine Mute { get; init; }
        public required SkipExecutionEngine Skip { get; init; }
        public required string FilterTitle { get; init; }

        /// <summary>PLG-021: commands go through this (gated when report-only).</summary>
        public required IPlaybackCommandAdapter Adapter { get; init; }

        /// <summary>PLG-021: true when the match is unconfirmed (or mode is non-enforce).</summary>
        public bool ReportOnly { get; init; }

        /// <summary>PLG-022: set when an unconfirmed match could be accepted as a binding.</summary>
        public BindingCandidate? PendingBinding { get; init; }

        public int LastSeekCount { get; set; }

        // PLG-023: last-seen audio track selection + binding decision, so a
        // track change mid-session can be detected and the decision recomputed.
        public int? AudioStreamIndex { get; set; }
        public List<string> AudioLanguages { get; set; } = new();
        public List<AudioTrack> AudioTracks { get; set; } = new();
        public AudioBindingStatus BindingStatus { get; set; }

        public void TearDown(IPlaybackCommandAdapter adapter, ILogger logger)
        {
            try
            {
                Mute.Reset(); // raises Unmute intent if the plugin owns a mute
                Skip.Stop();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "AngelFin teardown error");
            }
        }
    }
}
