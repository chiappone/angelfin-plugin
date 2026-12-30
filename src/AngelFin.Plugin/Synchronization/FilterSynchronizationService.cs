using System;
using System.Collections.Generic;
using System.Globalization;
using AngelFin.Plugin.Filters;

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

    private readonly ISynchronizationStore _store;
    private readonly SynchronizationSettings? _fixedSettings;
    private readonly Action<string>? _warn;

    public FilterSynchronizationService(
        ISynchronizationStore store,
        SynchronizationSettings? settings = null,
        Action<string>? warn = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fixedSettings = settings;
        _warn = warn;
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

            if (settings.ReportOnly || !settings.AutoApplyHighConfidence)
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    $"report-only: automatic correction {result.OffsetMs.ToString(CultureInfo.InvariantCulture)} ms not applied");
            }

            if (result.Status is not (SynchronizationState.AlreadyAligned
                or SynchronizationState.ConstantOffset
                or SynchronizationState.LinearDrift))
            {
                return SynchronizationApplication.Identity(
                    timeline,
                    $"automatic status {result.Status} is not applicable");
            }

            if (result.RequiresReview)
            {
                return SynchronizationApplication.Identity(timeline, "automatic result requires review");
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
                settings.ExcessiveClippingEntryRatio);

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
                Summary: autoTransform.Summary);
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
}
