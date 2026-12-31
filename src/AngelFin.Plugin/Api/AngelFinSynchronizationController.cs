using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Filter timing synchronization API surface (W1 manual timing correction):
///
/// - GET  /AngelFin/synchronization                 — HTML fragment panel for the dashboard
/// - GET  /AngelFin/synchronization/status          — JSON results + manual records for a filter
/// - GET  /AngelFin/synchronization/media           — local media candidates (never sent to Community)
/// - POST /AngelFin/synchronization/manual          — create/update the absolute manual offset
/// - POST /AngelFin/synchronization/manual/reset    — remove the manual record
/// - POST /AngelFin/synchronization/disable         — toggle the per-record disable flag
/// - GET  /AngelFin/synchronization/preview         — server-side original vs adjusted preview
/// - GET/POST /AngelFin/synchronization/settings    — read/partial-update settings (clamped)
///
/// Administrator-only via <see cref="Policies.RequiresElevation"/> (the
/// controller convention also applies). Every handler is null-safe and
/// degrades to empty/error JSON instead of throwing into request handling.
/// </summary>
[ApiController]
[Route("AngelFin/synchronization")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class AngelFinSynchronizationController : ControllerBase
{
    private const int MaxMediaCandidates = 50;
    private const int MaxPreviewSample = 12;

    public sealed record SynchronizationIdentityRequest(
        string? FilterId,
        string? ItemId,
        string? MediaSourceId,
        string? EpisodeKey,
        string? RevisionId,
        long? OffsetMs,
        bool? Disabled);

    public sealed class SynchronizationSettingsPatch
    {
        [JsonPropertyName("mode")]
        public string? Mode { get; set; }

        [JsonPropertyName("enabled")]
        public bool? Enabled { get; set; }

        [JsonPropertyName("reportOnly")]
        public bool? ReportOnly { get; set; }

        [JsonPropertyName("autoAnalyzeOnDownload")]
        public bool? AutoAnalyzeOnDownload { get; set; }

        [JsonPropertyName("autoAnalyzeOnMatch")]
        public bool? AutoAnalyzeOnMatch { get; set; }

        [JsonPropertyName("autoAcceptBinding")]
        public bool? AutoAcceptBinding { get; set; }

        [JsonPropertyName("autoApplyHighConfidence")]
        public bool? AutoApplyHighConfidence { get; set; }

        [JsonPropertyName("enableDriftCorrection")]
        public bool? EnableDriftCorrection { get; set; }

        [JsonPropertyName("enableAudioAnalysis")]
        public bool? EnableAudioAnalysis { get; set; }

        [JsonPropertyName("maxAutomaticOffsetMs")]
        public long? MaxAutomaticOffsetMs { get; set; }

        [JsonPropertyName("maxAutomaticScaleDelta")]
        public double? MaxAutomaticScaleDelta { get; set; }

        [JsonPropertyName("minConfidence")]
        public double? MinConfidence { get; set; }

        [JsonPropertyName("backgroundAnalysisConcurrency")]
        public int? BackgroundAnalysisConcurrency { get; set; }

        [JsonPropertyName("manualOffsetLimitMs")]
        public long? ManualOffsetLimitMs { get; set; }

        [JsonPropertyName("excessiveClippingEntryRatio")]
        public double? ExcessiveClippingEntryRatio { get; set; }

        [JsonPropertyName("algorithmVersion")]
        public int? AlgorithmVersion { get; set; }

        [JsonPropertyName("settingsVersion")]
        public int? SettingsVersion { get; set; }

        [JsonPropertyName("minMatchedAnchors")]
        public int? MinMatchedAnchors { get; set; }

        [JsonPropertyName("minTemporalCoverage")]
        public double? MinTemporalCoverage { get; set; }

        [JsonPropertyName("minInlierRatio")]
        public double? MinInlierRatio { get; set; }

        [JsonPropertyName("minHoldoutCoverage")]
        public double? MinHoldoutCoverage { get; set; }

        [JsonPropertyName("maxMedianResidualMs")]
        public long? MaxMedianResidualMs { get; set; }

        [JsonPropertyName("maxP95ResidualMs")]
        public long? MaxP95ResidualMs { get; set; }

        [JsonPropertyName("alreadyAlignedToleranceMs")]
        public long? AlreadyAlignedToleranceMs { get; set; }

        [JsonPropertyName("minInlierToleranceMs")]
        public long? MinInlierToleranceMs { get; set; }

        [JsonPropertyName("maxInlierToleranceMs")]
        public long? MaxInlierToleranceMs { get; set; }

        [JsonPropertyName("enableTimingOnlyMatching")]
        public bool? EnableTimingOnlyMatching { get; set; }

        [JsonPropertyName("enableSubtitlecatFallbackForSync")]
        public bool? EnableSubtitlecatFallbackForSync { get; set; }

        [JsonPropertyName("driftMinAnchorsPerThird")]
        public int? DriftMinAnchorsPerThird { get; set; }

        [JsonPropertyName("editionChangeMinJumpMs")]
        public long? EditionChangeMinJumpMs { get; set; }

        [JsonPropertyName("editionChangeMinAnchorsPerSegment")]
        public int? EditionChangeMinAnchorsPerSegment { get; set; }

        [JsonPropertyName("editionChangeMinSegments")]
        public int? EditionChangeMinSegments { get; set; }

        [JsonPropertyName("driftSnapTolerance")]
        public double? DriftSnapTolerance { get; set; }

        [JsonPropertyName("timingOnlyMaxConfidence")]
        public double? TimingOnlyMaxConfidence { get; set; }

        [JsonPropertyName("fingerprintMinMatchedAnchors")]
        public int? FingerprintMinMatchedAnchors { get; set; }

        [JsonPropertyName("termAnchorSearchRangeMs")]
        public long? TermAnchorSearchRangeMs { get; set; }

        [JsonPropertyName("enableCoarseEntrySnap")]
        public bool? EnableCoarseEntrySnap { get; set; }

        [JsonPropertyName("coarseSnapWindowMs")]
        public long? CoarseSnapWindowMs { get; set; }

        [JsonPropertyName("coarseSnapPadMs")]
        public long? CoarseSnapPadMs { get; set; }

        [JsonPropertyName("ffmpegPath")]
        public string? FfmpegPath { get; set; }

        [JsonPropertyName("audioMinConfidence")]
        public double? AudioMinConfidence { get; set; }

        [JsonPropertyName("audioWindowCount")]
        public int? AudioWindowCount { get; set; }

        [JsonPropertyName("audioWindowSeconds")]
        public int? AudioWindowSeconds { get; set; }

        [JsonPropertyName("audioValidationToleranceMs")]
        public long? AudioValidationToleranceMs { get; set; }
    }

    private ISynchronizationStore? Store => AngelFinRuntime.SynchronizationStore;

    private IFilterSynchronizationService? Service => AngelFinRuntime.SynchronizationService;

    private List<SynchronizationMediaCandidate> ResolveMediaCandidates(FilterDocument doc)
    {
        try
        {
            var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
            var inventoryService = HttpContext?.RequestServices?.GetService(typeof(LibraryInventoryService)) as LibraryInventoryService;
            return SynchronizationMediaCandidates.Resolve(doc, inventoryService?.Current, libraryManager, MaxMediaCandidates);
        }
        catch
        {
            return new List<SynchronizationMediaCandidate>();
        }
    }

    private SynchronizationSettings CurrentSettings()
    {
        try
        {
            if (Service is { } service)
            {
                return service.Settings;
            }

            if (Store is { } store)
            {
                return store.LoadSettings();
            }
        }
        catch
        {
            // Degrade to defaults; never throw into request handling.
        }

        return new SynchronizationSettings().Clamp();
    }

    // ---- 1. GET /AngelFin/synchronization (HTML fragment) ----

    [HttpGet("")]
    public IActionResult GetPanel(
        [FromQuery] string? filterId = null,
        [FromQuery] string? itemId = null,
        [FromQuery] string? mediaSourceId = null,
        [FromQuery] string? episodeKey = null)
    {
        try
        {
            return Content(BuildPanelHtml(filterId, itemId, mediaSourceId, episodeKey), "text/html; charset=utf-8");
        }
        catch
        {
            return Content(
                "<div class='af-sync-card'><h3>Automatic Synchronization</h3><p class='muted'>Unable to render synchronization panel.</p></div>",
                "text/html; charset=utf-8");
        }
    }

    // ---- 2. GET /AngelFin/synchronization/status ----

    [HttpGet("status")]
    public IActionResult GetStatus([FromQuery] string? filterId = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filterId))
            {
                return BadRequest(new { ok = false, error = "filterId is required" });
            }

            var results = (Service?.ListResults() ?? Array.Empty<SynchronizationResult>())
                .Where(r => string.Equals(r.FilterId, filterId, StringComparison.Ordinal))
                .ToList();
            var manual = (Service?.ListManual() ?? Array.Empty<ManualTimingAdjustment>())
                .Where(m => string.Equals(m.FilterId, filterId, StringComparison.Ordinal))
                .ToList();

            return Ok(new { ok = true, filterId, results, manual });
        }
        catch
        {
            return Ok(new { ok = false, filterId, results = Array.Empty<SynchronizationResult>(), manual = Array.Empty<ManualTimingAdjustment>() });
        }
    }

    // ---- 3. GET /AngelFin/synchronization/media ----

    [HttpGet("media")]
    public IActionResult GetMedia([FromQuery] string? filterId = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filterId))
            {
                return BadRequest(new { ok = false, error = "filterId is required" });
            }

            var doc = FindDocument(filterId);
            if (doc is null)
            {
                return Ok(Array.Empty<object>());
            }

            var rows = ResolveMediaCandidates(doc)
                .Take(MaxMediaCandidates)
                .Select(c => new
                {
                    itemId = c.ItemId.ToString("D"),
                    mediaSourceId = c.MediaSourceId,
                    episodeKey = c.EpisodeKey,
                    path = c.Path,
                    runtimeMs = c.RuntimeMs,
                    name = c.Name
                })
                .ToList();
            return Ok(rows);
        }
        catch
        {
            return Ok(Array.Empty<object>());
        }
    }

    // ---- 4. POST /AngelFin/synchronization/manual ----

    [HttpPost("manual")]
    public async Task<IActionResult> SetManual()
    {
        return SetManualCore(await ReadIdentityAsync());
    }

    [NonAction]
    public IActionResult SetManualCore(SynchronizationIdentityRequest request)
    {
        try
        {
            if (!ValidateIdentity(request, out var key, out var offsetMs, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var settings = CurrentSettings();
            if (offsetMs!.Value > settings.ManualOffsetLimitMs || offsetMs.Value < -settings.ManualOffsetLimitMs)
            {
                return BadRequest(new
                {
                    ok = false,
                    error = $"offsetMs must be within ±{settings.ManualOffsetLimitMs.ToString(CultureInfo.InvariantCulture)} ms"
                });
            }

            var service = Service;
            if (service is null)
            {
                return Ok(new { ok = false, error = "synchronization service unavailable" });
            }

            var (runtimeMs, fileIdentity) = ResolveCandidateFile(request, key);
            var manual = service.SetManualOffset(key, offsetMs.Value, runtimeMs, fileIdentity);
            return Ok(new { ok = true, manual });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization request failed" });
        }
    }

    // ---- 5. POST /AngelFin/synchronization/manual/reset ----

    [HttpPost("manual/reset")]
    public async Task<IActionResult> ResetManual()
    {
        return ResetManualCore(await ReadIdentityAsync());
    }

    [NonAction]
    public IActionResult ResetManualCore(SynchronizationIdentityRequest request)
    {
        try
        {
            if (!ValidateIdentity(request, out var key, out _, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var service = Service;
            if (service is null)
            {
                return Ok(new { ok = false, error = "synchronization service unavailable" });
            }

            var removed = service.ResetManualOffset(key);
            return Ok(new { ok = true, removed });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization request failed" });
        }
    }

    // ---- 5b. Wave 2: analyze / reanalyze / approve ----

    [HttpPost("analyze")]
    public async Task<IActionResult> Analyze()
    {
        return await AnalyzeCore(await ReadIdentityAsync(), reanalyze: false).ConfigureAwait(false);
    }

    [HttpPost("reanalyze")]
    public async Task<IActionResult> Reanalyze()
    {
        return await AnalyzeCore(await ReadIdentityAsync(), reanalyze: true).ConfigureAwait(false);
    }

    [NonAction]
    public async Task<IActionResult> AnalyzeCore(SynchronizationIdentityRequest? request, bool reanalyze)
    {
        try
        {
            if (!ValidateIdentity(request, out var key, out _, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var service = Service;
            if (service is null)
            {
                return StatusCode(503, new { ok = false, error = "synchronization service unavailable" });
            }

            if (FindDocument(request!.FilterId) is null)
            {
                return NotFound(new { ok = false, error = "filter not found" });
            }

            if (reanalyze)
            {
                service.Invalidate(key);
            }

            var (runtimeMs, _) = ResolveCandidateFile(request, key);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                HttpContext?.RequestAborted ?? CancellationToken.None);
            // Bounded subtitle extraction timeout for the synchronous endpoint.
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

            var result = await service.AnalyzeAsync(key, key.MediaItemId, runtimeMs, timeoutCts.Token)
                .ConfigureAwait(false);
            if (result.Status == SynchronizationState.Failed)
            {
                return Ok(new { ok = false, error = result.ReviewReason ?? "analysis failed", result });
            }

            return Ok(new { ok = true, result });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(503, new { ok = false, error = "analysis canceled" });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization analysis failed" });
        }
    }

    [HttpPost("approve")]
    public async Task<IActionResult> Approve()
    {
        return await ApproveCore(await ReadIdentityAsync()).ConfigureAwait(false);
    }

    [NonAction]
    public async Task<IActionResult> ApproveCore(SynchronizationIdentityRequest? request)
    {
        try
        {
            if (!ValidateIdentity(request, out var key, out _, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var service = Service;
            if (service is null)
            {
                return StatusCode(503, new { ok = false, error = "synchronization service unavailable" });
            }

            var result = await service.ApproveAsync(key).ConfigureAwait(false);
            if (result is null)
            {
                return NotFound(new { ok = false, error = "no stored result" });
            }

            return Ok(new { ok = true, result });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization approve failed" });
        }
    }

    // ---- 5c. Wave 7: one-click Fix timing (analyze + auto-approve when eligible) ----

    [HttpPost("fix")]
    public async Task<IActionResult> Fix()
    {
        return await FixCore(await ReadIdentityAsync()).ConfigureAwait(false);
    }

    [NonAction]
    public async Task<IActionResult> FixCore(SynchronizationIdentityRequest? request)
    {
        try
        {
            // Wave 9: the row-level Fix timing button carries only filterId —
            // resolve the default target identity server-side exactly like the
            // panel does (manual record first, else first local media candidate).
            request = ResolveFixIdentity(request);
            if (!ValidateIdentity(request, out var key, out _, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var service = Service;
            if (service is null)
            {
                return StatusCode(503, new { ok = false, error = "synchronization service unavailable" });
            }

            var doc = FindDocument(request!.FilterId);
            if (doc is null)
            {
                return NotFound(new { ok = false, error = "filter not found" });
            }

            service.Invalidate(key);
            var (runtimeMs, _) = ResolveCandidateFile(request, key);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                HttpContext?.RequestAborted ?? CancellationToken.None);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

            var result = await service.AnalyzeAsync(key, key.MediaItemId, runtimeMs, timeoutCts.Token)
                .ConfigureAwait(false);
            if (result.Status == SynchronizationState.Failed)
            {
                return Ok(new { ok = false, error = result.ReviewReason ?? "analysis failed", result });
            }

            var settings = CurrentSettings();
            if (!IsAutomaticEligible(result, settings, runtimeMs))
            {
                return Ok(new
                {
                    ok = true,
                    action = "review",
                    reason = result.ReviewReason ?? "does not meet automatic timing gates",
                    result
                });
            }

            var approved = await service.ApproveAsync(key).ConfigureAwait(false) ?? result;
            try
            {
                var timeline = ResolveTimeline(doc, key.EpisodeKey);
                if (timeline is not null)
                {
                    var filterTmdbId = timeline.Work?.TmdbId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                    var itemTmdbId = ResolveItemTmdbId(key.MediaItemId);
                    AutoBindingService.TryAccept(
                        key,
                        timeline,
                        approved,
                        runtimeMs,
                        filterTmdbId,
                        itemTmdbId,
                        settings,
                        _ => { });
                }
            }
            catch
            {
                // Auto-binding is best-effort; the approval still stands.
            }

            return Ok(new { ok = true, action = "applied", result = approved });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(503, new { ok = false, error = "analysis canceled" });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization fix failed" });
        }
    }

    private static bool IsAutomaticEligible(
        SynchronizationResult result, SynchronizationSettings settings, long? localRuntimeMs)
    {
        if (result.Status is not (SynchronizationState.AlreadyAligned
            or SynchronizationState.ConstantOffset
            or SynchronizationState.LinearDrift))
        {
            return false;
        }

        if (result.Confidence < settings.MinConfidence)
        {
            return false;
        }

        if (Math.Abs(result.OffsetMs) > settings.MaxAutomaticOffsetMs)
        {
            return false;
        }

        if (Math.Abs(result.ScaleFactor - 1.0) > settings.MaxAutomaticScaleDelta)
        {
            return false;
        }

        if (result.ScaleFactor != 1.0 && !settings.EnableDriftCorrection)
        {
            return false;
        }

        if (result.AlgorithmVersion != settings.AlgorithmVersion
            || result.SettingsVersion != settings.SettingsVersion)
        {
            return false;
        }

        if (result.LocalRuntimeMs is long resultRuntime
            && localRuntimeMs is long runtime
            && Math.Abs(resultRuntime - runtime) > 1500)
        {
            return false;
        }

        return true;
    }

    private string? ResolveItemTmdbId(Guid itemId)
    {
        try
        {
            var inventoryService = HttpContext?.RequestServices?.GetService(typeof(LibraryInventoryService))
                as LibraryInventoryService;
            var inventory = inventoryService?.Current;
            if (inventory?.Items is not null
                && inventory.Items.TryGetValue(itemId.ToString("D"), out var item)
                && !string.IsNullOrWhiteSpace(item?.TmdbId))
            {
                return item!.TmdbId;
            }

            var libraryManager = HttpContext?.RequestServices?.GetService(typeof(ILibraryManager)) as ILibraryManager;
            var jfItem = libraryManager?.GetItemById(itemId);
            if (jfItem?.ProviderIds is not null)
            {
                if (jfItem.ProviderIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
                {
                    return tmdb;
                }

                foreach (var pair in jfItem.ProviderIds)
                {
                    if (string.Equals(pair.Key, "tmdb", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        return pair.Value;
                    }
                }
            }
        }
        catch
        {
            // Best-effort only.
        }

        return null;
    }

    // ---- 6. POST /AngelFin/synchronization/disable ----

    [HttpPost("disable")]
    public async Task<IActionResult> SetDisabled()
    {
        return SetDisabledCore(await ReadIdentityAsync());
    }

    [NonAction]
    public IActionResult SetDisabledCore(SynchronizationIdentityRequest request)
    {
        try
        {
            if (!ValidateIdentity(request, out var key, out _, out var error))
            {
                return BadRequest(new { ok = false, error });
            }

            var service = Service;
            if (service is null)
            {
                return Ok(new { ok = false, error = "synchronization service unavailable" });
            }

            var (runtimeMs, fileIdentity) = ResolveCandidateFile(request, key);
            var manual = service.SetDisabled(key, request.Disabled ?? false, runtimeMs, fileIdentity);
            return Ok(new { ok = true, manual });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization request failed" });
        }
    }

    // ---- 7. GET /AngelFin/synchronization/preview ----

    [HttpGet("preview")]
    public IActionResult GetPreview(
        [FromQuery] string? filterId = null,
        [FromQuery] string? itemId = null,
        [FromQuery] string? mediaSourceId = null,
        [FromQuery] string? episodeKey = null,
        [FromQuery] long? offsetMs = null,
        [FromQuery] double? scaleFactor = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filterId))
            {
                return BadRequest(new { ok = false, error = "filterId is required" });
            }

            var doc = FindDocument(filterId);
            if (doc is null)
            {
                return NotFound(new { ok = false, error = "filter not found" });
            }

            var timeline = ResolveTimeline(doc, episodeKey);
            if (timeline is null)
            {
                return NotFound(new { ok = false, error = "episode not found" });
            }

            Guid.TryParse(itemId, out var itemGuid);
            var key = new SynchronizationKey(
                itemGuid,
                mediaSourceId ?? string.Empty,
                episodeKey ?? string.Empty,
                doc.FilterId ?? string.Empty,
                doc.RevisionId);

            var settings = CurrentSettings();
            var result = Service?.GetResult(key);
            var manual = Service?.GetManual(key);

            var effectiveScale = scaleFactor ?? result?.ScaleFactor ?? 1.0;
            var effectiveOffset = offsetMs ?? manual?.OffsetMs ?? result?.OffsetMs ?? 0;
            var state = manual is not null ? SynchronizationState.ManualOverride : result?.Status ?? SynchronizationState.NotAnalyzed;

            if (offsetMs is null && scaleFactor is null && manual is null && result is null)
            {
                // No stored correction: report the identity transform state.
                effectiveScale = 1.0;
                effectiveOffset = 0;
            }

            var adjustments = manual is null && offsetMs is null && scaleFactor is null
                && result?.EntryAdjustments is { Count: > 0 }
                ? result.EntryAdjustments
                : null;
            var transform = TimelineTransformer.Transform(
                timeline,
                effectiveScale,
                effectiveOffset,
                runtimeMs: null,
                settings.ExcessiveClippingEntryRatio,
                adjustments);
            var summary = transform.Summary;
            var sample = BuildPreviewSample(timeline, effectiveScale, effectiveOffset, MaxPreviewSample, adjustments);
            var entryAdjustments = adjustments?
                .Select(a => (object)new
                {
                    entryIndex = a.EntryIndex,
                    originalStartMs = a.OriginalStartMs,
                    startMs = a.StartMs,
                    endMs = a.EndMs
                })
                .ToList();

            return Ok(new
            {
                ok = !transform.Rejected,
                state = state.ToString(),
                offsetMs = effectiveOffset,
                scaleFactor = effectiveScale,
                rejectReason = transform.RejectReason,
                summary = new
                {
                    totalEntries = summary.TotalEntries,
                    transformedEntries = summary.TransformedEntries,
                    clampedStarts = summary.ClampedStarts,
                    clampedEnds = summary.ClampedEnds,
                    droppedBeforeStart = summary.DroppedBeforeStart,
                    droppedAfterEnd = summary.DroppedAfterEnd,
                    droppedDegenerate = summary.DroppedDegenerate,
                    clippedEntryRatio = summary.ClippedEntryRatio,
                    excessiveClipping = summary.ExcessiveClipping,
                    anyChange = summary.AnyChange
                },
                adjustmentCount = adjustments?.Count ?? 0,
                entryAdjustments,
                sample
            });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization preview failed" });
        }
    }

    // ---- 8. GET/POST /AngelFin/synchronization/settings ----

    [HttpGet("settings")]
    public IActionResult GetSettings()
    {
        try
        {
            return Ok(CurrentSettings());
        }
        catch
        {
            return Ok(new SynchronizationSettings().Clamp());
        }
    }

    [HttpPost("settings")]
    public async Task<IActionResult> SaveSettings()
    {
        return SaveSettingsCore(await ReadSettingsPatchAsync());
    }

    [NonAction]
    public IActionResult SaveSettingsCore(SynchronizationSettingsPatch? patch)
    {
        try
        {
            var store = Store;
            if (store is null)
            {
                return Ok(new { ok = false, error = "synchronization store unavailable" });
            }

            var settings = store.LoadSettings() ?? new SynchronizationSettings();
            if (patch is not null)
            {
                // Wave 7: a provided mode applies its preset first; explicit
                // per-field overrides below win over the preset.
                if (!string.IsNullOrWhiteSpace(patch.Mode))
                {
                    settings.Mode = SynchronizationSettings.NormalizeMode(patch.Mode);
                    settings.ApplyModePreset();
                }

                if (patch.Enabled is bool enabled) settings.Enabled = enabled;
                if (patch.ReportOnly is bool reportOnly) settings.ReportOnly = reportOnly;
                if (patch.AutoAnalyzeOnDownload is bool autoAnalyze) settings.AutoAnalyzeOnDownload = autoAnalyze;
                if (patch.AutoAnalyzeOnMatch is bool autoAnalyzeOnMatch) settings.AutoAnalyzeOnMatch = autoAnalyzeOnMatch;
                if (patch.AutoAcceptBinding is bool autoAcceptBinding) settings.AutoAcceptBinding = autoAcceptBinding;
                if (patch.AutoApplyHighConfidence is bool autoApply) settings.AutoApplyHighConfidence = autoApply;
                if (patch.EnableDriftCorrection is bool drift) settings.EnableDriftCorrection = drift;
                if (patch.EnableAudioAnalysis is bool audio) settings.EnableAudioAnalysis = audio;
                if (patch.MaxAutomaticOffsetMs is long maxOffset) settings.MaxAutomaticOffsetMs = maxOffset;
                if (patch.MaxAutomaticScaleDelta is double maxScale) settings.MaxAutomaticScaleDelta = maxScale;
                if (patch.MinConfidence is double minConfidence) settings.MinConfidence = minConfidence;
                if (patch.BackgroundAnalysisConcurrency is int concurrency) settings.BackgroundAnalysisConcurrency = concurrency;
                if (patch.ManualOffsetLimitMs is long manualLimit) settings.ManualOffsetLimitMs = manualLimit;
                if (patch.ExcessiveClippingEntryRatio is double clipping) settings.ExcessiveClippingEntryRatio = clipping;
                if (patch.AlgorithmVersion is int algorithmVersion) settings.AlgorithmVersion = algorithmVersion;
                if (patch.SettingsVersion is int settingsVersion) settings.SettingsVersion = settingsVersion;
                if (patch.MinMatchedAnchors is int minMatchedAnchors) settings.MinMatchedAnchors = minMatchedAnchors;
                if (patch.MinTemporalCoverage is double minTemporalCoverage) settings.MinTemporalCoverage = minTemporalCoverage;
                if (patch.MinInlierRatio is double minInlierRatio) settings.MinInlierRatio = minInlierRatio;
                if (patch.MinHoldoutCoverage is double minHoldoutCoverage) settings.MinHoldoutCoverage = minHoldoutCoverage;
                if (patch.MaxMedianResidualMs is long maxMedianResidual) settings.MaxMedianResidualMs = maxMedianResidual;
                if (patch.MaxP95ResidualMs is long maxP95Residual) settings.MaxP95ResidualMs = maxP95Residual;
                if (patch.AlreadyAlignedToleranceMs is long alreadyAlignedTolerance) settings.AlreadyAlignedToleranceMs = alreadyAlignedTolerance;
                if (patch.MinInlierToleranceMs is long minInlierTolerance) settings.MinInlierToleranceMs = minInlierTolerance;
                if (patch.MaxInlierToleranceMs is long maxInlierTolerance) settings.MaxInlierToleranceMs = maxInlierTolerance;
                if (patch.EnableTimingOnlyMatching is bool timingOnly) settings.EnableTimingOnlyMatching = timingOnly;
                if (patch.EnableSubtitlecatFallbackForSync is bool subtitlecatFallback) settings.EnableSubtitlecatFallbackForSync = subtitlecatFallback;
                if (patch.DriftMinAnchorsPerThird is int driftMinPerThird) settings.DriftMinAnchorsPerThird = driftMinPerThird;
                if (patch.EditionChangeMinJumpMs is long editionMinJump) settings.EditionChangeMinJumpMs = editionMinJump;
                if (patch.EditionChangeMinAnchorsPerSegment is int editionMinPerSegment) settings.EditionChangeMinAnchorsPerSegment = editionMinPerSegment;
                if (patch.EditionChangeMinSegments is int editionMinSegments) settings.EditionChangeMinSegments = editionMinSegments;
                if (patch.DriftSnapTolerance is double driftSnapTolerance) settings.DriftSnapTolerance = driftSnapTolerance;
                if (patch.TimingOnlyMaxConfidence is double timingOnlyMaxConfidence) settings.TimingOnlyMaxConfidence = timingOnlyMaxConfidence;
                if (patch.FingerprintMinMatchedAnchors is int fingerprintMinMatchedAnchors) settings.FingerprintMinMatchedAnchors = fingerprintMinMatchedAnchors;
                if (patch.TermAnchorSearchRangeMs is long termAnchorSearchRangeMs) settings.TermAnchorSearchRangeMs = termAnchorSearchRangeMs;
                if (patch.EnableCoarseEntrySnap is bool enableCoarseEntrySnap) settings.EnableCoarseEntrySnap = enableCoarseEntrySnap;
                if (patch.CoarseSnapWindowMs is long coarseSnapWindowMs) settings.CoarseSnapWindowMs = coarseSnapWindowMs;
                if (patch.CoarseSnapPadMs is long coarseSnapPadMs) settings.CoarseSnapPadMs = coarseSnapPadMs;
                if (patch.FfmpegPath is not null) settings.FfmpegPath = patch.FfmpegPath;
                if (patch.AudioMinConfidence is double audioMinConfidence) settings.AudioMinConfidence = audioMinConfidence;
                if (patch.AudioWindowCount is int audioWindowCount) settings.AudioWindowCount = audioWindowCount;
                if (patch.AudioWindowSeconds is int audioWindowSeconds) settings.AudioWindowSeconds = audioWindowSeconds;
                if (patch.AudioValidationToleranceMs is long audioValidationToleranceMs) settings.AudioValidationToleranceMs = audioValidationToleranceMs;
            }

            settings.Clamp();
            store.SaveSettings(settings);
            return Ok(new { ok = true, settings });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization settings update failed" });
        }
    }

    // ---- 10. Wave 5: benchmark / diagnostic endpoints ----

    public sealed class SyncBenchmarkGroundTruthEntry
    {
        [JsonPropertyName("filterId")]
        public string? FilterId { get; set; }

        [JsonPropertyName("itemId")]
        public string? ItemId { get; set; }

        [JsonPropertyName("mediaSourceId")]
        public string? MediaSourceId { get; set; }

        [JsonPropertyName("episodeKey")]
        public string? EpisodeKey { get; set; }

        [JsonPropertyName("offsetMs")]
        public long? OffsetMs { get; set; }

        [JsonPropertyName("scale")]
        public double? Scale { get; set; }
    }

    public sealed class SyncBenchmarkRequest
    {
        [JsonPropertyName("limit")]
        public int? Limit { get; set; }

        [JsonPropertyName("filterIds")]
        public List<string>? FilterIds { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("dryRun")]
        public bool? DryRun { get; set; }

        [JsonPropertyName("groundTruths")]
        public List<SyncBenchmarkGroundTruthEntry>? GroundTruths { get; set; }
    }

    [HttpPost("benchmark")]
    public async Task<IActionResult> RunBenchmark()
    {
        return RunBenchmarkCore(await ReadBenchmarkRequestAsync().ConfigureAwait(false));
    }

    [NonAction]
    public IActionResult RunBenchmarkCore(SyncBenchmarkRequest? request)
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            var coordinator = AngelFinRuntime.SynchronizationBenchmark;
            if (queue is null || coordinator is null)
            {
                return Ok(new { ok = false, error = "synchronization benchmark unavailable" });
            }

            var limit = Math.Clamp(
                request?.Limit ?? SyncBenchmarkRunner.DefaultLimit, 1, SyncBenchmarkRunner.MaxLimit);
            var filterIds = new HashSet<string>(StringComparer.Ordinal);
            if (request?.FilterIds is not null)
            {
                foreach (var id in request.FilterIds)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        filterIds.Add(id.Trim());
                    }
                }
            }

            var loaded = AngelFinRuntime.Filters?.LoadFromDirectory().Loaded;
            var items = new List<SyncBenchmarkJobItem>();
            if (loaded is not null)
            {
                foreach (var entry in loaded)
                {
                    var doc = entry?.Document;
                    if (doc is null)
                    {
                        continue;
                    }

                    if (filterIds.Count > 0 && !filterIds.Contains(doc.FilterId ?? string.Empty))
                    {
                        continue;
                    }

                    foreach (var candidate in ResolveMediaCandidates(doc).Take(MaxMediaCandidates))
                    {
                        if (items.Count >= limit)
                        {
                            break;
                        }

                        var key = new SynchronizationKey(
                            candidate.ItemId,
                            candidate.MediaSourceId ?? string.Empty,
                            candidate.EpisodeKey ?? string.Empty,
                            doc.FilterId ?? string.Empty,
                            doc.RevisionId);
                        var groundTruth = FindGroundTruth(request?.GroundTruths, key);
                        string? pathHash = null;
                        if (!string.IsNullOrWhiteSpace(candidate.Path))
                        {
                            var identity = FileIdentity.Compute(candidate.Path);
                            pathHash = string.IsNullOrWhiteSpace(identity) ? null : identity;
                        }

                        items.Add(new SyncBenchmarkJobItem
                        {
                            Key = key.ToStorageKey(),
                            FilterId = key.FilterId,
                            MediaItemId = key.MediaItemId.ToString("D"),
                            MediaSourceId = key.MediaSourceId,
                            EpisodeKey = key.EpisodeKey,
                            RevisionId = key.RevisionId,
                            RuntimeMs = candidate.RuntimeMs,
                            GroundTruthOffsetMs = groundTruth?.OffsetMs,
                            GroundTruthScale = groundTruth?.Scale,
                            PathHash = pathHash
                        });
                    }

                    if (items.Count >= limit)
                    {
                        break;
                    }
                }
            }

            var job = coordinator.CreateJob(items, limit);
            var enqueued = 0;
            foreach (var item in items)
            {
                if (!Guid.TryParse(item.MediaItemId, out var itemGuid))
                {
                    continue;
                }

                var key = new SynchronizationKey(
                    itemGuid, item.MediaSourceId, item.EpisodeKey, item.FilterId, item.RevisionId);
                if (queue.Enqueue(key, "benchmark", explicitReanalyze: true, benchmarkId: job.BenchmarkId))
                {
                    enqueued++;
                }
            }

            if (enqueued > 0)
            {
                KickAnalysisTask();
            }

            return Ok(new
            {
                ok = true,
                benchmarkId = job.BenchmarkId,
                total = job.TotalItems,
                enqueued,
                dryRun = true,
                status = job.Status,
                reportFile = (string?)null,
                note = SyncBenchmarkRunner.ReportNote
            });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization benchmark request failed" });
        }
    }

    [HttpGet("benchmark/{id}")]
    public IActionResult GetBenchmark([FromRoute] string? id)
    {
        try
        {
            var coordinator = AngelFinRuntime.SynchronizationBenchmark;
            if (coordinator is null)
            {
                return Ok(new { ok = false, error = "synchronization benchmark unavailable" });
            }

            if (!SyncBenchmarkCoordinator.IsSafeJobId(id))
            {
                return BadRequest(new { ok = false, error = "invalid benchmark id" });
            }

            var job = coordinator.GetJob(id);
            if (job is null)
            {
                return NotFound(new { ok = false, error = "benchmark not found" });
            }

            return Ok(new
            {
                ok = true,
                benchmarkId = job.BenchmarkId,
                status = job.Status,
                totalItems = job.TotalItems,
                completedItems = job.CompletedItems,
                createdAtUtc = job.CreatedAtUtc,
                finishedAtUtc = job.FinishedAtUtc,
                reportFile = job.ReportFile,
                dryRun = true,
                playbackChanged = false,
                summary = job.Summary,
                summaryText = SyncBenchmarkRunner.Summarize(job.Summary),
                note = SyncBenchmarkRunner.ReportNote
            });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization benchmark status failed" });
        }
    }

    private static SyncBenchmarkGroundTruthEntry? FindGroundTruth(
        List<SyncBenchmarkGroundTruthEntry>? groundTruths,
        SynchronizationKey key)
    {
        if (groundTruths is null || groundTruths.Count == 0)
        {
            return null;
        }

        var itemId = key.MediaItemId.ToString("D");
        foreach (var entry in groundTruths)
        {
            if (entry is null)
            {
                continue;
            }

            if (!string.Equals(entry.FilterId?.Trim(), key.FilterId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(entry.ItemId?.Trim(), itemId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.MediaSourceId)
                && !string.Equals(entry.MediaSourceId, key.MediaSourceId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.EpisodeKey)
                && !string.Equals(entry.EpisodeKey, key.EpisodeKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return entry;
        }

        return null;
    }

    private async Task<SyncBenchmarkRequest?> ReadBenchmarkRequestAsync()
    {
        if (HttpContext is null)
        {
            return null;
        }

        try
        {
            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync().ConfigureAwait(false);
                var request = new SyncBenchmarkRequest();
                var rawLimit = form["limit"].ToString();
                if (int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit))
                {
                    request.Limit = limit;
                }

                var filterIds = new List<string>();
                foreach (var value in form["filterIds"])
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            filterIds.Add(part);
                        }
                    }
                }

                if (filterIds.Count > 0)
                {
                    request.FilterIds = filterIds;
                }

                var scope = form["scope"].ToString();
                request.Scope = string.IsNullOrWhiteSpace(scope) ? null : scope;
                return request;
            }

            return await Request.ReadFromJsonAsync<SyncBenchmarkRequest>().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException
                                       or System.IO.IOException)
        {
            return null;
        }
    }

    // ---- 9. Wave 3: analysis queue endpoints ----

    [HttpGet("queue")]
    public IActionResult GetQueue()
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            var settings = CurrentSettings();
            if (queue is null)
            {
                return Ok(new
                {
                    ok = false,
                    error = "synchronization queue unavailable",
                    paused = false,
                    autoAnalyzeOnDownload = settings.AutoAnalyzeOnDownload,
                    counts = new { queued = 0, running = 0, done = 0, failed = 0, canceled = 0, total = 0 },
                    stats = (SynchronizationAnalysisStats?)null
                });
            }

            var counts = queue.Counts();
            var stats = AngelFinRuntime.SynchronizationAnalysisStats?.Load();
            return Ok(new
            {
                ok = true,
                paused = queue.Paused,
                autoAnalyzeOnDownload = settings.AutoAnalyzeOnDownload,
                counts = new
                {
                    queued = counts.Queued,
                    running = counts.Running,
                    done = counts.Done,
                    failed = counts.Failed,
                    canceled = counts.Canceled,
                    total = counts.Total
                },
                stats
            });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization queue unavailable" });
        }
    }

    [HttpPost("queue/pause")]
    public IActionResult PauseQueue()
    {
        return PauseQueueCore();
    }

    [NonAction]
    public IActionResult PauseQueueCore()
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return Ok(new { ok = false, error = "synchronization queue unavailable" });
            }

            queue.Paused = true;
            return Ok(new { ok = true, paused = true });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization queue pause failed" });
        }
    }

    [HttpPost("queue/resume")]
    public IActionResult ResumeQueue()
    {
        return ResumeQueueCore();
    }

    [NonAction]
    public IActionResult ResumeQueueCore()
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return Ok(new { ok = false, error = "synchronization queue unavailable" });
            }

            queue.Paused = false;
            return Ok(new { ok = true, paused = false });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization queue resume failed" });
        }
    }

    [HttpPost("queue/cancel")]
    public IActionResult CancelQueue()
    {
        return CancelQueueCore();
    }

    [NonAction]
    public IActionResult CancelQueueCore()
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return Ok(new { ok = false, error = "synchronization queue unavailable" });
            }

            var canceled = queue.CancelAll();
            return Ok(new { ok = true, canceled });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization queue cancel failed" });
        }
    }

    [HttpPost("queue/scan")]
    public async Task<IActionResult> ScanQueue()
    {
        int? limit = null;
        try
        {
            if (HttpContext is not null)
            {
                if (Request.HasFormContentType)
                {
                    var form = await Request.ReadFormAsync().ConfigureAwait(false);
                    var raw = form["limit"].ToString();
                    if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    {
                        limit = parsed;
                    }
                }
                else if (Request.ContentLength is > 0 || Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
                {
                    try
                    {
                        var body = await Request.ReadFromJsonAsync<QueueScanRequest>().ConfigureAwait(false);
                        limit = body?.Limit;
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException
                                                   or System.IO.IOException)
                    {
                        // No JSON body / malformed body — use defaults.
                    }
                }
            }
        }
        catch
        {
            limit = null;
        }

        return ScanQueueCore(limit);
    }

    public sealed record QueueScanRequest(int? Limit);

    [NonAction]
    public IActionResult ScanQueueCore(int? limit = null)
    {
        try
        {
            var queue = AngelFinRuntime.SynchronizationAnalysisQueue;
            if (queue is null)
            {
                return Ok(new { ok = false, error = "synchronization queue unavailable", enqueued = 0 });
            }

            var effectiveLimit = Math.Clamp(limit ?? 25, 1, 200);
            var settings = CurrentSettings();
            var store = Store;
            var enqueued = 0;

            var loadedFilters = AngelFinRuntime.Filters?.LoadFromDirectory().Loaded;
            if (loadedFilters is null)
            {
                return Ok(new { ok = true, enqueued });
            }

            foreach (var loaded in loadedFilters)
            {
                var doc = loaded.Document;
                if (doc is null)
                {
                    continue;
                }

                foreach (var candidate in ResolveMediaCandidates(doc).Take(MaxMediaCandidates))
                {
                    var key = new SynchronizationKey(
                        candidate.ItemId,
                        candidate.MediaSourceId ?? string.Empty,
                        candidate.EpisodeKey ?? string.Empty,
                        doc.FilterId ?? string.Empty,
                        doc.RevisionId);

                    var existing = store?.GetResult(key);
                    if (existing is not null
                        && existing.AlgorithmVersion == settings.AlgorithmVersion
                        && existing.SettingsVersion == settings.SettingsVersion)
                    {
                        continue;
                    }

                    if (queue.HasEntry(key))
                    {
                        continue;
                    }

                    if (queue.Enqueue(key, "scan-unprocessed"))
                    {
                        enqueued++;
                        if (enqueued >= effectiveLimit)
                        {
                            KickAnalysisTask();
                            return Ok(new { ok = true, enqueued });
                        }
                    }
                }
            }

            if (enqueued > 0)
            {
                KickAnalysisTask();
            }

            return Ok(new { ok = true, enqueued });
        }
        catch
        {
            return Ok(new { ok = false, error = "synchronization queue scan failed", enqueued = 0 });
        }
    }

    private void KickAnalysisTask()
    {
        try
        {
            var taskManager = HttpContext?.RequestServices?.GetService(typeof(ITaskManager)) as ITaskManager;
            taskManager?.QueueScheduledTask<Scheduling.SynchronizationAnalysisJellyfinTask>();
        }
        catch
        {
            // Fail-open: the interval trigger still drains the queue.
        }
    }

    // ---- shared helpers ----

    private FilterDocument? FindDocument(string? filterId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filterId) || AngelFinRuntime.Filters is null)
            {
                return null;
            }

            foreach (var loaded in AngelFinRuntime.Filters.LoadFromDirectory().Loaded)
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
            // Tolerate loader failures.
        }

        return null;
    }

    private static FilterDocument? ResolveTimeline(FilterDocument doc, string? episodeKey)
    {
        if (doc.Episodes is { Count: > 0 } && !string.IsNullOrWhiteSpace(episodeKey))
        {
            var episode = doc.Episodes.FirstOrDefault(e =>
                string.Equals(SynchronizationKey.EpisodeKeyOf(e), episodeKey, StringComparison.OrdinalIgnoreCase));
            return episode is null ? null : EffectiveTimeline.ForEpisode(doc, episode);
        }

        if (doc.Episodes is { Count: > 0 } && string.IsNullOrWhiteSpace(episodeKey))
        {
            // No episode specified for a series doc: use the first block (read-only preview).
            return EffectiveTimeline.ForEpisode(doc, doc.Episodes[0]);
        }

        return doc;
    }

    private bool ValidateIdentity(
        SynchronizationIdentityRequest? request,
        out SynchronizationKey key,
        out long? offsetMs,
        out string error)
    {
        key = null!;
        offsetMs = request?.OffsetMs;
        error = string.Empty;

        if (request is null || string.IsNullOrWhiteSpace(request.FilterId))
        {
            error = "filterId is required";
            return false;
        }

        if (!Guid.TryParse(request.ItemId, out var itemGuid) || itemGuid == Guid.Empty)
        {
            error = "itemId must be a valid Jellyfin item id";
            return false;
        }

        key = new SynchronizationKey(
            itemGuid,
            request.MediaSourceId ?? string.Empty,
            request.EpisodeKey ?? string.Empty,
            request.FilterId.Trim(),
            string.IsNullOrWhiteSpace(request.RevisionId) ? null : request.RevisionId);
        return true;
    }

    private SynchronizationIdentityRequest? ResolveFixIdentity(SynchronizationIdentityRequest? request)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.FilterId)
            || !string.IsNullOrWhiteSpace(request.ItemId))
        {
            return request;
        }

        var doc = FindDocument(request.FilterId);
        if (doc is null)
        {
            return request;
        }

        try
        {
            var manual = (Service?.ListManual() ?? Array.Empty<ManualTimingAdjustment>())
                .FirstOrDefault(m => string.Equals(m.FilterId, request.FilterId, StringComparison.Ordinal));
            if (manual is not null && !string.IsNullOrWhiteSpace(manual.MediaItemId))
            {
                return request with
                {
                    ItemId = manual.MediaItemId,
                    MediaSourceId = string.IsNullOrWhiteSpace(request.MediaSourceId) ? manual.MediaSourceId : request.MediaSourceId,
                    EpisodeKey = string.IsNullOrWhiteSpace(request.EpisodeKey) ? manual.EpisodeKey : request.EpisodeKey,
                    RevisionId = string.IsNullOrWhiteSpace(request.RevisionId) ? manual.RevisionId : request.RevisionId
                };
            }

            var candidate = ResolveMediaCandidates(doc).FirstOrDefault();
            if (candidate is null)
            {
                return request;
            }

            return request with
            {
                ItemId = candidate.ItemId.ToString("D"),
                MediaSourceId = string.IsNullOrWhiteSpace(request.MediaSourceId) ? candidate.MediaSourceId : request.MediaSourceId,
                EpisodeKey = string.IsNullOrWhiteSpace(request.EpisodeKey) ? candidate.EpisodeKey : request.EpisodeKey,
                RevisionId = string.IsNullOrWhiteSpace(request.RevisionId) ? doc.RevisionId : request.RevisionId
            };
        }
        catch
        {
            return request;
        }
    }

    private (long? RuntimeMs, string FileIdentity) ResolveCandidateFile(
        SynchronizationIdentityRequest request, SynchronizationKey key)
    {
        try
        {
            var doc = FindDocument(request.FilterId);
            if (doc is null)
            {
                return (null, string.Empty);
            }

            var candidates = ResolveMediaCandidates(doc);
            var candidate = candidates.FirstOrDefault(c =>
                    c.ItemId == key.MediaItemId
                    && string.Equals(c.MediaSourceId, key.MediaSourceId, StringComparison.Ordinal)
                    && string.Equals(c.EpisodeKey, key.EpisodeKey, StringComparison.Ordinal))
                ?? candidates.FirstOrDefault(c => c.ItemId == key.MediaItemId);
            if (candidate is null)
            {
                return (null, string.Empty);
            }

            return (candidate.RuntimeMs, FileIdentity.Compute(candidate.Path));
        }
        catch
        {
            return (null, string.Empty);
        }
    }

    private static List<object> BuildPreviewSample(
        FilterDocument doc,
        double scale,
        long offset,
        int max,
        System.Collections.Generic.IReadOnlyList<EntryAdjustment>? adjustments = null)
    {
        var entries = doc.Entries ?? new List<FilterEntry>();
        var runtime = doc.Edition?.RuntimeMs ?? 0;
        var middle = entries.Count / 2.0;
        var rows = new List<(int Index, long OrigStart, long OrigEnd, long AdjStart, long AdjEnd, string Category, string? Subcategory, long Delta, double Distance)>();

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is null)
            {
                continue;
            }

            var newStart = (long)Math.Round(entry.StartMs * scale + offset, MidpointRounding.AwayFromZero);
            var newEnd = (long)Math.Round(entry.EndMs * scale + offset, MidpointRounding.AwayFromZero);

            if (adjustments is { Count: > 0 })
            {
                foreach (var adjustment in adjustments)
                {
                    if (adjustment is not null
                        && adjustment.EntryIndex == i
                        && adjustment.OriginalStartMs == entry.StartMs)
                    {
                        newStart = adjustment.StartMs;
                        newEnd = adjustment.EndMs;
                        break;
                    }
                }
            }
            if (newEnd <= 0)
            {
                continue;
            }

            if (newStart < 0)
            {
                newStart = 0;
            }

            if (runtime > 0 && newStart >= runtime)
            {
                continue;
            }

            if (runtime > 0 && newEnd > runtime)
            {
                newEnd = runtime;
            }

            if (newEnd <= newStart)
            {
                continue;
            }

            rows.Add((
                i,
                entry.StartMs,
                entry.EndMs,
                newStart,
                newEnd,
                entry.Category,
                entry.Subcategory,
                Math.Abs(newStart - entry.StartMs),
                Math.Abs(i - middle)));
        }

        return rows
            .OrderByDescending(r => r.Delta)
            .ThenBy(r => r.Distance)
            .Take(max)
            .OrderBy(r => r.Index)
            .Select(r => (object)new
            {
                index = r.Index,
                originalStartMs = r.OrigStart,
                adjustedStartMs = r.AdjStart,
                originalEndMs = r.OrigEnd,
                adjustedEndMs = r.AdjEnd,
                category = r.Category,
                subcategory = r.Subcategory
            })
            .ToList();
    }

    internal string BuildPanelHtml(string? filterId, string? itemId, string? mediaSourceId, string? episodeKey)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return "<div class='af-sync-card'><h3>Automatic Synchronization</h3>"
                + "<p class='muted af-sync-empty'>Select a filter's Timing action to view or adjust synchronization.</p></div>";
        }

        var encodedFilterId = WebUtility.HtmlEncode(filterId);
        var doc = FindDocument(filterId);
        if (doc is null)
        {
            return $"<div class='af-sync-card' data-filter-id='{encodedFilterId}'>"
                + "<h3>Automatic Synchronization</h3>"
                + $"<p class='muted af-sync-empty'>No loaded filter matches \"{encodedFilterId}\" — nothing to synchronize.</p></div>";
        }

        var settings = CurrentSettings();
        var service = Service;

        var results = (service?.ListResults() ?? Array.Empty<SynchronizationResult>())
            .Where(r => string.Equals(r.FilterId, filterId, StringComparison.Ordinal))
            .Where(r => ScopeMatches(r.MediaItemId, r.MediaSourceId, r.EpisodeKey, itemId, mediaSourceId, episodeKey))
            .ToList();
        var manualRecords = (service?.ListManual() ?? Array.Empty<ManualTimingAdjustment>())
            .Where(m => string.Equals(m.FilterId, filterId, StringComparison.Ordinal))
            .Where(m => ScopeMatches(m.MediaItemId, m.MediaSourceId, m.EpisodeKey, itemId, mediaSourceId, episodeKey))
            .ToList();

        var result = results.FirstOrDefault();
        var manual = manualRecords.FirstOrDefault();
        var candidates = ResolveMediaCandidates(doc);

        // Effective target identity: explicit scope → manual record → first media candidate.
        var targetItemId = !string.IsNullOrWhiteSpace(itemId)
            ? itemId!
            : manual?.MediaItemId ?? (candidates.Count > 0 ? candidates[0].ItemId.ToString("D") : string.Empty);
        var targetMediaSourceId = !string.IsNullOrWhiteSpace(itemId)
            ? mediaSourceId ?? string.Empty
            : manual is not null
                ? manual.MediaSourceId ?? string.Empty
                : candidates.Count > 0 ? candidates[0].MediaSourceId : string.Empty;
        var targetEpisodeKey = !string.IsNullOrWhiteSpace(itemId)
            ? episodeKey ?? string.Empty
            : manual is not null
                ? manual.EpisodeKey ?? string.Empty
                : candidates.Count > 0 ? candidates[0].EpisodeKey : string.Empty;

        var effectiveOffset = manual?.OffsetMs ?? result?.OffsetMs ?? 0;
        var effectiveScale = result?.ScaleFactor ?? 1.0;
        var disabled = manual?.Disabled ?? false;
        var statusLabel = manual is not null
            ? SynchronizationStatusFormatter.FriendlyStatus(
                SynchronizationState.ManualOverride,
                result?.Confidence ?? 0,
                settings.MinConfidence,
                result?.RequiresReview ?? false,
                settings.ReportOnly || !settings.AutoApplyHighConfidence,
                settings.Enabled,
                disabled)
            : SynchronizationStatusFormatter.FriendlyStatus(result, settings);

        var html = new StringBuilder();
        var applyMode = result is not null && manual is null ? "approve" : "manual";
        html.Append("<div class='af-sync-card'")
            .Append($" data-filter-id='{encodedFilterId}'")
            .Append($" data-item-id='{WebUtility.HtmlEncode(targetItemId)}'")
            .Append($" data-media-source-id='{WebUtility.HtmlEncode(targetMediaSourceId)}'")
            .Append($" data-episode-key='{WebUtility.HtmlEncode(targetEpisodeKey)}'")
            .Append($" data-revision-id='{WebUtility.HtmlEncode(doc.RevisionId ?? string.Empty)}'")
            .Append($" data-offset-ms='{effectiveOffset.ToString(CultureInfo.InvariantCulture)}'")
            .Append($" data-apply-mode='{applyMode}'")
            .Append($" data-approved='{(result?.ApprovedForEnforcement == true ? "true" : "false")}'")
            .Append($" data-disabled='{(disabled ? "true" : "false")}'>");

        html.Append("<h3>Automatic Synchronization</h3>");

        var editionWarning = SynchronizationStatusFormatter.EditionWarning(result);
        if (!string.IsNullOrWhiteSpace(editionWarning))
        {
            html.Append("<p class='af-sync-warning' role='alert'>")
                .Append(WebUtility.HtmlEncode(editionWarning))
                .Append("</p>");
        }

        // Media selector (local-only candidates; paths never leave the server).
        if (candidates.Count > 0)
        {
            html.Append("<div class='af-sync-row'><label class='flabel' for='afSyncMedia'>Local media</label>")
                .Append("<select id='afSyncMedia' class='af-sync-media'>");
            foreach (var candidate in candidates)
            {
                var candidateId = candidate.ItemId.ToString("D");
                var value = $"{candidateId}|{candidate.MediaSourceId}|{candidate.EpisodeKey}";
                var selected = candidateId == targetItemId
                    && string.Equals(candidate.MediaSourceId, targetMediaSourceId, StringComparison.Ordinal)
                    && string.Equals(candidate.EpisodeKey, targetEpisodeKey, StringComparison.Ordinal);
                var label = string.IsNullOrWhiteSpace(candidate.EpisodeKey)
                    ? $"{candidate.Name} — {candidate.Path}"
                    : $"{candidate.EpisodeKey} — {candidate.Name} — {candidate.Path}";
                if (candidate.RuntimeMs is long runtimeMs)
                {
                    label += $" ({runtimeMs.ToString(CultureInfo.InvariantCulture)} ms)";
                }

                html.Append($"<option value='{WebUtility.HtmlEncode(value)}'{(selected ? " selected" : string.Empty)}>")
                    .Append(WebUtility.HtmlEncode(label))
                    .Append("</option>");
            }

            html.Append("</select></div>");
        }
        else
        {
            html.Append("<div class='af-sync-row'><span class='flabel'>Local media</span>")
                .Append("<span class='muted af-sync-no-media'>No matching local media found")
                .Append(string.IsNullOrWhiteSpace(targetItemId)
                    ? string.Empty
                    : $" — target item {WebUtility.HtmlEncode(targetItemId)}")
                .Append(".</span></div>");
        }

        if (result is null)
        {
            html.Append("<p class='muted af-sync-not-analyzed'>Not analyzed yet</p>");
        }

        html.Append("<dl class='af-sync-summary'>")
            .Append("<dt>Status</dt><dd class='af-sync-status'>").Append(WebUtility.HtmlEncode(statusLabel)).Append("</dd>")
            .Append("<dt>Method</dt><dd class='af-sync-method'>")
            .Append(WebUtility.HtmlEncode(manual is not null ? SynchronizationMethod.Manual.ToString() : (result?.Method.ToString() ?? SynchronizationMethod.None.ToString())))
            .Append("</dd>")
            .Append("<dt>Timing adjustment</dt><dd class='af-sync-timing'>")
            .Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.TimingAdjustment(effectiveOffset)))
            .Append("</dd>")
            .Append("<dt>Speed adjustment</dt><dd class='af-sync-speed'>")
            .Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.SpeedAdjustment(effectiveScale)))
            .Append("</dd>")
            .Append("<dt>Matched anchors</dt><dd class='af-sync-anchors'>")
            .Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.MatchedAnchors(result?.MatchedAnchors ?? 0, result?.TotalAnchors ?? 0)))
            .Append("</dd>")
            .Append("<dt>Median error</dt><dd class='af-sync-median'>")
            .Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.Milliseconds(result?.MedianResidualMs ?? 0)))
            .Append("</dd>")
            .Append("<dt>Temporal coverage</dt><dd class='af-sync-coverage'>")
            .Append((result?.TemporalCoverage ?? 0).ToString("0.####", CultureInfo.InvariantCulture))
            .Append("</dd>")
            .Append("<dt>Review reason</dt><dd class='af-sync-review-reason'>")
            .Append(WebUtility.HtmlEncode(result?.ReviewReason ?? "none"))
            .Append("</dd>")
            .Append("<dt>Edition differences</dt><dd class='af-sync-edition'>")
            .Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.EditionDifferences(result)))
            .Append("</dd>")
            .Append("</dl>");

        if (manual is not null)
        {
            html.Append("<p class='muted af-sync-manual-info'>Manual offset: ")
                .Append(effectiveOffset.ToString(CultureInfo.InvariantCulture))
                .Append(" ms")
                .Append(disabled ? " (synchronization disabled for this record)" : string.Empty)
                .Append("</p>");
        }

        // Visible action buttons (never a <form>: the settings shell already
        // wraps everything in <form id="AfCfgForm"> and nested forms are
        // dropped). Wave 9: only the frequently-used actions stay at the top;
        // the manual offset controls live behind the Advanced disclosure.
        html.Append("<div class='af-sync-actions'>");
        var analyzeLabel = result is not null ? "Reanalyze" : "Analyze timing";
        var analyzeAction = result is not null ? "reanalyze" : "analyze";
        html.Append($"<button type='button' class='btn btn-s af-sync-analyze' data-af-sync-action='{analyzeAction}'>")
            .Append(analyzeLabel).Append("</button>");
        html.Append("<button type='button' class='btn btn-s af-sync-fix' data-af-sync-action='fix'>Fix timing</button>");
        html.Append("<button type='button' class='btn btn-s' data-af-sync-action='preview'>Preview correction</button>");
        html.Append("</div>");

        html.Append("<span id='afSyncNote' class='muted af-sync-note' role='status'></span>");
        html.Append("<div id='afSyncPreview' class='af-sync-preview'></div>");

        // Wave 9: manual offset controls (input, ± buttons, Apply, Reset
        // correction, Disable/Enable synchronization, Apply correction) are
        // rarely used and now sit inside a collapsed Advanced disclosure.
        html.Append("<details class='af-sync-advanced'><summary>Advanced</summary>");
        html.Append("<div class='af-sync-adjust'>")
            .Append("<label class='flabel' for='afSyncOffset'>Manual offset (ms)</label>")
            .Append($"<input type='number' id='afSyncOffset' class='af-sync-offset' step='1' value='{effectiveOffset.ToString(CultureInfo.InvariantCulture)}'/>");
        foreach (var (label, delta) in new[]
                 {
                     ("-1 s", -1000L), ("-500 ms", -500L), ("-100 ms", -100L),
                     ("+100 ms", 100L), ("+500 ms", 500L), ("+1 s", 1000L)
                 })
        {
            html.Append($"<button type='button' class='btn btn-s af-sync-delta' data-af-sync-action='adjust' data-delta-ms='{delta.ToString(CultureInfo.InvariantCulture)}'>")
                .Append(label).Append("</button>");
        }

        html.Append("<button type='button' class='btn btn-p' data-af-sync-action='apply-manual'>Apply</button>");
        html.Append("</div>");

        html.Append("<div class='af-sync-actions'>");
        html.Append($"<button type='button' class='btn btn-s' data-af-sync-action='apply' data-apply-mode='{applyMode}'>Apply correction</button>");
        html.Append("<button type='button' class='btn btn-s' data-af-sync-action='reset'>Reset correction</button>");
        var disableLabel = disabled ? "Enable synchronization" : "Disable synchronization";
        html.Append("<button type='button' class='btn btn-s' data-af-sync-action='toggle-disable'>")
            .Append(disableLabel).Append("</button>");
        html.Append("</div>");
        html.Append("</details>");

        // Diagnostics (expandable).
        html.Append("<details class='af-sync-diagnostics'><summary>Diagnostic details</summary><dl class='af-sync-summary'>")
            .Append("<dt>Matched anchors</dt><dd>").Append((result?.MatchedAnchors ?? 0).ToString(CultureInfo.InvariantCulture)).Append(" / ").Append((result?.TotalAnchors ?? 0).ToString(CultureInfo.InvariantCulture)).Append("</dd>")
            .Append("<dt>Median residual</dt><dd>").Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.Milliseconds(result?.MedianResidualMs ?? 0))).Append("</dd>")
            .Append("<dt>P95 residual</dt><dd>").Append(WebUtility.HtmlEncode(SynchronizationStatusFormatter.Milliseconds(result?.P95ResidualMs ?? 0))).Append("</dd>")
            .Append("<dt>Temporal coverage</dt><dd>").Append((result?.TemporalCoverage ?? 0).ToString("0.####", CultureInfo.InvariantCulture)).Append("</dd>")
            .Append("<dt>Algorithm version</dt><dd>").Append((result?.AlgorithmVersion ?? settings.AlgorithmVersion).ToString(CultureInfo.InvariantCulture)).Append("</dd>")
            .Append("<dt>Analyzed at (UTC)</dt><dd>").Append(WebUtility.HtmlEncode(result is null ? "n/a" : result.AnalyzedAtUtc.ToString("O", CultureInfo.InvariantCulture))).Append("</dd>")
            .Append("<dt>Approved for enforcement</dt><dd>").Append(result?.ApprovedForEnforcement == true ? "yes" : "no").Append("</dd>")
            .Append("<dt>Review reason</dt><dd>").Append(WebUtility.HtmlEncode(result?.ReviewReason ?? "none")).Append("</dd>");
        if (!string.IsNullOrWhiteSpace(result?.DiagnosticsJson))
        {
            html.Append("<dt>Diagnostics JSON</dt><dd class='mono af-sync-diagnostics-json'>")
                .Append(WebUtility.HtmlEncode(result.DiagnosticsJson))
                .Append("</dd>");
        }

        html.Append("</dl></details>");
        // Wave 9: the background analysis queue status + controls moved out of
        // the per-filter panel into the static Filter synchronization block of
        // the Timing settings section (settings-section JS owns them).
        html.Append("</div>");
        return html.ToString();
    }

    private static bool ScopeMatches(
        string? recordItemId,
        string? recordMediaSourceId,
        string? recordEpisodeKey,
        string? itemId,
        string? mediaSourceId,
        string? episodeKey)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return true;
        }

        return string.Equals(recordItemId, itemId, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(mediaSourceId)
                || string.Equals(recordMediaSourceId, mediaSourceId, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(episodeKey)
                || string.Equals(recordEpisodeKey, episodeKey, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<SynchronizationIdentityRequest> ReadIdentityAsync()
    {
        if (HttpContext is null)
        {
            return new SynchronizationIdentityRequest(null, null, null, null, null, null, null);
        }

        try
        {
            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync();
                long? offset = null;
                var rawOffset = form["offsetMs"].ToString();
                if (!string.IsNullOrWhiteSpace(rawOffset)
                    && long.TryParse(rawOffset, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOffset))
                {
                    offset = parsedOffset;
                }

                bool? disabled = null;
                var rawDisabled = form["disabled"].ToString();
                if (!string.IsNullOrWhiteSpace(rawDisabled))
                {
                    if (bool.TryParse(rawDisabled, out var parsedBool))
                    {
                        disabled = parsedBool;
                    }
                    else if (rawDisabled is "1" or "on")
                    {
                        disabled = true;
                    }
                    else if (rawDisabled is "0" or "off")
                    {
                        disabled = false;
                    }
                }

                return new SynchronizationIdentityRequest(
                    NullIfBlank(form["filterId"].ToString()),
                    NullIfBlank(form["itemId"].ToString()),
                    NullIfBlank(form["mediaSourceId"].ToString()),
                    NullIfBlank(form["episodeKey"].ToString()),
                    NullIfBlank(form["revisionId"].ToString()),
                    offset,
                    disabled);
            }

            var request = await Request.ReadFromJsonAsync<SynchronizationIdentityRequest>();
            return request ?? new SynchronizationIdentityRequest(null, null, null, null, null, null, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException
                                       or System.IO.IOException)
        {
            return new SynchronizationIdentityRequest(null, null, null, null, null, null, null);
        }
    }

    private async Task<SynchronizationSettingsPatch?> ReadSettingsPatchAsync()
    {
        if (HttpContext is null)
        {
            return null;
        }

        try
        {
            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync();
                var patch = new SynchronizationSettingsPatch();
                bool? Bool(string key)
                {
                    var raw = form[key].ToString();
                    if (string.IsNullOrWhiteSpace(raw)) return null;
                    if (bool.TryParse(raw, out var parsed)) return parsed;
                    if (raw is "1" or "on") return true;
                    if (raw is "0" or "off") return false;
                    return null;
                }

                long? Long(string key)
                {
                    var raw = form[key].ToString();
                    return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : null;
                }

                int? Int(string key)
                {
                    var raw = form[key].ToString();
                    return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : null;
                }

                double? Double(string key)
                {
                    var raw = form[key].ToString();
                    return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : null;
                }

                patch.Mode = NullIfBlank(form["mode"].ToString());
                patch.Enabled = Bool("enabled");
                patch.ReportOnly = Bool("reportOnly");
                patch.AutoAnalyzeOnDownload = Bool("autoAnalyzeOnDownload");
                patch.AutoAnalyzeOnMatch = Bool("autoAnalyzeOnMatch");
                patch.AutoAcceptBinding = Bool("autoAcceptBinding");
                patch.AutoApplyHighConfidence = Bool("autoApplyHighConfidence");
                patch.EnableDriftCorrection = Bool("enableDriftCorrection");
                patch.EnableAudioAnalysis = Bool("enableAudioAnalysis");
                patch.MaxAutomaticOffsetMs = Long("maxAutomaticOffsetMs");
                patch.MaxAutomaticScaleDelta = Double("maxAutomaticScaleDelta");
                patch.MinConfidence = Double("minConfidence");
                patch.BackgroundAnalysisConcurrency = Int("backgroundAnalysisConcurrency");
                patch.ManualOffsetLimitMs = Long("manualOffsetLimitMs");
                patch.ExcessiveClippingEntryRatio = Double("excessiveClippingEntryRatio");
                patch.AlgorithmVersion = Int("algorithmVersion");
                patch.SettingsVersion = Int("settingsVersion");
                patch.MinMatchedAnchors = Int("minMatchedAnchors");
                patch.MinTemporalCoverage = Double("minTemporalCoverage");
                patch.MinInlierRatio = Double("minInlierRatio");
                patch.MinHoldoutCoverage = Double("minHoldoutCoverage");
                patch.MaxMedianResidualMs = Long("maxMedianResidualMs");
                patch.MaxP95ResidualMs = Long("maxP95ResidualMs");
                patch.AlreadyAlignedToleranceMs = Long("alreadyAlignedToleranceMs");
                patch.MinInlierToleranceMs = Long("minInlierToleranceMs");
                patch.MaxInlierToleranceMs = Long("maxInlierToleranceMs");
                patch.EnableTimingOnlyMatching = Bool("enableTimingOnlyMatching");
                patch.EnableSubtitlecatFallbackForSync = Bool("enableSubtitlecatFallbackForSync");
                patch.DriftMinAnchorsPerThird = Int("driftMinAnchorsPerThird");
                patch.EditionChangeMinJumpMs = Long("editionChangeMinJumpMs");
                patch.EditionChangeMinAnchorsPerSegment = Int("editionChangeMinAnchorsPerSegment");
                patch.EditionChangeMinSegments = Int("editionChangeMinSegments");
                patch.DriftSnapTolerance = Double("driftSnapTolerance");
                patch.TimingOnlyMaxConfidence = Double("timingOnlyMaxConfidence");
                patch.FingerprintMinMatchedAnchors = Int("fingerprintMinMatchedAnchors");
                patch.TermAnchorSearchRangeMs = Long("termAnchorSearchRangeMs");
                patch.EnableCoarseEntrySnap = Bool("enableCoarseEntrySnap");
                patch.CoarseSnapWindowMs = Long("coarseSnapWindowMs");
                patch.CoarseSnapPadMs = Long("coarseSnapPadMs");
                var rawFfmpegPath = form["ffmpegPath"].ToString();
                patch.FfmpegPath = string.IsNullOrEmpty(rawFfmpegPath) ? null : rawFfmpegPath;
                patch.AudioMinConfidence = Double("audioMinConfidence");
                patch.AudioWindowCount = Int("audioWindowCount");
                patch.AudioWindowSeconds = Int("audioWindowSeconds");
                patch.AudioValidationToleranceMs = Long("audioValidationToleranceMs");
                return patch;
            }

            return await Request.ReadFromJsonAsync<SynchronizationSettingsPatch>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException
                                       or System.IO.IOException)
        {
            return null;
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
