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
    private bool _seekInFlight;

    public SkipExecutionEngine(IEnumerable<SkipInterval> skips, SkipExecutionEngineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(skips);
        _skips = skips.OrderBy(s => s.StartMs).ToList();
        _options = options ?? new SkipExecutionEngineOptions();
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
    /// while a previous seek is in flight).
    /// </summary>
    public SeekCommand? Evaluate(long estimatedPositionMs)
    {
        if (_seekInFlight)
        {
            return null;
        }

        foreach (var skip in _skips)
        {
            var triggerFromMs = skip.StartMs - _options.SkipLeadMs;
            var targetMs = skip.EndMs + _options.SkipLandingMs;

            // Fire from SkipLeadMs before the interval start until the target
            // is reached (covers missed windows under report lag); anything at
            // or past the target is pointless and never seeked backward.
            if (estimatedPositionMs >= triggerFromMs && estimatedPositionMs < targetMs && _fired.Add((skip.StartMs, skip.EndMs)))
            {
                _seekInFlight = true;
                return new SeekCommand(targetMs);
            }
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
    /// Reconcile after a fresh client position report (milliseconds). Clears
    /// seek-in-flight so future seeks can be raised, and implements backward
    /// seek re-arm: a report dropping more than SkipLandingMs + SkipLeadMs
    /// below a fired interval's start resets that interval's fired flag so it
    /// can fire again on the next approach.
    /// </summary>
    public void OnPositionReport(long positionMs)
    {
        _seekInFlight = false;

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
    }
}
