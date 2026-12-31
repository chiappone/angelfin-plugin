using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class FingerprintMatcherTests
{
    private static SynchronizationSettings Settings() => new SynchronizationSettings().Clamp();

    [Fact]
    public void ConstantOffset_2400_Recovered_WithNoCueText()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 2400);

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());

        Assert.Equal(12, match.TotalWindows);
        Assert.Equal(12, match.AcceptedWindows);
        Assert.All(match.MatchedWindows, w =>
        {
            Assert.Equal(2400, w.OffsetMs);
            Assert.Equal(w.ReferenceAnchorMs + 2400, w.LocalMs);
            Assert.Equal(6, w.AlignedCueCount);
            Assert.Equal(6, w.Weight);
        });
    }

    [Fact]
    public void NegativeOffset_TwelveSeconds_LogoDifference_Recovered()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: -12_000);

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());

        Assert.Equal(12, match.AcceptedWindows);
        Assert.All(match.MatchedWindows, w => Assert.Equal(-12_000, w.OffsetMs));
    }

    [Fact]
    public void JitterWithinTolerance_Recovered()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 2400, jitterMs: 50, seed: 7);

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());

        Assert.Equal(12, match.AcceptedWindows);
        Assert.All(match.MatchedWindows, w => Assert.InRange(w.OffsetMs, 2300, 2500));
    }

    [Fact]
    public void MissingLocalWindow_StillPassesWithEnoughWindows()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 2400, skipWindow: 5);

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());

        Assert.Equal(12, match.TotalWindows);
        Assert.Equal(11, match.AcceptedWindows);
        Assert.DoesNotContain(match.MatchedWindows, w => w.ReferenceAnchorMs == fp.Windows[5].ReferenceTimeMs);
    }

    [Fact]
    public void WrongOrUnrelatedLocalCues_FailGates()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        // Only cues near the first window's pattern exist; no other windows align.
        var cues = new List<SubtitleCue>();
        var first = fp.Windows[0];
        for (var j = 0; j < first.CueDeltasMs.Count; j++)
        {
            var start = first.ReferenceTimeMs + first.CueDeltasMs[j] + 1500;
            cues.Add(new SubtitleCue(j + 1, start, start + 1500, string.Empty));
        }

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());

        Assert.True(match.AcceptedWindows <= 1, $"accepted {match.AcceptedWindows}");

        var timeline = FpTimeline(fp);
        var outcome = Analyze(timeline, cues);
        Assert.True(
            outcome.Result.Status is SynchronizationState.LowConfidence
                or SynchronizationState.InsufficientEvidence,
            $"expected low/insufficient, got {outcome.Result.Status}");
        Assert.True(outcome.Result.Confidence < 0.8);
    }

    [Fact]
    public void AdversarialShuffledDeltas_DoNotProduceHighConfidence()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var cues = new List<SubtitleCue>();
        for (var w = 0; w < fp.Windows.Count; w++)
        {
            var window = fp.Windows[w];
            for (var j = 0; j < window.CueDeltasMs.Count; j++)
            {
                // Stretched/reordered deltas with a per-cue wobble: no common
                // offset aligns the window pattern.
                var local = window.ReferenceTimeMs + window.CueDeltasMs[j] * 2 + (j * 700 % 5_000);
                cues.Add(new SubtitleCue(cues.Count + 1, local, local + 1_500, string.Empty));
            }
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        var match = FingerprintMatcher.Match(fp, cues, FingerprintTestFixtures.RuntimeMs, Settings());
        Assert.True(match.AcceptedWindows < 6);

        var timeline = FpTimeline(fp);
        var outcome = Analyze(timeline, cues);
        Assert.True(
            outcome.Result.Status is SynchronizationState.LowConfidence
                or SynchronizationState.InsufficientEvidence,
            $"expected low/insufficient, got {outcome.Result.Status}");
        Assert.True(outcome.Result.Confidence < 0.8);
        Assert.True(outcome.Result.RequiresReview);
    }

    [Fact]
    public void SpeedDrift_FeedsW3DriftModel_LinearDriftWithSnap()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var scale = 24.0 / (24000.0 / 1001.0);
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 0, scale: scale);

        var timeline = FpTimeline(fp, new List<FilterEntry>());
        var outcome = Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.LinearDrift, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleTimingFingerprint, outcome.Result.Method);
        Assert.InRange(outcome.Result.ScaleFactor, scale - 0.0008, scale + 0.0008);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.Contains("\"linearSelected\":true", outcome.Result.DiagnosticsJson);
        Assert.Contains("\"source\":\"fingerprint\"", outcome.Result.DiagnosticsJson);
        Assert.Contains("24 / (24000/1001)", outcome.Result.DiagnosticsJson);
    }

    private static FilterDocument FpTimeline(
        FilterSynchronizationFingerprint fp,
        IEnumerable<FilterEntry>? entries = null)
    {
        var doc = SyntheticFilterAndSubs.Filter(entries ?? Enumerable.Empty<FilterEntry>());
        doc.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = FingerprintTestFixtures.RuntimeMs };
        doc.Meta = new FilterMeta { Synchronization = fp };
        return doc;
    }

    private static SynchronizationAnalysisOutcome Analyze(
        FilterDocument timeline,
        IReadOnlyList<SubtitleCue> cues,
        SynchronizationSettings? settings = null)
    {
        var key = new SynchronizationKey(
            Guid.Parse("55555555-5555-5555-5555-555555555555"),
            "media-source-1",
            string.Empty,
            timeline.FilterId,
            timeline.RevisionId);
        var request = new SynchronizationAnalysisRequest(
            key, timeline, cues, FingerprintTestFixtures.RuntimeMs);
        var analyzer = new SynchronizationAnalyzer(() => new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        return analyzer.Analyze(request, settings ?? new SynchronizationSettings(), default);
    }
}
