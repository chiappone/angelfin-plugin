using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class TimingOnlyMatcherTests
{
    private const long Offset = 5000;

    private static FilterDocument GenericLanguageTimeline(int eventCount = 18, long firstMs = 120_000, long lastMs = 6_800_000)
    {
        var entries = new List<FilterEntry>();
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(eventCount, firstMs, lastMs);
        for (var i = 0; i < starts.Length; i++)
        {
            entries.Add(new FilterEntry
            {
                StartMs = starts[i],
                EndMs = starts[i] + 1_500,
                RecommendedAction = "mute",
                Category = "language",
                Subcategory = "profanity",
                Severity = 4,
                Label = "profanity",
                Provenance = new ProvenanceInfo { Source = "wordlist" }
            });
        }

        return SyntheticFilterAndSubs.Filter(entries);
    }

    private static List<SubtitleCue> ProfanityCues(int eventCount = 18, long offset = Offset, long firstMs = 120_000, long lastMs = 6_800_000)
    {
        var starts = SyntheticFilterAndSubs.BuildReferenceStarts(eventCount, firstMs, lastMs);
        var cues = new List<SubtitleCue>();
        for (var i = 0; i < starts.Length; i++)
        {
            var local = starts[i] + offset;
            cues.Add(new SubtitleCue(i + 1, local, local + 1_500, "what the fuck are you doing"));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }

    [Fact]
    public void TimingOnly_FindsConstantShift_WithCappedConfidence()
    {
        var result = TimingOnlyMatcher.Match(
            GenericLanguageTimeline(), ProfanityCues(), SyntheticFilterAndSubs.RuntimeMs);

        Assert.NotNull(result);
        Assert.InRange(result!.OffsetMs, Offset - 100, Offset + 100);
        Assert.InRange(result.Confidence, 0.3, 0.6);
        Assert.True(result.AlignedEvents >= 10);
        Assert.True(result.TemporalCoverage >= 0.5);
    }

    [Fact]
    public void TimingOnly_NullWhenTooFewAlignedEvents()
    {
        var result = TimingOnlyMatcher.Match(
            GenericLanguageTimeline(eventCount: 5), ProfanityCues(eventCount: 5), SyntheticFilterAndSubs.RuntimeMs);

        Assert.Null(result);
    }

    [Fact]
    public void TimingOnly_NullWhenNoLanguageEntries()
    {
        var timeline = SyntheticFilterAndSubs.Filter(Array.Empty<FilterEntry>());
        Assert.Null(TimingOnlyMatcher.Match(timeline, ProfanityCues(), SyntheticFilterAndSubs.RuntimeMs));
    }

    [Fact]
    public void Analyzer_WordlistOnlyGenericTimeline_UsesTimingOnly_WhenEnabled()
    {
        var settings = new SynchronizationSettings { EnableTimingOnlyMatching = true }.Clamp();
        var timeline = GenericLanguageTimeline();
        var cues = ProfanityCues();

        var outcome = SyntheticFilterAndSubs.Analyze(timeline, cues, settings: settings);

        Assert.Equal(SynchronizationMethod.SubtitleTimingOnly, outcome.Result.Method);
        Assert.Equal(SynchronizationState.ConstantOffset, outcome.Result.Status);
        Assert.InRange(outcome.Result.OffsetMs, Offset - 100, Offset + 100);
        Assert.True(outcome.Result.Confidence <= 0.6);
        Assert.True(outcome.Result.RequiresReview);
        Assert.Equal(SynchronizationMethod.SubtitleTimingOnly, outcome.Result.Method);
    }

    [Fact]
    public void Analyzer_TimingOnlyDisabled_FallsBackToInsufficientEvidence()
    {
        var settings = new SynchronizationSettings { EnableTimingOnlyMatching = false }.Clamp();
        var outcome = SyntheticFilterAndSubs.Analyze(GenericLanguageTimeline(), ProfanityCues(), settings: settings);

        Assert.Equal(SynchronizationState.InsufficientEvidence, outcome.Result.Status);
        Assert.NotEqual(SynchronizationMethod.SubtitleTimingOnly, outcome.Result.Method);
    }
}
