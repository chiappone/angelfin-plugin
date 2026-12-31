using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Wave 2 synchronization analyzer — pure, deterministic orchestration of
/// anchor extraction → cue matching → robust offset estimation → confidence
/// scoring. Never throws except for caller cancellation; never writes to the
/// store (the service persists <see cref="SynchronizationAnalysisOutcome.Result"/>);
/// never mutates the filter document.
/// </summary>
public sealed class SynchronizationAnalyzer
{
    private const long MatchToleranceMs = 400;
    private const int AlgorithmVersion = 1;

    private readonly Func<DateTimeOffset> _clock;

    public SynchronizationAnalyzer(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public SynchronizationAnalysisOutcome Analyze(
        SynchronizationAnalysisRequest request,
        SynchronizationSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        settings ??= new SynchronizationSettings().Clamp();

        if (request is null || request.Key is null || request.Timeline is null)
        {
            return new SynchronizationAnalysisOutcome(
                BuildFailed(request?.Key, settings, "invalid analysis request"),
                "invalid analysis request");
        }

        try
        {
            if (request.LocalCues is not { Count: > 0 })
            {
                return Insufficient(request, settings, "no local subtitle cues", totalAnchors: 0, method: SynchronizationMethod.SubtitleAnchors);
            }

            var anchors = AnchorExtractor.Extract(request.Timeline);
            if (anchors.Count == 0)
            {
                if (settings.EnableTimingOnlyMatching)
                {
                    var timingOnlyOnGenericTimeline = TimingOnlyMatcher.Match(
                        request.Timeline, request.LocalCues, request.RuntimeMs);
                    if (timingOnlyOnGenericTimeline is not null)
                    {
                        return TimingOnlyResult(request, settings, timingOnlyOnGenericTimeline, 0);
                    }
                }

                return Insufficient(request, settings, "no usable anchors extracted", totalAnchors: 0, method: SynchronizationMethod.SubtitleAnchors);
            }

            var matchSet = SubtitleAnchorMatcher.Match(anchors, request.LocalCues, MatchToleranceMs);
            if (matchSet.Matched.Count == 0)
            {
                if (settings.EnableTimingOnlyMatching)
                {
                    var timingOnly = TimingOnlyMatcher.Match(request.Timeline, request.LocalCues, request.RuntimeMs);
                    if (timingOnly is not null)
                    {
                        return TimingOnlyResult(request, settings, timingOnly, anchors.Count);
                    }
                }

                return Insufficient(
                    request,
                    settings,
                    "no anchors matched the local subtitle cues",
                    anchors.Count,
                    SynchronizationMethod.SubtitleAnchors);
            }

            var points = new List<(long OffsetMs, double Weight)>(matchSet.Matched.Count);
            foreach (var match in matchSet.Matched)
            {
                points.Add((match.OffsetMs, match.Weight));
            }

            var estimate = OffsetEstimator.Estimate(points, points, OffsetEstimationOptions.From(settings));
            if (!estimate.Sufficient)
            {
                return Insufficient(
                    request,
                    settings,
                    "offset estimation produced no consensus",
                    anchors.Count,
                    SynchronizationMethod.SubtitleAnchors);
            }

            // Inlier local times drive temporal coverage.
            var outlierSet = new HashSet<int>(estimate.Outliers);
            long minInlierLocal = long.MaxValue;
            long maxInlierLocal = long.MinValue;
            long maxLocalAny = 0;
            var anyLowerConfidence = false;
            for (var i = 0; i < matchSet.Matched.Count; i++)
            {
                var local = matchSet.Matched[i].LocalMs;
                if (local > maxLocalAny)
                {
                    maxLocalAny = local;
                }

                if (matchSet.Matched[i].Anchor.LowerConfidence)
                {
                    anyLowerConfidence = true;
                }

                if (outlierSet.Contains(i))
                {
                    continue;
                }

                if (local < minInlierLocal)
                {
                    minInlierLocal = local;
                }

                if (local > maxInlierLocal)
                {
                    maxInlierLocal = local;
                }
            }

            var runtimeUnknown = request.RuntimeMs is not > 0;
            double temporalCoverage = 0;
            if (minInlierLocal <= maxInlierLocal)
            {
                var span = maxInlierLocal - minInlierLocal;
                var denominator = runtimeUnknown
                    ? Math.Max(maxLocalAny, 1)
                    : request.RuntimeMs!.Value;
                temporalCoverage = Math.Clamp(span / (double)denominator, 0.0, 1.0);
            }

            var metrics = new ConfidenceMetrics
            {
                MatchedAnchors = matchSet.Matched.Count,
                TotalAnchors = anchors.Count,
                AmbiguousDropped = matchSet.AmbiguousDropped,
                DuplicateCueDropped = matchSet.DuplicateCueDropped,
                TemporalCoverage = Math.Round(temporalCoverage, 4),
                RuntimeUnknown = runtimeUnknown,
                InlierRatio = estimate.InlierRatio,
                MedianResidualMs = estimate.MedianResidualMs,
                P95ResidualMs = estimate.P95ResidualMs,
                HoldoutCoverage = estimate.HoldoutInsufficient ? null : estimate.HoldoutCoverage,
                HoldoutInsufficient = estimate.HoldoutInsufficient,
                HoldoutAnchorCount = estimate.HoldoutCount,
                AnyLowerConfidenceAnchor = anyLowerConfidence,
                OffsetMs = estimate.OffsetMs,
                NoLocalCues = false
            };

            var confidence = ConfidenceModel.Evaluate(ConfidenceGates.From(settings), metrics, settings);

            var hasWordlistAnchor = false;
            foreach (var match in matchSet.Matched)
            {
                if (!match.Anchor.LowerConfidence)
                {
                    hasWordlistAnchor = true;
                    break;
                }
            }

            // Wave 3: drift model selection + edition-change detection run on
            // the ordered matched anchor pairs (reference order).
            var orderedAnchors = new List<DriftAnchor>(matchSet.Matched.Count);
            foreach (var match in matchSet.Matched)
            {
                orderedAnchors.Add(new DriftAnchor(
                    match.Anchor.ReferenceAnchorMs, match.LocalMs, match.Weight));
            }

            var drift = DriftEstimator.Evaluate(
                orderedAnchors, request.RuntimeMs, settings, request.Timeline.Edition?.FrameRate);
            var edition = EditionChangeDetector.Detect(orderedAnchors, request.RuntimeMs, settings);

            if (PiecewiseQualifies(drift, edition, orderedAnchors, settings))
            {
                return EditionResult(
                    request, settings, confidence, drift, edition, estimate,
                    matchSet.Matched.Count, anchors.Count, temporalCoverage);
            }

            if (drift.LinearWins)
            {
                return LinearResult(
                    request,
                    settings,
                    drift,
                    edition,
                    matchSet.Matched.Count,
                    anchors.Count,
                    matchSet.AmbiguousDropped,
                    matchSet.DuplicateCueDropped,
                    runtimeUnknown,
                    anyLowerConfidence,
                    hasWordlistAnchor);
            }

            var reviewReasons = new List<string>();
            if (confidence.Status == SynchronizationState.LowConfidence)
            {
                reviewReasons.Add("low confidence");
            }

            if (confidence.FailedGates.Count > 0)
            {
                reviewReasons.Add("failed gates: " + string.Join(", ", confidence.FailedGates));
            }

            if (!confidence.FailedGates.Contains("minHoldoutCoverage") && estimate.HoldoutInsufficient)
            {
                reviewReasons.Add("holdout set too small for validation");
            }

            if (!hasWordlistAnchor)
            {
                reviewReasons.Add("only lower-confidence (non-wordlist) anchors");
            }

            var requiresReview = confidence.Status is SynchronizationState.LowConfidence
                or SynchronizationState.PossibleDifferentEdition
                or SynchronizationState.InsufficientEvidence
                || confidence.FailedGates.Contains("minHoldoutCoverage")
                || !hasWordlistAnchor;

            var result = new SynchronizationResult
            {
                MediaItemId = request.Key.MediaItemId.ToString("D"),
                MediaSourceId = request.Key.MediaSourceId ?? string.Empty,
                EpisodeKey = request.Key.EpisodeKey ?? string.Empty,
                FilterId = request.Key.FilterId ?? string.Empty,
                RevisionId = request.Key.RevisionId,
                FileIdentity = request.FileIdentity ?? string.Empty,
                LocalRuntimeMs = request.RuntimeMs,
                AudioTrackKey = request.AudioTrackKey ?? string.Empty,
                SubtitleKey = request.SubtitleKey ?? string.Empty,
                Status = confidence.Status,
                Method = SynchronizationMethod.SubtitleAnchors,
                OffsetMs = estimate.OffsetMs,
                ScaleFactor = 1.0,
                Confidence = confidence.Confidence,
                MatchedAnchors = matchSet.Matched.Count,
                TotalAnchors = anchors.Count,
                MedianResidualMs = estimate.MedianResidualMs,
                P95ResidualMs = estimate.P95ResidualMs,
                TemporalCoverage = Math.Round(temporalCoverage, 4),
                RequiresReview = requiresReview,
                AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
                SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
                AnalyzedAtUtc = _clock(),
                ReviewReason = reviewReasons.Count > 0 ? string.Join("; ", reviewReasons) : null,
                DiagnosticsJson = BuildDiagnostics(
                    confidence.DiagnosticsJson, confidence.Status.ToString(), drift, edition, includeEdition: false)
            };

            return new SynchronizationAnalysisOutcome(result, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var error = "analysis failed: " + ex.GetType().Name;
            return new SynchronizationAnalysisOutcome(
                BuildFailed(request.Key, settings, error),
                error);
        }
    }

    private static bool PiecewiseQualifies(
        DriftStudyResult drift,
        EditionChangeResult edition,
        IReadOnlyList<DriftAnchor> anchors,
        SynchronizationSettings settings)
    {
        if (!edition.DiscontinuityFound || edition.SegmentCount < 2
            || !edition.PiecewiseHoldoutValid
            || edition.PiecewiseHoldoutMedianResidualMs is not long piecewise)
        {
            return false;
        }

        if (!drift.Constant.Valid)
        {
            return false;
        }

        if (!MateriallyBetter(piecewise, drift.Constant.HoldoutMedianResidualMs))
        {
            return false;
        }

        if (drift.Linear.Valid && drift.Linear.HoldoutMedianResidualMs != long.MaxValue
            && !MateriallyBetter(piecewise, drift.Linear.HoldoutMedianResidualMs))
        {
            return false;
        }

        // A single global model's residual must exceed the median gate on at
        // least one accepted segment — the jump is left unexplained.
        var useLinearGlobal = drift.Linear.Valid
            && drift.Linear.HoldoutMedianResidualMs < drift.Constant.HoldoutMedianResidualMs;
        var globalScale = useLinearGlobal ? drift.Linear.Scale : 1.0;
        var globalOffset = useLinearGlobal ? drift.Linear.OffsetMs : drift.Constant.OffsetMs;

        foreach (var segment in edition.Segments)
        {
            var residuals = new List<long>();
            for (var i = segment.StartIndex; i < segment.EndIndex && i < anchors.Count; i++)
            {
                var anchor = anchors[i];
                var predicted = (long)Math.Round(
                    anchor.ReferenceAnchorMs * globalScale + globalOffset,
                    MidpointRounding.AwayFromZero);
                residuals.Add(Math.Abs(anchor.LocalMs - predicted));
            }

            if (Median(residuals) > settings.MaxMedianResidualMs)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MateriallyBetter(long candidate, long baseline)
    {
        if (baseline == long.MaxValue)
        {
            return true;
        }

        return candidate <= 0.7 * baseline && baseline - candidate >= 40;
    }

    private static long Median(IReadOnlyList<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = new List<long>(values);
        sorted.Sort();
        var middle = sorted.Count / 2;
        if (sorted.Count % 2 == 1)
        {
            return sorted[middle];
        }

        return (long)Math.Round(
            (sorted[middle - 1] + (double)sorted[middle]) / 2.0,
            MidpointRounding.AwayFromZero);
    }

    private SynchronizationAnalysisOutcome EditionResult(
        SynchronizationAnalysisRequest request,
        SynchronizationSettings settings,
        ConfidenceResult confidence,
        DriftStudyResult drift,
        EditionChangeResult edition,
        EstimateResult estimate,
        int matchedAnchors,
        int totalAnchors,
        double temporalCoverage)
    {
        var referenceMs = edition.ReferenceMs ?? 0;
        var deltaMs = edition.DeltaMs ?? 0;
        var localMs = edition.LocalMs ?? referenceMs + deltaMs;
        var deltaSeconds = (Math.Abs(deltaMs) / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        var reviewReason = string.Create(
            CultureInfo.InvariantCulture,
            $"abrupt timing change near {SynchronizationStatusFormatter.FormatClock(referenceMs)} (Δ {deltaSeconds} s) — possible different edition");
        if (edition.NearEnd)
        {
            reviewReason += "; timing change in the final 12% of the runtime";
        }

        var result = new SynchronizationResult
        {
            MediaItemId = request.Key.MediaItemId.ToString("D"),
            MediaSourceId = request.Key.MediaSourceId ?? string.Empty,
            EpisodeKey = request.Key.EpisodeKey ?? string.Empty,
            FilterId = request.Key.FilterId ?? string.Empty,
            RevisionId = request.Key.RevisionId,
            FileIdentity = request.FileIdentity ?? string.Empty,
            LocalRuntimeMs = request.RuntimeMs,
            AudioTrackKey = request.AudioTrackKey ?? string.Empty,
            SubtitleKey = request.SubtitleKey ?? string.Empty,
            Status = SynchronizationState.PossibleDifferentEdition,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = estimate.OffsetMs,
            ScaleFactor = 1.0,
            Confidence = confidence.Confidence,
            MatchedAnchors = matchedAnchors,
            TotalAnchors = totalAnchors,
            MedianResidualMs = estimate.MedianResidualMs,
            P95ResidualMs = estimate.P95ResidualMs,
            TemporalCoverage = Math.Round(temporalCoverage, 4),
            RequiresReview = true,
            AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
            AnalyzedAtUtc = _clock(),
            ReviewReason = reviewReason,
            DiagnosticsJson = BuildDiagnostics(
                confidence.DiagnosticsJson,
                SynchronizationState.PossibleDifferentEdition.ToString(),
                drift,
                edition,
                includeEdition: true),
            DiscontinuityReferenceMs = referenceMs,
            DiscontinuityLocalMs = localMs,
            DiscontinuityDeltaMs = deltaMs,
            DiscontinuitySegmentCount = edition.SegmentCount
        };

        return new SynchronizationAnalysisOutcome(result, null);
    }

    private SynchronizationAnalysisOutcome LinearResult(
        SynchronizationAnalysisRequest request,
        SynchronizationSettings settings,
        DriftStudyResult drift,
        EditionChangeResult edition,
        int matchedAnchors,
        int totalAnchors,
        int ambiguousDropped,
        int duplicateCueDropped,
        bool runtimeUnknown,
        bool anyLowerConfidence,
        bool hasWordlistAnchor)
    {
        var linear = drift.Linear;
        var metrics = new ConfidenceMetrics
        {
            MatchedAnchors = matchedAnchors,
            TotalAnchors = totalAnchors,
            AmbiguousDropped = ambiguousDropped,
            DuplicateCueDropped = duplicateCueDropped,
            TemporalCoverage = linear.TemporalCoverage,
            RuntimeUnknown = runtimeUnknown,
            InlierRatio = linear.InlierRatio,
            MedianResidualMs = linear.MedianResidualMs,
            P95ResidualMs = linear.P95ResidualMs,
            HoldoutCoverage = linear.HoldoutInsufficient ? null : linear.HoldoutCoverage,
            HoldoutInsufficient = linear.HoldoutInsufficient,
            HoldoutAnchorCount = linear.HoldoutCount,
            AnyLowerConfidenceAnchor = anyLowerConfidence,
            OffsetMs = linear.OffsetMs,
            NoLocalCues = false
        };

        var confidence = ConfidenceModel.Evaluate(ConfidenceGates.From(settings), metrics, settings);
        var hardGatePass = confidence.FailedGates.Count == 0
            && confidence.Status != SynchronizationState.InsufficientEvidence;
        var status = hardGatePass
            ? SynchronizationState.LinearDrift
            : confidence.Status == SynchronizationState.InsufficientEvidence
                ? SynchronizationState.InsufficientEvidence
                : SynchronizationState.LowConfidence;

        var reviewReasons = new List<string>();
        if (status == SynchronizationState.LowConfidence)
        {
            reviewReasons.Add("low confidence");
        }

        if (confidence.FailedGates.Count > 0)
        {
            reviewReasons.Add("failed gates: " + string.Join(", ", confidence.FailedGates));
        }

        if (!confidence.FailedGates.Contains("minHoldoutCoverage") && linear.HoldoutInsufficient)
        {
            reviewReasons.Add("holdout set too small for validation");
        }

        if (!hasWordlistAnchor)
        {
            reviewReasons.Add("only lower-confidence (non-wordlist) anchors");
        }

        var requiresReview = status is SynchronizationState.LowConfidence
                or SynchronizationState.InsufficientEvidence
            || confidence.FailedGates.Contains("minHoldoutCoverage")
            || !hasWordlistAnchor;

        var result = new SynchronizationResult
        {
            MediaItemId = request.Key.MediaItemId.ToString("D"),
            MediaSourceId = request.Key.MediaSourceId ?? string.Empty,
            EpisodeKey = request.Key.EpisodeKey ?? string.Empty,
            FilterId = request.Key.FilterId ?? string.Empty,
            RevisionId = request.Key.RevisionId,
            FileIdentity = request.FileIdentity ?? string.Empty,
            LocalRuntimeMs = request.RuntimeMs,
            AudioTrackKey = request.AudioTrackKey ?? string.Empty,
            SubtitleKey = request.SubtitleKey ?? string.Empty,
            Status = status,
            Method = SynchronizationMethod.SubtitleAnchors,
            OffsetMs = linear.OffsetMs,
            ScaleFactor = linear.Scale,
            Confidence = confidence.Confidence,
            MatchedAnchors = matchedAnchors,
            TotalAnchors = totalAnchors,
            MedianResidualMs = linear.MedianResidualMs,
            P95ResidualMs = linear.P95ResidualMs,
            TemporalCoverage = linear.TemporalCoverage,
            RequiresReview = requiresReview,
            AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
            AnalyzedAtUtc = _clock(),
            ReviewReason = reviewReasons.Count > 0 ? string.Join("; ", reviewReasons) : null,
            DiagnosticsJson = BuildDiagnostics(
                confidence.DiagnosticsJson, status.ToString(), drift, edition, includeEdition: false)
        };

        return new SynchronizationAnalysisOutcome(result, null);
    }

    private static string BuildDiagnostics(
        string? baseJson,
        string finalStatus,
        DriftStudyResult drift,
        EditionChangeResult edition,
        bool includeEdition)
    {
        try
        {
            JsonObject root;
            if (!string.IsNullOrWhiteSpace(baseJson))
            {
                root = JsonNode.Parse(baseJson) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            if (root["gates"] is JsonObject gates)
            {
                gates["status"] = finalStatus;
            }

            var driftNode = new JsonObject
            {
                ["linearSelected"] = drift.LinearWins,
                ["linearValid"] = drift.Linear.Valid,
                ["scaleFactor"] = Math.Round(drift.Linear.Scale, 9),
                ["offsetMs"] = drift.Linear.OffsetMs,
                ["constantOffsetMs"] = drift.Constant.OffsetMs,
                ["linearHoldoutMedianResidualMs"] = drift.Linear.HoldoutMedianResidualMs == long.MaxValue
                    ? -1L
                    : drift.Linear.HoldoutMedianResidualMs,
                ["constantHoldoutMedianResidualMs"] = drift.Constant.HoldoutMedianResidualMs,
                ["inlierRatio"] = drift.Linear.InlierRatio,
                ["medianResidualMs"] = drift.Linear.MedianResidualMs,
                ["p95ResidualMs"] = drift.Linear.P95ResidualMs,
                ["anchorsAllThirds"] = drift.AnchorsFirstThird > 0
                    && drift.AnchorsMiddleThird > 0
                    && drift.AnchorsLastThird > 0,
                ["anchorsPerThird"] = JsonSerializer.SerializeToNode(new[]
                {
                    drift.AnchorsFirstThird, drift.AnchorsMiddleThird, drift.AnchorsLastThird
                }),
                ["failedGates"] = JsonSerializer.SerializeToNode(drift.FailedGates)
            };
            if (!string.IsNullOrWhiteSpace(drift.Linear.SnappedRatioName))
            {
                driftNode["snappedRatio"] = drift.Linear.SnappedRatioName;
            }

            if (drift.FrameRateHint is double frameRate)
            {
                driftNode["frameRateHint"] = frameRate;
            }

            root["drift"] = driftNode;

            if (includeEdition && edition.DiscontinuityFound)
            {
                var offsets = new long[edition.Segments.Count];
                var counts = new int[edition.Segments.Count];
                for (var i = 0; i < edition.Segments.Count; i++)
                {
                    offsets[i] = edition.Segments[i].OffsetMs;
                    counts[i] = edition.Segments[i].AnchorCount;
                }

                root["editionChange"] = new JsonObject
                {
                    ["referenceMs"] = edition.ReferenceMs ?? 0,
                    ["localMs"] = edition.LocalMs ?? 0,
                    ["deltaMs"] = edition.DeltaMs ?? 0,
                    ["segmentOffsetsMs"] = JsonSerializer.SerializeToNode(offsets),
                    ["segmentAnchorCounts"] = JsonSerializer.SerializeToNode(counts)
                };
            }

            var json = root.ToJsonString();
            if (json.Length <= ConfidenceModel.MaxDiagnosticsLength)
            {
                return json;
            }

            var minimal = new JsonObject
            {
                ["components"] = root["components"]?.DeepClone(),
                ["gates"] = root["gates"]?.DeepClone(),
                ["drift"] = driftNode.DeepClone()
            };
            if (includeEdition && root["editionChange"] is JsonNode editionNode)
            {
                minimal["editionChange"] = editionNode.DeepClone();
            }

            json = minimal.ToJsonString();
            return json.Length <= ConfidenceModel.MaxDiagnosticsLength
                ? json
                : json.Substring(0, ConfidenceModel.MaxDiagnosticsLength);
        }
        catch
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"components\":{{\"confidence\":0.0}},\"gates\":{{\"status\":\"{finalStatus}\"}}}}");
        }
    }

    private SynchronizationAnalysisOutcome Insufficient(
        SynchronizationAnalysisRequest request,
        SynchronizationSettings settings,
        string error,
        int totalAnchors,
        SynchronizationMethod method)
    {
        return new SynchronizationAnalysisOutcome(
            new SynchronizationResult
            {
                MediaItemId = request.Key.MediaItemId.ToString("D"),
                MediaSourceId = request.Key.MediaSourceId ?? string.Empty,
                EpisodeKey = request.Key.EpisodeKey ?? string.Empty,
                FilterId = request.Key.FilterId ?? string.Empty,
                RevisionId = request.Key.RevisionId,
                FileIdentity = request.FileIdentity ?? string.Empty,
                LocalRuntimeMs = request.RuntimeMs,
                AudioTrackKey = request.AudioTrackKey ?? string.Empty,
                SubtitleKey = request.SubtitleKey ?? string.Empty,
                Status = SynchronizationState.InsufficientEvidence,
                Method = method,
                OffsetMs = 0,
                ScaleFactor = 1.0,
                Confidence = 0,
                MatchedAnchors = 0,
                TotalAnchors = totalAnchors,
                MedianResidualMs = 0,
                P95ResidualMs = 0,
                TemporalCoverage = 0,
                RequiresReview = true,
                AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
                SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
                AnalyzedAtUtc = _clock(),
                ReviewReason = error,
                DiagnosticsJson = null
            },
            error);
    }

    private SynchronizationAnalysisOutcome TimingOnlyResult(
        SynchronizationAnalysisRequest request,
        SynchronizationSettings settings,
        TimingOnlyMatchResult timingOnly,
        int totalAnchors)
    {
        var result = new SynchronizationResult
        {
            MediaItemId = request.Key.MediaItemId.ToString("D"),
            MediaSourceId = request.Key.MediaSourceId ?? string.Empty,
            EpisodeKey = request.Key.EpisodeKey ?? string.Empty,
            FilterId = request.Key.FilterId ?? string.Empty,
            RevisionId = request.Key.RevisionId,
            FileIdentity = request.FileIdentity ?? string.Empty,
            LocalRuntimeMs = request.RuntimeMs,
            AudioTrackKey = request.AudioTrackKey ?? string.Empty,
            SubtitleKey = request.SubtitleKey ?? string.Empty,
            Status = Math.Abs(timingOnly.OffsetMs) <= settings.AlreadyAlignedToleranceMs
                ? SynchronizationState.AlreadyAligned
                : SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleTimingOnly,
            OffsetMs = timingOnly.OffsetMs,
            ScaleFactor = 1.0,
            Confidence = Math.Min(
                Math.Clamp(settings.TimingOnlyMaxConfidence, 0.0, 1.0), timingOnly.Confidence),
            MatchedAnchors = timingOnly.AlignedEvents,
            TotalAnchors = totalAnchors,
            MedianResidualMs = 0,
            P95ResidualMs = 0,
            TemporalCoverage = timingOnly.TemporalCoverage,
            RequiresReview = true,
            AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
            SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
            AnalyzedAtUtc = _clock(),
            ReviewReason = "timing-only match — report-only until validated",
            DiagnosticsJson = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"components\":{{\"confidence\":{timingOnly.Confidence.ToString("0.####", CultureInfo.InvariantCulture)}}},\"gates\":{{\"method\":\"timingOnly\",\"alignedEvents\":{timingOnly.AlignedEvents},\"referenceEvents\":{timingOnly.ReferenceEvents},\"temporalCoverage\":{timingOnly.TemporalCoverage.ToString("0.####", CultureInfo.InvariantCulture)},\"failedGates\":[]}}}}")
        };

        return new SynchronizationAnalysisOutcome(result, null);
    }

    private SynchronizationResult BuildFailed(
        SynchronizationKey? key,
        SynchronizationSettings settings,
        string error) => new()
    {
        MediaItemId = (key?.MediaItemId ?? Guid.Empty).ToString("D"),
        MediaSourceId = key?.MediaSourceId ?? string.Empty,
        EpisodeKey = key?.EpisodeKey ?? string.Empty,
        FilterId = key?.FilterId ?? string.Empty,
        RevisionId = key?.RevisionId,
        Status = SynchronizationState.Failed,
        Method = SynchronizationMethod.None,
        ScaleFactor = 1.0,
        RequiresReview = true,
        AlgorithmVersion = settings.AlgorithmVersion > 0 ? settings.AlgorithmVersion : AlgorithmVersion,
        SettingsVersion = settings.SettingsVersion > 0 ? settings.SettingsVersion : 1,
        AnalyzedAtUtc = _clock(),
        ReviewReason = error
    };
}
