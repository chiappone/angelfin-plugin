using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization.Audio;

namespace AngelFin.Plugin.Synchronization;

/// <summary>The ONLY playback hook for filter synchronization.</summary>
public interface IFilterSynchronizationService
{
    SynchronizationSettings Settings { get; }

    /// <summary>
    /// Resolve + apply the effective correction for a timeline about to be
    /// compiled. Never throws. O(1) disk reads — NO analysis in the playback path.
    /// </summary>
    SynchronizationApplication ApplyForPlayback(SynchronizationContext context, FilterDocument timeline);

    /// <summary>Persist a manual offset for a key (creates or updates). Returns the stored record.</summary>
    ManualTimingAdjustment SetManualOffset(SynchronizationKey key, long offsetMs, long? localRuntimeMs, string fileIdentity);

    /// <summary>Remove the manual offset (and per-record disable flag) for a key. True when something was removed.</summary>
    bool ResetManualOffset(SynchronizationKey key);

    /// <summary>Toggle the per-record disable flag. Returns the stored record.</summary>
    ManualTimingAdjustment SetDisabled(SynchronizationKey key, bool disabled, long? localRuntimeMs, string fileIdentity);

    SynchronizationResult? GetResult(SynchronizationKey key);

    ManualTimingAdjustment? GetManual(SynchronizationKey key);

    IReadOnlyList<SynchronizationResult> ListResults();

    IReadOnlyList<ManualTimingAdjustment> ListManual();

    /// <summary>
    /// Wave 2: run the subtitle-anchor analysis for one key (item + source +
    /// episode + filter), persist the result and return it. Invalidates any
    /// cached result first. Cancellation throws <see cref="OperationCanceledException"/>
    /// without storing; bounded by <c>BackgroundAnalysisConcurrency</c>.
    /// </summary>
    Task<SynchronizationResult> AnalyzeAsync(
        SynchronizationKey key,
        Guid itemId,
        long? runtimeMs,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Wave 5: benchmark-mode analysis (same analyzer, optional audio, no
    /// result-cache writes). Default implementation falls back to
    /// <see cref="AnalyzeAsync"/> for third-party/fake services; the concrete
    /// service skips <c>SaveResult</c> and cache invalidation.
    /// </summary>
    Task<SynchronizationResult> AnalyzeBenchmarkAsync(
        SynchronizationKey key,
        Guid itemId,
        long? runtimeMs,
        CancellationToken cancellationToken = default) =>
        AnalyzeAsync(key, itemId, runtimeMs, cancellationToken);

    /// <summary>
    /// Wave 2: approve the stored automatic result for playback enforcement
    /// (sets <see cref="SynchronizationResult.ApprovedForEnforcement"/> and
    /// persists). Returns null when no cached result exists.
    /// </summary>
    Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key);

    /// <summary>Wave 2: delete the cached automatic RESULT for a key (manual records untouched).</summary>
    bool Invalidate(SynchronizationKey key);

    /// <summary>
    /// Wave 7: cheap playback-path hook called when a filter match is found.
    /// Enqueues background analysis when no current result exists and
    /// <c>autoAnalyzeOnMatch</c> is enabled. Never analyzes inline and never
    /// throws; default implementation is a no-op for fakes.
    /// </summary>
    void TryEnqueueForPlayback(
        SynchronizationContext context,
        FilterDocument timeline,
        string? episodeKey,
        FilterDocument document)
    {
    }
}

/// <summary>
/// Concrete synchronization service. Resolution order in
/// <see cref="ApplyForPlayback"/>: settings enabled gate → per-record manual
/// override (precedence over automatic; stale runtime requires re-confirmation;
/// disabled flag turns the record off) → automatic cached result (only when
/// opted in via reportOnly=false && autoApplyHighConfidence=true, otherwise
/// report-only) → identity. Pure of logging: decisions are surfaced as the
/// application Note and logged by the coordinator.
/// </summary>
public sealed class FilterSynchronizationService : IFilterSynchronizationService
{
    private const long RuntimeStaleToleranceMs = 1500;

    private static readonly object GateSync = new();
    private static readonly Dictionary<int, SemaphoreSlim> ConcurrencyGates = new();

    private readonly ISynchronizationStore _store;
    private readonly SynchronizationSettings? _fixedSettings;
    private readonly Action<string>? _warn;
    private readonly ILocalSubtitleSource? _subtitleSource;
    private readonly Func<Guid, string?>? _pathResolver;
    private readonly Func<Guid, long?>? _runtimeResolver;
    private readonly Func<DateTimeOffset>? _clock;
    private readonly IAudioSampleProvider? _audioSamples;
    private readonly Func<Guid, string?>? _tmdbResolver;
    private readonly SynchronizationAnalysisQueue? _analysisQueue;
    private readonly Action? _analysisTaskKicker;

    public FilterSynchronizationService(
        ISynchronizationStore store,
        SynchronizationSettings? settings = null,
        Action<string>? warn = null,
        ILocalSubtitleSource? subtitleSource = null,
        Func<Guid, string?>? pathResolver = null,
        Func<DateTimeOffset>? clock = null,
        Func<Guid, long?>? runtimeResolver = null,
        IAudioSampleProvider? audioSamples = null,
        Func<Guid, string?>? tmdbResolver = null,
        SynchronizationAnalysisQueue? analysisQueue = null,
        Action? analysisTaskKicker = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fixedSettings = settings;
        _warn = warn;
        _subtitleSource = subtitleSource;
        _pathResolver = pathResolver;
        _clock = clock;
        _runtimeResolver = runtimeResolver;
        _audioSamples = audioSamples;
        _tmdbResolver = tmdbResolver;
        _analysisQueue = analysisQueue;
        _analysisTaskKicker = analysisTaskKicker;
    }

    public SynchronizationSettings Settings
    {
        get
        {
            if (_fixedSettings is not null)
            {
                return _fixedSettings;
            }

            try
            {
                return _store.LoadSettings();
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"synchronization settings load failed ({ex.GetType().Name})");
                return new SynchronizationSettings().Clamp();
            }
        }
    }

    public SynchronizationApplication ApplyForPlayback(SynchronizationContext context, FilterDocument timeline)
    {
        try
        {
            return ApplyCore(context, timeline);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization apply failed ({ex.GetType().Name}: {ex.Message}) — degrading to identity");
            return SynchronizationApplication.Identity(timeline, "synchronization error");
        }
    }

    private SynchronizationApplication ApplyCore(SynchronizationContext context, FilterDocument timeline)
    {
        if (context is null || timeline is null)
        {
            return SynchronizationApplication.Identity(timeline!, "invalid synchronization context");
        }

        var settings = Settings;

        // 1. Master switch.
        if (!settings.Enabled)
        {
            return SynchronizationApplication.Identity(timeline, "synchronization disabled");
        }

        var key = SynchronizationKey.For(context, timeline);

        // 2. Manual override has precedence over any automatic result.
        var manual = SafeGetManual(key);
        if (manual is not null)
        {
            if (manual.Disabled)
            {
                return SynchronizationApplication.Identity(timeline, "synchronization disabled for this record");
            }

            if (manual.LocalRuntimeMs is long localRuntime
                && context.RuntimeMs is long contextRuntime
                && Math.Abs(localRuntime - contextRuntime) > RuntimeStaleToleranceMs)
            {
                return new SynchronizationApplication(
                    Applied: false,
                    Document: timeline,
                    State: SynchronizationState.ManualOverride,
                    Method: SynchronizationMethod.Manual,
                    ScaleFactor: 1.0,
                    OffsetMs: 0,
                    RequiresReview: true,
                    Note: "media file runtime changed — manual offset needs re-confirmation",
                    Summary: null);
            }

            var manualTransform = TimelineTransformer.Transform(
                timeline,
                1.0,
                manual.OffsetMs,
                context.RuntimeMs,
                settings.ExcessiveClippingEntryRatio);

            if (manualTransform.Rejected)
            {
                return new SynchronizationApplication(
                    Applied: false,
                    Document: timeline,
                    State: SynchronizationState.ManualOverride,
                    Method: SynchronizationMethod.Manual,
                    ScaleFactor: 1.0,
                    OffsetMs: manual.OffsetMs,
                    RequiresReview: false,
                    Note: manualTransform.RejectReason ?? "manual correction rejected",
                    Summary: manualTransform.Summary);
            }

            var manualApplied = manualTransform.Summary.AnyChange;
            var manualRequiresReview = manualTransform.Summary.ExcessiveClipping;
            return new SynchronizationApplication(
                Applied: manualApplied,
                Document: manualApplied ? manualTransform.Document : timeline,
                State: SynchronizationState.ManualOverride,
                Method: SynchronizationMethod.Manual,
                ScaleFactor: 1.0,
                OffsetMs: manual.OffsetMs,
                RequiresReview: manualRequiresReview,
                Note: manualRequiresReview
                    ? "manual correction clipped entries — review recommended"
                    : null,
                Summary: manualTransform.Summary);
        }

        // 3. Cached automatic result.
        var result = SafeGetResult(key);
        if (result is not null)
        {
            if (result.AlgorithmVersion != settings.AlgorithmVersion
                || result.SettingsVersion != settings.SettingsVersion)
            {
                return SynchronizationApplication.Identity(timeline, "stale algorithm version");
            }

            if (!result.ApprovedForEnforcement && (settings.ReportOnly || !settings.AutoApplyHighConfidence))
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    $"report-only: automatic correction {result.OffsetMs.ToString(CultureInfo.InvariantCulture)} ms not applied");
            }

            if (result.Method == SynchronizationMethod.SubtitleTimingOnly
                && !(settings.EnableTimingOnlyMatching && result.ApprovedForEnforcement))
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    settings.EnableTimingOnlyMatching
                        ? "timing-only result requires approval"
                        : "timing-only matching disabled");
            }

            if (result.Status is not (SynchronizationState.AlreadyAligned
                or SynchronizationState.ConstantOffset
                or SynchronizationState.LinearDrift))
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    $"automatic status {result.Status} is not applicable");
            }

            if (result.Confidence < settings.MinConfidence)
            {
                return SynchronizationApplication.Identity(timeline, "automatic confidence below minimum");
            }

            if (Math.Abs(result.OffsetMs) > settings.MaxAutomaticOffsetMs)
            {
                return SynchronizationApplication.Identity(timeline, "automatic offset exceeds limit");
            }

            if (Math.Abs(result.ScaleFactor - 1.0) > settings.MaxAutomaticScaleDelta)
            {
                return SynchronizationApplication.Identity(timeline, "automatic scale factor exceeds limit");
            }

            if (result.ScaleFactor != 1.0 && !settings.EnableDriftCorrection)
            {
                return SynchronizationApplication.Identity(timeline, "drift correction disabled");
            }

            if (result.LocalRuntimeMs is long resultRuntime
                && context.RuntimeMs is long runtime
                && Math.Abs(resultRuntime - runtime) > RuntimeStaleToleranceMs)
            {
                return SynchronizationApplication.Identity(timeline, "cached result is stale");
            }

            if (result.Status == SynchronizationState.AlreadyAligned)
            {
                return new SynchronizationApplication(
                    Applied: false,
                    Document: timeline,
                    State: SynchronizationState.AlreadyAligned,
                    Method: result.Method,
                    ScaleFactor: result.ScaleFactor,
                    OffsetMs: result.OffsetMs,
                    RequiresReview: false,
                    Note: null,
                    Summary: null);
            }

            var autoTransform = TimelineTransformer.Transform(
                timeline,
                result.ScaleFactor,
                result.OffsetMs,
                context.RuntimeMs,
                settings.ExcessiveClippingEntryRatio,
                result.EntryAdjustments);

            if (autoTransform.Rejected)
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    autoTransform.RejectReason ?? "automatic correction rejected");
            }

            var autoApplied = autoTransform.Summary.AnyChange;
            var autoRequiresReview = autoTransform.Summary.ExcessiveClipping;
            return new SynchronizationApplication(
                Applied: autoApplied,
                Document: autoApplied ? autoTransform.Document : timeline,
                State: result.Status,
                Method: result.Method,
                ScaleFactor: result.ScaleFactor,
                OffsetMs: result.OffsetMs,
                RequiresReview: autoRequiresReview,
                Note: autoRequiresReview
                    ? "automatic correction clipped entries — review recommended"
                    : null,
                Summary: autoTransform.Summary)
            {
                AdjustmentCount = result.EntryAdjustments?.Count ?? 0
            };
        }

        // 4. Nothing cached.
        return SynchronizationApplication.Identity(timeline, null);
    }

    public ManualTimingAdjustment SetManualOffset(
        SynchronizationKey key,
        long offsetMs,
        long? localRuntimeMs,
        string fileIdentity)
    {
        ArgumentNullException.ThrowIfNull(key);
        var now = DateTimeOffset.UtcNow;
        var existing = SafeGetManual(key);
        var record = new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId ?? string.Empty,
            EpisodeKey = key.EpisodeKey ?? string.Empty,
            FilterId = key.FilterId ?? string.Empty,
            RevisionId = key.RevisionId,
            OffsetMs = offsetMs,
            LocalRuntimeMs = localRuntimeMs ?? existing?.LocalRuntimeMs,
            FileIdentity = string.IsNullOrEmpty(fileIdentity)
                ? existing?.FileIdentity ?? string.Empty
                : fileIdentity,
            Disabled = existing?.Disabled ?? false,
            CreatedAtUtc = existing?.CreatedAtUtc ?? now,
            UpdatedAtUtc = now
        };

        try
        {
            _store.SaveManual(record);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization manual save failed ({ex.GetType().Name}: {ex.Message})");
        }

        return record;
    }

    public bool ResetManualOffset(SynchronizationKey key)
    {
        if (key is null)
        {
            return false;
        }

        try
        {
            return _store.RemoveManual(key);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization manual reset failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    public ManualTimingAdjustment SetDisabled(
        SynchronizationKey key,
        bool disabled,
        long? localRuntimeMs,
        string fileIdentity)
    {
        ArgumentNullException.ThrowIfNull(key);
        var now = DateTimeOffset.UtcNow;
        var existing = SafeGetManual(key);
        var record = new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId ?? string.Empty,
            EpisodeKey = key.EpisodeKey ?? string.Empty,
            FilterId = key.FilterId ?? string.Empty,
            RevisionId = key.RevisionId,
            OffsetMs = existing?.OffsetMs ?? 0,
            LocalRuntimeMs = localRuntimeMs ?? existing?.LocalRuntimeMs,
            FileIdentity = string.IsNullOrEmpty(fileIdentity)
                ? existing?.FileIdentity ?? string.Empty
                : fileIdentity,
            Disabled = disabled,
            CreatedAtUtc = existing?.CreatedAtUtc ?? now,
            UpdatedAtUtc = now
        };

        try
        {
            _store.SaveManual(record);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization disable save failed ({ex.GetType().Name}: {ex.Message})");
        }

        return record;
    }

    public SynchronizationResult? GetResult(SynchronizationKey key)
    {
        try
        {
            return key is null ? null : _store.GetResult(key);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization result read failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    public ManualTimingAdjustment? GetManual(SynchronizationKey key)
    {
        try
        {
            return key is null ? null : _store.GetManual(key);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization manual read failed ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    public IReadOnlyList<SynchronizationResult> ListResults()
    {
        try
        {
            return _store.LoadResults();
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization results list failed ({ex.GetType().Name}: {ex.Message})");
            return Array.Empty<SynchronizationResult>();
        }
    }

    public IReadOnlyList<ManualTimingAdjustment> ListManual()
    {
        try
        {
            return _store.LoadManual();
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization manual list failed ({ex.GetType().Name}: {ex.Message})");
            return Array.Empty<ManualTimingAdjustment>();
        }
    }

    private ManualTimingAdjustment? SafeGetManual(SynchronizationKey key) => GetManual(key);

    private SynchronizationResult? SafeGetResult(SynchronizationKey key) => GetResult(key);

    // ---- Wave 2: analysis entry point, approval, invalidation ----

    public Task<SynchronizationResult> AnalyzeAsync(
        SynchronizationKey key,
        Guid itemId,
        long? runtimeMs,
        CancellationToken cancellationToken = default) =>
        AnalyzeCoreAsync(key, itemId, runtimeMs, persistResult: true, cancellationToken);

    public Task<SynchronizationResult> AnalyzeBenchmarkAsync(
        SynchronizationKey key,
        Guid itemId,
        long? runtimeMs,
        CancellationToken cancellationToken = default) =>
        AnalyzeCoreAsync(key, itemId, runtimeMs, persistResult: false, cancellationToken);

    private async Task<SynchronizationResult> AnalyzeCoreAsync(
        SynchronizationKey key,
        Guid itemId,
        long? runtimeMs,
        bool persistResult,
        CancellationToken cancellationToken)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var settings = Settings;
        var gate = GateFor(settings.BackgroundAnalysisConcurrency);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Invalidate any cached result first so a stale Approved flag never survives a re-run.
            // Benchmark mode never touches live cached results or manual records.
            if (persistResult)
            {
                Invalidate(key);
            }

            var effectiveItemId = itemId != Guid.Empty ? itemId : key.MediaItemId;
            var subtitleSource = _subtitleSource ?? Api.AngelFinRuntime.SynchronizationSubtitleSource;
            if (subtitleSource is null)
            {
                _warn?.Invoke("synchronization analyze: no local subtitle source wired");
                return BuildServiceFailure(key, settings, "subtitle source unavailable");
            }

            var path = ResolveMediaPath(effectiveItemId);
            var effectiveRuntimeMs = runtimeMs ?? ResolveMediaRuntime(effectiveItemId);
            var subtitleSet = await subtitleSource.GetAsync(
                effectiveItemId, path, effectiveRuntimeMs, settings, cancellationToken).ConfigureAwait(false);

            var document = FindDocument(key.FilterId);
            if (document is null)
            {
                _warn?.Invoke($"synchronization analyze: filter '{key.FilterId}' is not loaded");
                return BuildServiceFailure(key, settings, "filter not found");
            }

            var timeline = ResolveTimeline(document, key.EpisodeKey, out var timelineError);
            if (timeline is null)
            {
                return BuildServiceFailure(key, settings, timelineError ?? "episode not found");
            }

            var cues = subtitleSet?.Cues ?? (IReadOnlyList<SubtitleCue>)Array.Empty<SubtitleCue>();

            // Wave 5: optional audio fingerprint evidence, only on the analysis
            // path and only when audio analysis is explicitly enabled. Never
            // runs from playback.
            AudioAlignmentObservation? audioObservation = null;
            AudioSyncProvider? audioProvider = null;
            if (settings.EnableAudioAnalysis && _audioSamples is not null && !string.IsNullOrWhiteSpace(path))
            {
                audioProvider = new AudioSyncProvider(_audioSamples);
                var audioFingerprint = timeline.Meta?.Synchronization;
                if (audioFingerprint is not null)
                {
                    var alignment = await audioProvider.TryAlignToReferenceAudio(
                        path, audioFingerprint, settings, cancellationToken).ConfigureAwait(false);
                    if (alignment is not null)
                    {
                        audioObservation = new AudioAlignmentObservation(
                            alignment.OffsetMs,
                            alignment.Confidence,
                            alignment.PeakCorrelation,
                            alignment.PeakRatio,
                            alignment.WindowsUsed,
                            alignment.WindowsEvaluated,
                            alignment.TemporalCoverage);
                    }
                }
            }

            var request = new SynchronizationAnalysisRequest(
                key,
                timeline,
                cues,
                effectiveRuntimeMs,
                SubtitleKey: subtitleSet?.SubtitleKey ?? string.Empty,
                AudioTrackKey: string.Empty,
                FileIdentity: string.IsNullOrWhiteSpace(path) ? string.Empty : FileIdentity.Compute(path),
                LocalRuntimeFingerprint: string.Empty,
                AudioAlignment: audioObservation);

            var analyzer = new SynchronizationAnalyzer(_clock);
            var outcome = analyzer.Analyze(request, settings, cancellationToken);

            // Wave 5: subtitle-audio validation runs only after subtitle
            // analysis produced a result, only when audio is enabled, and can
            // only validate (never establish reference alignment).
            if (audioProvider is not null
                && cues.Count > 0
                && outcome?.Result is not null
                && outcome.Result.Status != SynchronizationState.Failed
                && (outcome.Result.Method is SynchronizationMethod.SubtitleAnchors
                    or SynchronizationMethod.SubtitleTimingFingerprint))
            {
                var validation = await audioProvider.TryValidateSubtitleAlignment(
                    path, cues, effectiveRuntimeMs ?? timeline.Edition?.RuntimeMs ?? 0, settings, cancellationToken)
                    .ConfigureAwait(false);
                var validated = AudioEvidenceCombiner.ApplyValidation(outcome, ToValidation(validation), settings);
                if (validated?.Result is not null)
                {
                    outcome = validated;
                }
            }

            if (outcome?.Result is null)
            {
                return BuildServiceFailure(key, settings, "analysis failed");
            }

            var result = outcome.Result;
            if (persistResult)
            {
                try
                {
                    _store.SaveResult(result);
                }
                catch (Exception ex)
                {
                    _warn?.Invoke($"synchronization result save failed ({ex.GetType().Name}: {ex.Message})");
                }

                TryAutoAcceptBinding(key, timeline, result, effectiveRuntimeMs, settings);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization analyze failed ({ex.GetType().Name}: {ex.Message})");
            return BuildServiceFailure(key, Settings, "analysis failed: " + ex.GetType().Name);
        }
        finally
        {
            gate.Release();
        }
    }

    private static SubtitleAudioValidation ToValidation(SubtitleAudioValidationResult result) => new(
        result.Outcome,
        result.AudioPeakOffsetMs,
        result.Confidence,
        result.WindowsEvaluated,
        result.WindowsUsed,
        result.WindowsConsistent,
        result.WindowsConflicting);

    public Task<SynchronizationResult?> ApproveAsync(SynchronizationKey key)
    {
        if (key is null)
        {
            return Task.FromResult<SynchronizationResult?>(null);
        }

        try
        {
            var stored = _store.GetResult(key);
            if (stored is null)
            {
                return Task.FromResult<SynchronizationResult?>(null);
            }

            stored.ApprovedForEnforcement = true;
            _store.SaveResult(stored);
            try
            {
                var document = FindDocument(key.FilterId);
                var timeline = document is null ? null : ResolveTimeline(document, key.EpisodeKey, out _);
                if (document is not null && timeline is not null)
                {
                    var runtimeMs = ResolveMediaRuntime(key.MediaItemId);
                    TryAutoAcceptBinding(key, timeline, stored, runtimeMs, Settings);
                }
            }
            catch
            {
                // Auto-binding is best-effort; approval must not fail because of it.
            }

            return Task.FromResult<SynchronizationResult?>(stored);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization approve failed ({ex.GetType().Name}: {ex.Message})");
            return Task.FromResult<SynchronizationResult?>(null);
        }
    }

    public bool Invalidate(SynchronizationKey key)
    {
        if (key is null)
        {
            return false;
        }

        try
        {
            return _store.Invalidate(key);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization invalidate failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    // ---- Wave 7: playback-match auto-enqueue + auto binding acceptance ----

    public void TryEnqueueForPlayback(
        SynchronizationContext context,
        FilterDocument timeline,
        string? episodeKey,
        FilterDocument document)
    {
        try
        {
            if (context is null || document is null)
            {
                return;
            }

            var settings = Settings;
            if (settings is null || !settings.Enabled || !settings.AutoAnalyzeOnMatch)
            {
                return;
            }

            if (string.Equals(settings.Mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var effectiveContext = string.IsNullOrWhiteSpace(episodeKey)
                ? context
                : context with { EpisodeKey = episodeKey };
            var key = SynchronizationKey.For(effectiveContext, document);
            if (key.MediaItemId == Guid.Empty || string.IsNullOrWhiteSpace(key.FilterId))
            {
                return;
            }

            var existing = GetResult(key);
            if (existing is not null
                && existing.AlgorithmVersion == settings.AlgorithmVersion
                && existing.SettingsVersion == settings.SettingsVersion)
            {
                return; // Current result already cached — nothing to do.
            }

            var queue = _analysisQueue ?? Api.AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return;
            }

            if (queue.Enqueue(key, "playback-match"))
            {
                try
                {
                    _analysisTaskKicker?.Invoke();
                }
                catch
                {
                    // Fail-open: the interval trigger still drains the queue.
                }
            }
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization playback enqueue failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private void TryAutoAcceptBinding(
        SynchronizationKey key,
        FilterDocument timeline,
        SynchronizationResult result,
        long? localRuntimeMs,
        SynchronizationSettings settings)
    {
        try
        {
            var filterTmdbId = timeline.Work?.TmdbId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            var itemTmdbId = ResolveItemTmdbId(key.MediaItemId);
            var accepted = AutoBindingService.TryAccept(
                key,
                timeline,
                result,
                localRuntimeMs,
                filterTmdbId,
                itemTmdbId,
                settings,
                msg => _warn?.Invoke(msg));
            if (accepted)
            {
                _warn?.Invoke(string.Create(
                    CultureInfo.InvariantCulture,
                    $"AngelFin sync: auto-accepted edition binding for item {key.MediaItemId:D} filter {key.FilterId} ({result.Status}, {result.OffsetMs} ms, conf {result.Confidence:0.###})"));
            }
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"synchronization auto-binding failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private string? ResolveItemTmdbId(Guid itemId)
    {
        if (itemId == Guid.Empty)
        {
            return null;
        }

        if (_tmdbResolver is not null)
        {
            try
            {
                var resolved = _tmdbResolver(itemId);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    return resolved;
                }
            }
            catch
            {
                // Resolver is best-effort.
            }
        }

        return null;
    }

    private static SemaphoreSlim GateFor(int concurrency)
    {
        var size = Math.Clamp(concurrency, 1, 4);
        lock (GateSync)
        {
            if (!ConcurrencyGates.TryGetValue(size, out var gate))
            {
                gate = new SemaphoreSlim(size, size);
                ConcurrencyGates[size] = gate;
            }

            return gate;
        }
    }

    private string? ResolveMediaPath(Guid itemId)
    {
        if (_pathResolver is null || itemId == Guid.Empty)
        {
            return null;
        }

        try
        {
            return _pathResolver(itemId);
        }
        catch
        {
            return null;
        }
    }

    private long? ResolveMediaRuntime(Guid itemId)
    {
        if (_runtimeResolver is null || itemId == Guid.Empty)
        {
            return null;
        }

        try
        {
            return _runtimeResolver(itemId);
        }
        catch
        {
            return null;
        }
    }

    private static FilterDocument? FindDocument(string? filterId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filterId) || Api.AngelFinRuntime.Filters is null)
            {
                return null;
            }

            foreach (var loaded in Api.AngelFinRuntime.Filters.LoadFromDirectory().Loaded)
            {
                var doc = loaded.Document;
                if (doc is not null && string.Equals(doc.FilterId, filterId, StringComparison.Ordinal))
                {
                    return doc;
                }
            }
        }
        catch
        {
            // Tolerate loader failures (treated as unknown filter).
        }

        return null;
    }

    private static FilterDocument? ResolveTimeline(FilterDocument doc, string? episodeKey, out string? error)
    {
        error = null;
        if (doc.Episodes is { Count: > 0 } episodes)
        {
            if (string.IsNullOrWhiteSpace(episodeKey))
            {
                return EffectiveTimeline.ForEpisode(doc, episodes[0]);
            }

            foreach (var block in episodes)
            {
                if (string.Equals(
                        SynchronizationKey.EpisodeKeyOf(block),
                        episodeKey,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return EffectiveTimeline.ForEpisode(doc, block);
                }
            }

            error = "episode not found";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(episodeKey))
        {
            error = "episode not found";
            return null;
        }

        return doc;
    }

    private static SynchronizationResult BuildServiceFailure(
        SynchronizationKey key, SynchronizationSettings settings, string error) => new()
    {
        MediaItemId = key.MediaItemId.ToString("D"),
        MediaSourceId = key.MediaSourceId ?? string.Empty,
        EpisodeKey = key.EpisodeKey ?? string.Empty,
        FilterId = key.FilterId ?? string.Empty,
        RevisionId = key.RevisionId,
        Status = SynchronizationState.Failed,
        Method = SynchronizationMethod.None,
        ScaleFactor = 1.0,
        RequiresReview = true,
        AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : 1,
        SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
        AnalyzedAtUtc = DateTimeOffset.UtcNow,
        ReviewReason = error
    };
}
