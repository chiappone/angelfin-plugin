using System;
using System.Collections.Generic;
using System.Globalization;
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
                DiagnosticsJson = confidence.DiagnosticsJson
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
            Confidence = Math.Min(0.6, timingOnly.Confidence),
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
