using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Planning;
using AngelFin.Plugin.Session;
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

    public PlaybackEnforcementCoordinator(
        ISessionEventSource source,
        FilterLoader filterLoader,
        IPlaybackCommandAdapter adapter,
        FilterPreferences? preferences,
        ILogger<PlaybackEnforcementCoordinator> logger)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _filterLoader = filterLoader ?? throw new ArgumentNullException(nameof(filterLoader));
        _prefs = preferences ?? new FilterPreferences();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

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

        if (snapshot.PositionTicks is long ticks)
        {
            state.Clock.OnReport(ticks, snapshot.ObservedAtUtc);
        }

        if (snapshot.IsPaused == true)
        {
            state.Clock.Pause();
        }

        // A clock-detected seek (user seek or our own skip seek) reconciles the
        // mute engine: release any plugin-owned mute and clear segment memory.
        if (state.Clock.SeekCount != state.LastSeekCount)
        {
            state.LastSeekCount = state.Clock.SeekCount;
            _logger.LogInformation("AngelFin seek detected on session {SessionId} — resetting mute state", snapshot.SessionId);
            state.Mute.Reset();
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
            _adapter.ExecuteSeek(snapshot.SessionId, command.TargetMs);
        }

        state.Mute.Evaluate(positionMs);
    }

    private void HandleStopped(SessionSnapshot snapshot)
    {
        SessionEnforcementState? state;
        lock (_lock)
        {
            _sessions.Remove(snapshot.SessionId, out state);
        }

        if (state is not null)
        {
            _logger.LogInformation("AngelFin enforcement stopped for session {SessionId}", snapshot.SessionId);
            state.TearDown(_adapter, _logger);
        }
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

            var document = FindFilter(snapshot);
            if (document is null)
            {
                return null;
            }

            var plan = CompilePlan(document);
            if (plan.MuteIntervals.Count == 0 && plan.SkipIntervals.Count == 0)
            {
                return null;
            }

            foreach (var warning in plan.Warnings)
            {
                _logger.LogWarning("AngelFin plan warning ({Title}): {Warning}", document.Work.Title, warning);
            }

            var state = new SessionEnforcementState
            {
                Clock = new PlaybackClock(),
                Mute = new MuteExecutionEngine(
                    plan.MuteIntervals.Select(i => new MuteInterval { StartMs = i.StartMs, EndMs = i.EndMs }),
                    new MutePreferences { MuteLeadMs = _prefs.MuteLeadMs, MuteTailMs = _prefs.MuteTailMs }),
                Skip = new SkipExecutionEngine(
                    plan.SkipIntervals.Select(i => new SkipInterval(i.StartMs, i.EndMs, string.Empty)),
                    new SkipExecutionEngineOptions { SkipLeadMs = _prefs.SkipLeadMs, SkipLandingMs = _prefs.SkipLandingMs }),
                FilterTitle = document.Work.Title ?? document.FilterId
            };

            state.Mute.CommandRequested += (_, args) =>
            {
                if (args.Intent == MuteCommandIntent.Mute)
                {
                    _logger.LogInformation(
                        "AngelFin MUTE: session {SessionId} (interval {Start}–{End} ms)",
                        snapshot.SessionId, args.IntervalStartMs, args.IntervalEndMs);
                    _adapter.ExecuteMute(snapshot.SessionId);
                }
                else
                {
                    _logger.LogInformation(
                        "AngelFin UNMUTE: session {SessionId} (interval {Start}–{End} ms)",
                        snapshot.SessionId, args.IntervalStartMs, args.IntervalEndMs);
                    _adapter.ExecuteUnmute(snapshot.SessionId);
                }
            };

            _sessions[snapshot.SessionId] = state;
            _logger.LogInformation(
                "AngelFin enforcing plan for session {SessionId}: {Title} — {Mutes} mute interval(s), {Skips} skip interval(s)",
                snapshot.SessionId, state.FilterTitle, plan.MuteIntervals.Count, plan.SkipIntervals.Count);
            return state;
        }
    }

    private SessionEnforcementState? DetachLocked(string sessionId)
    {
        _sessions.Remove(sessionId, out var state);
        return state;
    }

    private FilterDocument? FindFilter(SessionSnapshot snapshot)
    {
        var documents = _filterLoader.LoadFromDirectory().Loaded
            .Select(l => l.Document)
            .ToList();

        if (long.TryParse(snapshot.TmdbId, out var tmdb) && tmdb > 0)
        {
            var byTmdb = documents.FirstOrDefault(d => d.Work.TmdbId == tmdb);
            if (byTmdb is not null)
            {
                return byTmdb;
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ImdbId))
        {
            var byImdb = documents.FirstOrDefault(d => string.Equals(
                d.Work.ImdbId, snapshot.ImdbId, StringComparison.OrdinalIgnoreCase));
            if (byImdb is not null)
            {
                return byImdb;
            }
        }

        return null;
    }

    /// <summary>
    /// Compile the playback plan: category-aware skip clustering
    /// (prefs.ClusterSkipGapMs, same-category only — language never merges)
    /// applied to the preference-eligible skip entries BEFORE the compiler, so
    /// clusters survive the compiler's overlap normalization as single blocks.
    /// </summary>
    private PlaybackPlan CompilePlan(FilterDocument document)
    {
        var eligible = document.Entries
            .Where(e => e.EndMs > e.StartMs)
            .Where(e => e.Severity >= _prefs.MinSeverity)
            .Where(e => _prefs.Categories.IsEnabled(e.Category))
            .Where(e => !_prefs.OnlyReviewed || e.Provenance?.Reviewed == true)
            .Where(e => ResolveAction(e) != "none")
            .ToList();

        var skipEntries = eligible.Where(e => ResolveAction(e) == "skip").ToList();
        var clustered = Clustering.Cluster(
            skipEntries.Select(e => new SkipInterval(e.StartMs, e.EndMs, e.Category)),
            _prefs.ClusterSkipGapMs);

        var clusteredSkipEntries = clustered
            .Select(block =>
            {
                var members = skipEntries.Where(e => e.StartMs >= block.StartMs && e.EndMs <= block.EndMs).ToList();
                return new FilterEntry
                {
                    StartMs = block.StartMs,
                    EndMs = block.EndMs,
                    Category = block.Category,
                    RecommendedAction = "skip",
                    Severity = members.Count > 0 ? members.Min(m => m.Severity) : 1,
                    Label = $"cluster[{members.Count}]"
                };
            })
            .ToList();

        var compiled = new FilterDocument
        {
            SchemaVersion = document.SchemaVersion,
            FilterId = document.FilterId,
            Work = document.Work,
            Edition = document.Edition,
            Entries = eligible
                .Where(e => ResolveAction(e) != "skip")
                .Concat(clusteredSkipEntries)
                .ToList()
        };

        return new PlaybackPlanCompiler().Compile(compiled, _prefs);
    }

    private string ResolveAction(FilterEntry entry)
    {
        var sub = entry.Subcategory;
        if (!string.IsNullOrEmpty(sub)
            && _prefs.ActionOverrides.TryGetValue($"{entry.Category}/{sub}", out var subAction))
        {
            return subAction.Trim().ToLowerInvariant();
        }

        if (_prefs.ActionOverrides.TryGetValue(entry.Category, out var action))
        {
            return action.Trim().ToLowerInvariant();
        }

        return entry.RecommendedAction.Trim().ToLowerInvariant();
    }

    public void Dispose()
    {
        _source.SnapshotReceived -= OnSnapshot;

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

    private sealed class SessionEnforcementState
    {
        public required PlaybackClock Clock { get; init; }
        public required MuteExecutionEngine Mute { get; init; }
        public required SkipExecutionEngine Skip { get; init; }
        public required string FilterTitle { get; init; }
        public int LastSeekCount { get; set; }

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
