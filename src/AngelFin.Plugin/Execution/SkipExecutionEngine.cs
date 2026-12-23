namespace AngelFin.Plugin.Execution;

using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Planning;

/// <summary>A pending seek intent the plugin must execute on the client.</summary>
/// <param name="TargetMs">
/// Target playback position in milliseconds. The Jellyfin adapter (PLG-014)
/// converts this to ticks (ms × 10,000) when issuing the command.
/// </param>
public sealed record SeekCommand(long TargetMs);

/// <summary>Options for <see cref="SkipExecutionEngine"/>.</summary>
public sealed class SkipExecutionEngineOptions
{
    /// <summary>
    /// Fire the seek this many milliseconds BEFORE the skip interval starts,
    /// so the client lands past the scene start even with report lag (spec §4,
    /// default 800 ms).
    /// </summary>
    public long SkipLeadMs { get; set; } = 800;

    /// <summary>
    /// Land this many milliseconds AFTER the skip interval ends, so the client
    /// does not see the scene's tail (spec §4, default 500 ms).
    /// </summary>
    public long SkipLandingMs { get; set; } = 500;

    /// <summary>
    /// Wall-clock grace period after a USER seek during which skip firing is
    /// suppressed (default 10 s). Spec §5.3: re-arm "appropriately if a user
    /// deliberately seeks backward" — a manual seek must never be instantly
    /// bounced forward by the engine. A block the user landed inside/near is
    /// additionally suppressed until the playhead exits it (the user chose to
    /// be there). After the grace expires, normal enforcement resumes — a
    /// block the user seeked backward BEFORE still fires on entry.
    /// </summary>
    public long UserSeekGraceMs { get; set; } = 10_000;
}

/// <summary>
/// PLG-013 skip execution engine (spec §5.3).
///
/// Given the skip intervals of the compiled plan and an estimated playback
/// position (from <see cref="PlaybackClock"/>), raises a <see cref="SeekCommand"/>
/// when playback approaches a skip interval that has not yet fired this session.
///
/// ═══════════════════════════════════════════════════════════════════════════
/// CRITICAL DOCUMENTED GOTCHA (verified live against Jellyfin):
/// A remote seek MUST be issued with the QUERY-PARAM form:
///
///     POST /Sessions/{sessionId}/Playing/Seek?seekPositionTicks=&lt;ms × 10,000&gt;
///
/// The JSON-body form returns HTTP 204 but is SILENTLY IGNORED by the client —
/// playback continues straight through the scene. The engine stays pure and
/// raises only a <see cref="SeekCommand"/> carrying <see cref="SeekCommand.TargetMs"/>;
/// the Jellyfin adapter (PLG-014) MUST convert to ticks and use the
/// query-param form above. Do not "clean this up" to a JSON body.
/// ═══════════════════════════════════════════════════════════════════════════
///
/// Anti-loop protection:
/// - A per-session fired-intervals set keyed by (startMs, endMs) guarantees an
///   interval is seeked AT MOST ONCE per continuous session. Position reports
///   landing near the landing offset never re-fire it.
/// - The fired flag is re-armed ONLY when the user deliberately seeks backward:
///   a position report that drops more than SkipLandingMs + SkipLeadMs below a
///   fired interval's start clears its flag so it can fire again.
/// - Seek-in-flight suppression: once a seek intent is raised, no further seek
///   intents are produced until the next position report reconciles the
///   clock — regardless of extrapolation lag. This prevents duplicate seeks
///   while the client is still catching up.
///
/// This engine is pure and unit-testable: no HTTP, no client coupling. One
/// instance per playback session; call <see cref="Stop"/> (or discard the
/// instance) at stop/session end, which cancels any pending seek intent and
/// resets all per-session state.
/// </summary>
public sealed class SkipExecutionEngine
{
    private readonly SkipExecutionEngineOptions _options;
    private readonly List<SkipInterval> _skips;
    private readonly HashSet<(long StartMs, long EndMs)> _fired = new();
    private readonly HashSet<(long StartMs, long EndMs)> _userLanded = new();
    private readonly ITimeProvider _timeProvider;
    private bool _seekInFlight;
    private DateTimeOffset _graceUntilUtc = DateTimeOffset.MinValue;

    public SkipExecutionEngine(IEnumerable<SkipInterval> skips, SkipExecutionEngineOptions? options = null)
        : this(skips, options, Playback.SystemTimeProvider.Instance)
    {
    }

    public SkipExecutionEngine(IEnumerable<SkipInterval> skips, SkipExecutionEngineOptions? options, Playback.ITimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(skips);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _skips = skips.OrderBy(s => s.StartMs).ToList();
        _options = options ?? new SkipExecutionEngineOptions();
        _timeProvider = timeProvider;
    }

    public SkipExecutionEngineOptions Options => _options;

    /// <summary>Intervals whose seek has already fired this session (diagnostics/tests).</summary>
    public int FiredCount => _fired.Count;

    /// <summary>True while a raised seek intent awaits the next position report.</summary>
    public bool SeekInFlight => _seekInFlight;

    /// <summary>
    /// Evaluate the estimated playback position (milliseconds) and return a
    /// seek intent when the estimate enters [startMs − SkipLeadMs, …) of a
    /// not-yet-fired interval. Returns null when no seek is due (including
    /// while a previous seek is in flight, during a user-seek grace period,
    /// or for a block the user manually seeked into).
    /// </summary>
    public SeekCommand? Evaluate(long estimatedPositionMs)
    {
        if (_seekInFlight)
        {
            return null;
        }

        var inGrace = _timeProvider.UtcNow < _graceUntilUtc;

        foreach (var skip in _skips)
        {
            var key = (skip.StartMs, skip.EndMs);
            var triggerFromMs = skip.StartMs - _options.SkipLeadMs;
            var targetMs = skip.EndMs + _options.SkipLandingMs;

            if (estimatedPositionMs < triggerFromMs || estimatedPositionMs >= targetMs)
            {
                continue;
            }

            // A block the user manually seeked into/near is suppressed until
            // the playhead exits it — the user chose to be there.
            if (_userLanded.Contains(key))
            {
                continue;
            }

            // During the user-seek grace period, no skip fires at all; the
            // mark is NOT persisted, so a block still ahead of the playhead
            // fires on entry once the grace expires.
            if (inGrace || !_fired.Add(key))
            {
                continue;
            }

            _seekInFlight = true;
            return new SeekCommand(targetMs);
        }

        return null;
    }

    /// <summary>
    /// Evaluate using the current playback-clock estimate. Returns null when
    /// the clock is invalid (no anchor / paused-without-anchor / stale).
    /// </summary>
    public SeekCommand? Evaluate(PlaybackClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var estimate = clock.EstimateTicks();
        return estimate is null ? null : Evaluate(estimate.Value / TimeSpan.TicksPerMillisecond);
    }

    /// <summary>
    /// The coordinator detected a USER seek (a position change NOT caused by a
    /// plugin seek, i.e. the skip engine had no seek in flight when the clock
    /// flagged the jump). Starts the wall-clock grace period
    /// (<see cref="SkipExecutionEngineOptions.UserSeekGraceMs"/>) during which
    /// no skip fires, and permanently (for this pass) suppresses any block the
    /// user landed inside/near — until the playhead leaves the block's window
    /// on EITHER side (before start − lead or at/after end + landing).
    /// </summary>
    public void OnUserSeek(long landedPositionMs)
    {
        _seekInFlight = false;
        _graceUntilUtc = _timeProvider.UtcNow + TimeSpan.FromMilliseconds(_options.UserSeekGraceMs);

        _userLanded.RemoveWhere(key =>
            landedPositionMs < key.StartMs - _options.SkipLeadMs
            || landedPositionMs >= key.EndMs + _options.SkipLandingMs);

        foreach (var skip in _skips)
        {
            var triggerFromMs = skip.StartMs - _options.SkipLeadMs;
            var targetMs = skip.EndMs + _options.SkipLandingMs;
            if (landedPositionMs >= triggerFromMs && landedPositionMs < targetMs)
            {
                _userLanded.Add((skip.StartMs, skip.EndMs));
            }
        }
    }

    /// <summary>
    /// Reconcile after a fresh client position report (milliseconds). Clears
    /// seek-in-flight so future seeks can be raised, drops landed-suppression
    /// for blocks whose window the playhead has exited on either side (before
    /// start − lead or at/after end + landing), and implements backward seek
    /// re-arm: a report dropping more than SkipLandingMs + SkipLeadMs below a
    /// fired interval's start resets that interval's fired flag so it can fire
    /// again on the next approach.
    /// </summary>
    public void OnPositionReport(long positionMs)
    {
        _seekInFlight = false;
        _userLanded.RemoveWhere(key =>
            positionMs < key.StartMs - _options.SkipLeadMs
            || positionMs >= key.EndMs + _options.SkipLandingMs);

        if (_fired.Count == 0)
        {
            return;
        }

        var rearmBelow = _options.SkipLandingMs + _options.SkipLeadMs;
        _fired.RemoveWhere(fired => positionMs < fired.StartMs - rearmBelow);
    }

    /// <summary>
    /// Convenience overload taking the raw client report in Jellyfin ticks
    /// (1 ms = 10,000 ticks).
    /// </summary>
    public void OnPositionReportTicks(long positionTicks)
    {
        OnPositionReport(positionTicks / TimeSpan.TicksPerMillisecond);
    }

    /// <summary>
    /// Stop / session end: cancel any pending seek intent and reset all
    /// per-session state (fired set included — the next session gets a fresh
    /// instance).
    /// </summary>
    public void Stop()
    {
        _seekInFlight = false;
        _fired.Clear();
        _userLanded.Clear();
        _graceUntilUtc = DateTimeOffset.MinValue;
    }
}
