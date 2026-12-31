using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationFingerprintAnalyzerTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private readonly string _dir;

    public SynchronizationFingerprintAnalyzerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-fp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static FilterDocument FpTimeline(
        FilterSynchronizationFingerprint fp,
        IEnumerable<FilterEntry>? entries = null,
        string filterId = "flt_sync_fp_analyzer")
    {
        var doc = SyntheticFilterAndSubs.Filter(entries ?? Enumerable.Empty<FilterEntry>(), filterId);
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
            ItemId, "media-source-1", string.Empty, timeline.FilterId, timeline.RevisionId);
        var request = new SynchronizationAnalysisRequest(
            key, timeline, cues, FingerprintTestFixtures.RuntimeMs);
        var analyzer = new SynchronizationAnalyzer(() => new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        return analyzer.Analyze(request, settings ?? new SynchronizationSettings(), default);
    }

    private static List<FilterEntry> GenericLabelEntries()
    {
        var entries = new List<FilterEntry>();
        for (var i = 0; i < 30; i++)
        {
            entries.Add(new FilterEntry
            {
                StartMs = 100_000 + i * 50_000,
                EndMs = 100_000 + i * 50_000 + 1_000,
                RecommendedAction = "mute",
                Category = "language",
                Subcategory = "profanity",
                Severity = 2,
                Label = "profanity",
                Provenance = new ProvenanceInfo { Source = "llm", Reviewed = false }
            });
        }

        return entries;
    }

    [Fact]
    public void FingerprintDocument_TakesFingerprintPath_IgnoresGenericLabels()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var timeline = FpTimeline(fp, GenericLabelEntries());
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 2400);

        var outcome = Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleTimingFingerprint, outcome.Result.Method);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
        Assert.True(outcome.Result.Confidence >= 0.8);
        Assert.False(outcome.Result.RequiresReview);
        Assert.Equal(12, outcome.Result.MatchedAnchors);
        Assert.Equal(12, outcome.Result.TotalAnchors);
        Assert.Contains("\"source\":\"fingerprint\"", outcome.Result.DiagnosticsJson);
    }

    [Fact]
    public void FingerprintDocument_NegativeOffset_LogoDifference()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var timeline = FpTimeline(fp, GenericLabelEntries());
        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: -12_000);

        var outcome = Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, -12_001, -11_999);
        Assert.Equal(SynchronizationMethod.SubtitleTimingFingerprint, outcome.Result.Method);
    }

    [Fact]
    public void DocumentWithoutFingerprint_FallsBackToLabelAnchorsUnchanged()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        var cues = SyntheticFilterAndSubs.Cues(2400);

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
    }

    [Fact]
    public void FingerprintFailsGates_LabelAnchorsStillTried()
    {
        // Valid 4-window fingerprint (below FingerprintMinMatchedAnchors 6) plus
        // 23 wordlist label anchors at +3000 ms.
        var pairs = SynchronizationWave3Fixtures
            .Spread(23, 120_000, 1_680_000)
            .Select(r => (ReferenceMs: r, OffsetMs: 3000L))
            .ToList();
        var (timeline, cues) = SynchronizationWave3Fixtures.TimelineAndCues(pairs);
        timeline.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = FingerprintTestFixtures.RuntimeMs };
        timeline.Meta = new FilterMeta
        {
            Synchronization = FingerprintTestFixtures.ValidFingerprint(
                runtimeMs: FingerprintTestFixtures.RuntimeMs, windowCount: 4)
        };

        var outcome = Analyze(timeline, cues);

        Assert.Null(outcome.Error);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleAnchors, outcome.Result.Method);
        Assert.InRange(outcome.Result.OffsetMs, 2999, 3001);
    }

    [Fact]
    public void SeriesEpisodeFingerprint_ProjectsOntoEffectiveTimeline_AndAnalyzes()
    {
        var fp = FingerprintTestFixtures.MatchingFingerprint();
        var doc = new FilterDocument
        {
            SchemaVersion = 3,
            FilterId = "flt_sync_series_fp",
            RevisionId = "rev-series-fp-1",
            Work = new WorkInfo { TmdbId = 1396, Title = "Series FP", Year = 2026, MediaType = "series" },
            Meta = new FilterMeta { Label = "series" },
            Episodes = new List<FilterEpisode>
            {
                new()
                {
                    SeasonNumber = 1,
                    EpisodeNumber = 1,
                    EpisodeTitle = "Pilot",
                    Edition = new EditionInfo { Name = "theatrical", RuntimeMs = FingerprintTestFixtures.RuntimeMs },
                    Coverage = new CoverageInfo { Language = "complete" },
                    Synchronization = fp,
                    Entries = new List<FilterEntry>()
                }
            }
        };
        var episode = doc.Episodes![0];
        var timeline = EffectiveTimeline.ForEpisode(doc, episode);
        Assert.NotSame(doc.Meta, timeline.Meta);
        Assert.Same(fp, timeline.Meta!.Synchronization);
        Assert.Null(doc.Meta!.Synchronization);

        var cues = FingerprintTestFixtures.CuesForFingerprint(fp, offsetMs: 2400);
        var outcome = Analyze(timeline, cues);

        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.Equal(SynchronizationMethod.SubtitleTimingFingerprint, outcome.Result.Method);
        Assert.InRange(outcome.Result.OffsetMs, 2399, 2401);
    }

    [Fact]
    public void FingerprintResult_PlaybackGating_ReportOnlyByDefault_AndOptInApplies()
    {
        var timeline = FpTimeline(FingerprintTestFixtures.MatchingFingerprint(), GenericLabelEntries());
        timeline.Entries = new List<FilterEntry>
        {
            new()
            {
                StartMs = 100_000,
                EndMs = 101_000,
                RecommendedAction = "mute",
                Category = "language",
                Severity = 2,
                Label = "x"
            }
        };
        var context = new SyncContext(
            ItemId, "media-source-1", string.Empty, FingerprintTestFixtures.RuntimeMs);
        var key = SynchronizationKey.For(context, timeline);
        var storeDir = Path.Combine(_dir, "sync-store");
        var store = new JsonSynchronizationStore(storeDir);
        store.SaveResult(new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            Method = SynchronizationMethod.SubtitleTimingFingerprint,
            OffsetMs = 2400,
            ScaleFactor = 1.0,
            Confidence = 0.95,
            MatchedAnchors = 12,
            TotalAnchors = 12,
            RequiresReview = false,
            LocalRuntimeMs = FingerprintTestFixtures.RuntimeMs,
            AlgorithmVersion = 1,
            SettingsVersion = 1,
            AnalyzedAtUtc = DateTimeOffset.UtcNow
        });

        // Explicit report-only → identity, not applied.
        var reportOnlySettings = new SynchronizationSettings
        {
            ReportOnly = true,
            AutoApplyHighConfidence = false
        }.Clamp();
        var reportOnlyService = new FilterSynchronizationService(store, reportOnlySettings);
        var reportOnly = reportOnlyService.ApplyForPlayback(context, timeline);
        Assert.False(reportOnly.Applied);
        Assert.Same(timeline, reportOnly.Document);
        Assert.Contains("report-only", reportOnly.Note);

        // Default (automatic mode) → fingerprint result applies like SubtitleAnchors.
        var defaultService = new FilterSynchronizationService(store, new SynchronizationSettings().Clamp());
        var applied = defaultService.ApplyForPlayback(context, timeline);
        Assert.True(applied.Applied);
        Assert.Equal(SynchronizationMethod.SubtitleTimingFingerprint, applied.Method);
        Assert.Equal(102_400, applied.Document.Entries[0].StartMs);
        Assert.Equal(103_400, applied.Document.Entries[0].EndMs);
        // Original document is never mutated.
        Assert.Equal(100_000, timeline.Entries[0].StartMs);
    }
}
