using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class TimelineTransformerTests
{
    private const long Runtime = 7_200_000;

    private static FilterDocument Doc(params FilterEntry[] entries) => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_sync_test",
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = 12345, Title = "Sync Test", Year = 2026 },
        Edition = new EditionInfo { Name = "theatrical", RuntimeMs = Runtime },
        Coverage = new CoverageInfo { Language = "complete" },
        Meta = new FilterMeta { Label = "test" },
        Entries = entries.ToList()
    };

    private static FilterEntry Entry(
        long startMs,
        long endMs,
        string action = "skip",
        string category = "sexNudity",
        string? subcategory = "nudity",
        int severity = 3,
        string? label = "scene",
        ProvenanceInfo? provenance = null) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = action,
        Category = category,
        Subcategory = subcategory,
        Severity = severity,
        Label = label,
        Provenance = provenance
    };

    [Fact]
    public void Identity_ReturnsSameDocumentInstance_AnyChangeFalse()
    {
        var doc = Doc(Entry(60_000, 61_000));

        var result = TimelineTransformer.Transform(doc, 1.0, 0, Runtime, 0.10);

        Assert.False(result.Rejected);
        Assert.Same(doc, result.Document);
        Assert.False(result.Summary.AnyChange);
        Assert.Equal(1, result.Summary.TotalEntries);
        Assert.Equal(0, result.Summary.TransformedEntries);
        Assert.Equal(0, result.Summary.ClippedEntryRatio);
    }

    [Fact]
    public void PositiveOffset_2300ms_MatchesSpecExample()
    {
        // 00:15:32.500 -> 00:15:34.800 (+2.300 s)
        var doc = Doc(Entry(932_500, 935_000));

        var result = TimelineTransformer.Transform(doc, 1.0, 2300, Runtime, 0.10);

        Assert.False(result.Rejected);
        Assert.True(result.Summary.AnyChange);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(934_800, entry.StartMs);
        Assert.Equal(937_300, entry.EndMs);
        Assert.Equal(1, result.Summary.TransformedEntries);
    }

    [Fact]
    public void NegativeOffset_ShiftsEarlier()
    {
        var doc = Doc(Entry(100_000, 200_000));

        var result = TimelineTransformer.Transform(doc, 1.0, -50_000, Runtime, 0.10);

        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(50_000, entry.StartMs);
        Assert.Equal(150_000, entry.EndMs);
        Assert.True(result.Summary.AnyChange);
    }

    [Theory]
    [InlineData(24.0 / 23.976, 1_000_000, 1_001_001)]
    [InlineData(25.0 / 24.0, 240_000, 250_000)]
    [InlineData(25.0 / 23.976, 1_000_000, 1_042_709)]
    [InlineData(23.976 / 25.0, 1_000_000, 959_040)]
    [InlineData(24.0 / 25.0, 250_000, 240_000)]
    public void ScaleFactor_Conversions_RoundAwayFromZeroOnce(double scale, long start, long expectedStart)
    {
        var doc = Doc(Entry(start, start + 10_000));

        var result = TimelineTransformer.Transform(doc, scale, 0, Runtime, 0.10);

        Assert.False(result.Rejected);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(expectedStart, entry.StartMs);
        var expectedEnd = (long)Math.Round((start + 10_000) * scale, MidpointRounding.AwayFromZero);
        Assert.Equal(expectedEnd, entry.EndMs);
        Assert.True(result.Summary.AnyChange);
    }

    [Fact]
    public void CombinedOffsetAndDrift_AppliedInOneFormula()
    {
        var doc = Doc(Entry(1_000_000, 2_000_000));

        var result = TimelineTransformer.Transform(doc, 1.001, 500, Runtime, 0.10);

        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(1_001_500, entry.StartMs);
        Assert.Equal(2_002_500, entry.EndMs);
    }

    [Fact]
    public void Rounding_AppliedOnceOnStartAndEnd()
    {
        var doc = Doc(Entry(1500, 2500));

        var result = TimelineTransformer.Transform(doc, 1.0005, 0, Runtime, 0.10);

        var entry = Assert.Single(result.Document.Entries);
        // 1500 * 1.0005 = 1500.75 -> 1501 ; 2500 * 1.0005 = 2501.25 -> 2501? AwayFromZero -> 2501
        Assert.Equal(1501, entry.StartMs);
        Assert.Equal(2501, entry.EndMs);
    }

    [Fact]
    public void NegativeStart_ClampsToZero()
    {
        var doc = Doc(Entry(1000, 5000));

        var result = TimelineTransformer.Transform(doc, 1.0, -2000, Runtime, 0.10);

        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(0, entry.StartMs);
        Assert.Equal(3000, entry.EndMs);
        Assert.Equal(1, result.Summary.ClampedStarts);
        Assert.Equal(1, result.Summary.TransformedEntries);
    }

    [Fact]
    public void EntryFullyBeforeStart_IsDropped()
    {
        var doc = Doc(Entry(1000, 4000), Entry(100_000, 110_000));

        var result = TimelineTransformer.Transform(doc, 1.0, -5000, Runtime, 0.10);

        Assert.Equal(1, result.Summary.DroppedBeforeStart);
        Assert.Equal(1, result.Summary.TransformedEntries);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(95_000, entry.StartMs);
        Assert.Equal(105_000, entry.EndMs);
    }

    [Fact]
    public void EntryAfterRuntime_IsDropped()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt",
            Edition = new EditionInfo { RuntimeMs = 10_000 },
            Entries = new List<FilterEntry> { Entry(5_000, 6_000) }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 20_000, 10_000, 0.10);

        Assert.Equal(1, result.Summary.DroppedAfterEnd);
        Assert.Equal(0, result.Summary.TransformedEntries);
        Assert.False(result.Summary.AnyChange);
        Assert.Same(doc, result.Document);
    }

    [Fact]
    public void EndPastRuntime_ClampsToRuntime()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt",
            Edition = new EditionInfo { RuntimeMs = 10_000 },
            Entries = new List<FilterEntry> { Entry(9_000, 9_950) }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 100, 10_000, 0.10);

        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(9_100, entry.StartMs);
        Assert.Equal(10_000, entry.EndMs);
        Assert.Equal(1, result.Summary.ClampedEnds);
    }

    [Fact]
    public void ZeroLengthSpan_IsDroppedAsDegenerate()
    {
        var doc = Doc(Entry(1000, 1000), Entry(10_000, 11_000));

        var result = TimelineTransformer.Transform(doc, 1.0, 500, Runtime, 0.10);

        Assert.Equal(1, result.Summary.DroppedDegenerate);
        var entry = Assert.Single(result.Document.Entries);
        Assert.Equal(10_500, entry.StartMs);
    }

    [Fact]
    public void ExcessiveClipping_IsFlagged()
    {
        var doc = Doc(
            Entry(100, 200),
            Entry(200, 300),
            Entry(100_000, 110_000),
            Entry(200_000, 210_000));

        // Negative offset -300 drops the first two (end <= 0) -> ratio 2/4 = 0.5 > 0.10.
        var result = TimelineTransformer.Transform(doc, 1.0, -300, Runtime, 0.10);

        Assert.Equal(2, result.Summary.DroppedBeforeStart);
        Assert.Equal(0.5, result.Summary.ClippedEntryRatio, 6);
        Assert.True(result.Summary.ExcessiveClipping);
    }

    [Fact]
    public void OriginalDocumentAndEntries_AreNotMutated()
    {
        var originalEntry = Entry(
            60_000, 61_000, category: "violence", subcategory: "gore", severity: 4, label: "hit",
            provenance: new ProvenanceInfo { Source = "vision", Confidence = 0.9, Reviewed = true });
        var doc = Doc(originalEntry);
        var originalEntriesList = doc.Entries;

        var result = TimelineTransformer.Transform(doc, 1.0, 2400, Runtime, 0.10);

        // Original document + entries untouched (deep compare / same references).
        Assert.Same(originalEntriesList, doc.Entries);
        Assert.Same(originalEntry, doc.Entries[0]);
        Assert.Equal(60_000, originalEntry.StartMs);
        Assert.Equal(61_000, originalEntry.EndMs);
        Assert.Equal("violence", originalEntry.Category);
        Assert.Equal("gore", originalEntry.Subcategory);
        Assert.Equal(4, originalEntry.Severity);
        Assert.Equal("hit", originalEntry.Label);
        Assert.Equal("vision", originalEntry.Provenance!.Source);

        // New document + copied entries.
        Assert.NotSame(doc, result.Document);
        Assert.NotSame(originalEntriesList, result.Document.Entries);
        var transformed = Assert.Single(result.Document.Entries);
        Assert.NotSame(originalEntry, transformed);
        Assert.NotSame(originalEntry.Provenance, transformed.Provenance);
        Assert.Equal(62_400, transformed.StartMs);
        Assert.Equal(63_400, transformed.EndMs);
        Assert.Equal("skip", transformed.RecommendedAction);
        Assert.Equal("violence", transformed.Category);
        Assert.Equal("gore", transformed.Subcategory);
        Assert.Equal(4, transformed.Severity);
        Assert.Equal("hit", transformed.Label);
        Assert.Equal("vision", transformed.Provenance!.Source);
        Assert.Equal(0.9, transformed.Provenance.Confidence);
        Assert.True(transformed.Provenance.Reviewed);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.2)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidScaleFactor_IsRejected_ReturnsOriginalDocument(double scale)
    {
        var doc = Doc(Entry(60_000, 61_000));

        var result = TimelineTransformer.Transform(doc, scale, 1000, Runtime, 0.10);

        Assert.True(result.Rejected);
        Assert.Same(doc, result.Document);
        Assert.False(result.Summary.AnyChange);
        Assert.NotNull(result.RejectReason);
    }

    [Theory]
    [InlineData(1_000_001L)]
    [InlineData(-1_000_001L)]
    public void InvalidOffset_IsRejected_ReturnsOriginalDocument(long offset)
    {
        var doc = Doc(Entry(60_000, 61_000));

        var result = TimelineTransformer.Transform(doc, 1.0, offset, Runtime, 0.10);

        Assert.True(result.Rejected);
        Assert.Same(doc, result.Document);
        Assert.False(result.Summary.AnyChange);
    }

    [Fact]
    public void Entries_RemainSortedByStartMs()
    {
        var doc = Doc(
            Entry(10_000, 12_000),
            Entry(20_000, 22_000),
            Entry(30_000, 32_000),
            Entry(40_000, 42_000));

        var result = TimelineTransformer.Transform(doc, 25.0 / 24.0, 1234, Runtime, 0.10);

        var starts = result.Document.Entries.Select(e => e.StartMs).ToList();
        Assert.Equal(starts.OrderBy(s => s).ToList(), starts);
        Assert.True(starts.Count == 4);
    }

    [Fact]
    public void AllEntriesDropped_AnyChangeFalse_ReturnsSameInstance()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt",
            Edition = new EditionInfo { RuntimeMs = 10_000 },
            Entries = new List<FilterEntry> { Entry(1_000, 2_000) }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 50_000, 10_000, 0.10);

        Assert.False(result.Summary.AnyChange);
        Assert.Same(doc, result.Document);
        Assert.True(result.Summary.ExcessiveClipping);
    }

    [Fact]
    public void RuntimeFallsBackToEditionRuntime_AndNonPositiveDisablesUpperClamp()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt",
            Edition = new EditionInfo { RuntimeMs = 10_000 },
            Entries = new List<FilterEntry> { Entry(8_900, 9_200) }
        };

        // runtimeMs null -> edition runtime 10_000 clamps the end.
        var clamped = TimelineTransformer.Transform(doc, 1.0, 1000, null, 0.10);
        Assert.Equal(10_000, Assert.Single(clamped.Document.Entries).EndMs);
        Assert.Equal(1, clamped.Summary.ClampedEnds);

        // runtime <= 0 -> no upper clamp at all.
        var unclampedDoc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt2",
            Edition = new EditionInfo { RuntimeMs = 0 },
            Entries = new List<FilterEntry> { Entry(9_000, 9_500) }
        };
        var unclamped = TimelineTransformer.Transform(unclampedDoc, 1.0, 5000, null, 0.10);
        var entry = Assert.Single(unclamped.Document.Entries);
        Assert.Equal(14_000, entry.StartMs);
        Assert.Equal(14_500, entry.EndMs);
    }

    [Fact]
    public void TransformedDocument_CopiesMetadataAndClearsEpisodes()
    {
        var doc = Doc(Entry(60_000, 61_000));
        doc.Revision = 2;
        doc.Episodes = new List<FilterEpisode>
        {
            new() { SeasonNumber = 1, EpisodeNumber = 1, Edition = new EditionInfo { RuntimeMs = Runtime } }
        };

        var result = TimelineTransformer.Transform(doc, 1.0, 100, Runtime, 0.10);

        Assert.NotNull(result.Document);
        Assert.Equal(doc.SchemaVersion, result.Document!.SchemaVersion);
        Assert.Equal(doc.FilterId, result.Document.FilterId);
        Assert.Equal(doc.RevisionId, result.Document.RevisionId);
        Assert.Equal(doc.Revision, result.Document.Revision);
        Assert.Same(doc.Work, result.Document.Work);
        Assert.Same(doc.Edition, result.Document.Edition);
        Assert.Same(doc.Coverage, result.Document.Coverage);
        Assert.Same(doc.Meta, result.Document.Meta);
        Assert.Null(result.Document.Episodes);
    }
}
