using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Synchronization.Audio;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioEvidenceAnalyzerTests
{
    private static readonly Guid ItemId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static SynchronizationAnalysisOutcome Analyze(
        FilterDocument timeline,
        IReadOnlyList<SubtitleCue> cues,
        SynchronizationSettings settings,
        AudioAlignmentObservation? alignment = null,
        SubtitleAudioValidation? validation = null)
    {
        var key = new SynchronizationKey(
            ItemId, "media-source-1", string.Empty, timeline.FilterId, timeline.RevisionId);
        var request = new SynchronizationAnalysisRequest(
            key, timeline, cues, SyntheticFilterAndSubs.RuntimeMs,
            AudioAlignment: alignment, AudioValidation: validation);
        var analyzer = new SynchronizationAnalyzer(() => new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        return analyzer.Analyze(request, settings, default);
    }

    private static SynchronizationSettings Enabled() =>
        new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp();

    private static SynchronizationSettings Disabled() =>
        new SynchronizationSettings { EnableAudioAnalysis = false }.Clamp();

    [Fact]
    public void AudioFingerprint_AgreesWithSubtitle_SelectsAudioMethodAndRecordsAgreement()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            alignment: new AudioAlignmentObservation(2400, 0.9, 0.8, 0.7, 7, 8, 0.85));

        Assert.Equal(SynchronizationMethod.AudioFingerprint, outcome.Result.Method);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(2400, outcome.Result.OffsetMs);
        Assert.Equal(baseline.Result.Confidence, outcome.Result.Confidence);
        Assert.Equal(baseline.Result.RequiresReview, outcome.Result.RequiresReview);
        Assert.Contains("\"agreementAcrossIndependentMethods\":true", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"source\":\"audio\"", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void AudioFingerprint_Disagrees_DowngradesConfidenceAndSetsReview()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            alignment: new AudioAlignmentObservation(9000, 0.9, 0.8, 0.7, 7, 8, 0.85));

        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.Equal(2400, outcome.Result.OffsetMs);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Equal(Math.Round(baseline.Result.Confidence * 0.5, 4), outcome.Result.Confidence);
        Assert.Contains("audio fingerprint disagrees", outcome.Result.ReviewReason);
        Assert.Contains("\"agreementAcrossIndependentMethods\":false", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void AudioFingerprint_WithoutSubtitleEvidence_ProducesAudioOnlyResult()
    {
        var timeline = SyntheticFilterAndSubs.Filter(new List<FilterEntry>(), "flt_audio_only");
        timeline.Meta = new FilterMeta
        {
            Synchronization = new FilterSynchronizationFingerprint
            {
                Version = 1,
                Method = "audio-landmarks",
                SourceRuntimeMs = SyntheticFilterAndSubs.RuntimeMs,
                Windows = new List<SynchronizationFingerprintWindow>()
            }
        };

        var outcome = Analyze(
            timeline,
            Array.Empty<SubtitleCue>(),
            Enabled(),
            alignment: new AudioAlignmentObservation(1500, 0.9, 0.85, 0.8, 6, 8, 0.7));

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationMethod.AudioFingerprint, outcome.Result.Method);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(1500, outcome.Result.OffsetMs);
        Assert.Equal(6, outcome.Result.MatchedAnchors);
        Assert.Equal(8, outcome.Result.TotalAnchors);
        Assert.False(outcome.Result.RequiresReview);
        Assert.Contains("\"source\":\"audio\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"audioFingerprint\":true", outcome.Result.DiagnosticsJson);

        var aligned = Analyze(
            timeline,
            Array.Empty<SubtitleCue>(),
            Enabled(),
            alignment: new AudioAlignmentObservation(20, 0.9, 0.85, 0.8, 6, 8, 0.7));
        Assert.Equal(SynchronizationState.AlreadyAligned, aligned.Result.Status);
    }

    [Fact]
    public void AudioFingerprint_BelowThreshold_IsIgnored()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            alignment: new AudioAlignmentObservation(9000, 0.3, 0.4, 0.2, 6, 8, 0.7));

        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.Equal(baseline.Result.OffsetMs, outcome.Result.OffsetMs);
        Assert.Equal(baseline.Result.Confidence, outcome.Result.Confidence);
        Assert.Equal(baseline.Result.RequiresReview, outcome.Result.RequiresReview);
    }

    [Fact]
    public void AudioValidation_Consistent_DoesNotChangeScore_RaisesReviewOnlyIfConsistentWithGates()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            validation: new SubtitleAudioValidation(
                AudioValidationOutcome.Consistent, null, 0.8, 8, 7, 7, 0));

        Assert.Equal(baseline.Result.Confidence, outcome.Result.Confidence);
        Assert.Equal(baseline.Result.RequiresReview, outcome.Result.RequiresReview);
        Assert.Equal(baseline.Result.Status, outcome.Result.Status);
        Assert.Contains("\"audioValidation\":\"Consistent\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"audioValidationSupportsApproval\":true", outcome.Result.DiagnosticsJson);
        Assert.DoesNotContain("\"audioValidation\":\"Conflicting\"", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void AudioValidation_Conflicting_SetsReviewAndHalvesConfidence()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            validation: new SubtitleAudioValidation(
                AudioValidationOutcome.Conflicting, 4000, 0.8, 8, 7, 0, 7));

        Assert.True(outcome.Result.RequiresReview);
        Assert.Equal(Math.Round(baseline.Result.Confidence * 0.5, 4), outcome.Result.Confidence);
        Assert.Contains("audio validation conflicts", outcome.Result.ReviewReason);
        Assert.Contains("\"audioValidation\":\"Conflicting\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"audioPeakOffsetMs\":4000", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void AudioValidation_Unknown_AnnotatesOnly()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Enabled(),
            validation: new SubtitleAudioValidation(
                AudioValidationOutcome.Unknown, null, 0.0, 8, 0, 0, 0));

        Assert.Equal(baseline.Result.Confidence, outcome.Result.Confidence);
        Assert.Equal(baseline.Result.RequiresReview, outcome.Result.RequiresReview);
        Assert.Contains("\"audioValidation\":\"Unknown\"", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void AudioDisabled_IgnoresAlignmentAndValidation()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);
        var baseline = Analyze(timeline, cues, Disabled());

        var outcome = Analyze(
            timeline,
            cues,
            Disabled(),
            alignment: new AudioAlignmentObservation(9000, 0.95, 0.9, 0.9, 8, 8, 0.9),
            validation: new SubtitleAudioValidation(
                AudioValidationOutcome.Conflicting, 4000, 0.9, 8, 8, 0, 8));

        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.Equal(baseline.Result.Confidence, outcome.Result.Confidence);
        Assert.Equal(baseline.Result.RequiresReview, outcome.Result.RequiresReview);
        Assert.DoesNotContain("audioValidation", outcome.Result.DiagnosticsJson ?? string.Empty);
    }
}
