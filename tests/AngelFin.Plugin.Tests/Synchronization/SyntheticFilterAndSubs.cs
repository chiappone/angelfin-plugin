using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;

namespace AngelFin.Plugin.Tests.Synchronization;

/// <summary>
/// Deterministic synthetic filter + subtitle fixtures for the wave-2
/// synchronization analyzer tests. Anchors are real wordlist-shaped language
/// entries (<c>cue.StartMs - 120 .. cue.EndMs + 120</c>, label = exact cue
/// text) spread over ~93 % of a 120-minute runtime so temporal coverage passes
/// the 0.60 gate.
/// </summary>
internal static class SyntheticFilterAndSubs
{
    public const long RuntimeMs = 7_200_000;
    public const long CueDurationMs = 1_500;
    public const long DefaultFirstAnchorMs = 120_000;
    public const long DefaultLastAnchorMs = 6_840_000;
    public const int DefaultAnchorCount = 23;

    /// <summary>Distinct, distinctive dialogue lines (8+ tokens, unique last token).</summary>
    public static string LabelFor(int index) =>
        $"the signal comes from the northern tower x{ToLetters(index)}";

    public static string Phrase(string unique) =>
        $"we should leave before the storm reaches {unique}";

    public static long[] BuildReferenceStarts(
        int count = DefaultAnchorCount,
        long firstMs = DefaultFirstAnchorMs,
        long lastMs = DefaultLastAnchorMs)
    {
        var list = new long[count];
        if (count <= 0)
        {
            return list;
        }

        if (count == 1)
        {
            list[0] = firstMs;
            return list;
        }

        for (var i = 0; i < count; i++)
        {
            list[i] = firstMs + (long)Math.Round((lastMs - firstMs) * (i / (double)(count - 1)));
        }

        return list;
    }

    public static FilterEntry WordlistEntry(long referenceStartMs, string label) => new()
    {
        StartMs = Math.Max(0, referenceStartMs - 120),
        EndMs = referenceStartMs + CueDurationMs + 120,
        RecommendedAction = "mute",
        Category = "language",
        Subcategory = "profanity",
        Severity = 4,
        Label = label,
        Provenance = new ProvenanceInfo { Source = "wordlist", Reviewed = false }
    };

    public static FilterEntry DescriptiveEntry(long referenceStartMs, string label, string source = "llm") => new()
    {
        StartMs = referenceStartMs,
        EndMs = referenceStartMs + CueDurationMs,
        RecommendedAction = "mute",
        Category = "language",
        Subcategory = "profanity",
        Severity = 3,
        Label = label,
        Provenance = new ProvenanceInfo { Source = source, Reviewed = false }
    };

    /// <summary>Wave 6: imported/JCF language entry with a masked term label.</summary>
    public static FilterEntry ImportedLanguageEntry(long startMs, string label, long endMs = 0) => new()
    {
        StartMs = startMs,
        EndMs = endMs > 0 ? endMs : startMs + 1_000,
        RecommendedAction = "mute",
        Category = "language",
        Subcategory = "profanity",
        Severity = 4,
        Label = label,
        Provenance = new ProvenanceInfo { Source = "imported", Reviewed = false }
    };

    /// <summary>Wave 6: imported descriptive non-language label (visual description).</summary>
    public static FilterEntry ImportedDescriptionEntry(long startMs, string label) => new()
    {
        StartMs = startMs,
        EndMs = startMs + CueDurationMs,
        RecommendedAction = "skip",
        Category = "violence",
        Subcategory = "violence",
        Severity = 3,
        Label = label,
        Provenance = new ProvenanceInfo { Source = "imported", Reviewed = false }
    };

    public static FilterDocument Filter(IEnumerable<FilterEntry> entries, string filterId = "flt_sync_synth") => new()
    {
        SchemaVersion = 1,
        FilterId = filterId,
        RevisionId = "rev-synth-1",
        Work = new WorkInfo { TmdbId = 12345, Title = "Synthetic Sync Movie", Year = 2026, MediaType = "movie" },
        Edition = new EditionInfo { Name = "theatrical", RuntimeMs = RuntimeMs },
        Entries = entries.ToList()
    };

    public static FilterDocument Timeline(
        int anchorCount = DefaultAnchorCount,
        long firstMs = DefaultFirstAnchorMs,
        long lastMs = DefaultLastAnchorMs,
        bool wordlistProvenance = true,
        string filterId = "flt_sync_synth")
    {
        var starts = BuildReferenceStarts(anchorCount, firstMs, lastMs);
        var entries = new List<FilterEntry>(anchorCount);
        for (var i = 0; i < anchorCount; i++)
        {
            entries.Add(wordlistProvenance
                ? WordlistEntry(starts[i], LabelFor(i))
                : DescriptiveEntry(starts[i], LabelFor(i), source: "llm"));
        }

        return Filter(entries, filterId);
    }

    public static List<SubtitleCue> Cues(
        long offsetMs,
        int anchorCount = DefaultAnchorCount,
        int jitterMs = 0,
        int seed = 7,
        double dropFraction = 0,
        bool shuffle = false,
        long firstMs = DefaultFirstAnchorMs,
        long lastMs = DefaultLastAnchorMs)
    {
        var starts = BuildReferenceStarts(anchorCount, firstMs, lastMs);
        var random = new Random(seed);
        var order = Enumerable.Range(0, anchorCount).ToArray();
        if (shuffle)
        {
            for (var i = order.Length - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
        }

        var cues = new List<SubtitleCue>(anchorCount);
        for (var i = 0; i < anchorCount; i++)
        {
            if (dropFraction > 0 && random.NextDouble() < dropFraction)
            {
                continue;
            }

            var jitter = 0;
            if (jitterMs > 0)
            {
                jitter = random.Next(-jitterMs, jitterMs + 1);
            }

            var labelIndex = shuffle ? order[i] : i;
            var start = starts[i] + offsetMs + jitter;
            if (start < 0)
            {
                start = 0;
            }

            cues.Add(new SubtitleCue(i + 1, start, start + CueDurationMs, LabelFor(labelIndex)));
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        for (var i = 0; i < cues.Count; i++)
        {
            cues[i] = cues[i] with { Index = i + 1 };
        }

        return cues;
    }

    public static SynchronizationKey Key(Guid itemId, string filterId, string episodeKey = "", string? revisionId = "rev-synth-1") =>
        new(itemId, "media-source-1", episodeKey, filterId, revisionId);

    public static SynchronizationAnalysisOutcome Analyze(
        FilterDocument timeline,
        IReadOnlyList<SubtitleCue> cues,
        Guid? itemId = null,
        SynchronizationSettings? settings = null,
        long? runtimeMs = RuntimeMs)
    {
        var key = new SynchronizationKey(
            itemId ?? Guid.Parse("55555555-5555-5555-5555-555555555555"),
            "media-source-1",
            string.Empty,
            timeline.FilterId,
            timeline.RevisionId);
        var request = new SynchronizationAnalysisRequest(key, timeline, cues, runtimeMs);
        var analyzer = new SynchronizationAnalyzer(() => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        return analyzer.Analyze(request, settings ?? new SynchronizationSettings(), default);
    }

    private static string ToLetters(int value)
    {
        var builder = new StringBuilder();
        value++;
        while (value > 0)
        {
            value--;
            builder.Insert(0, (char)('a' + (value % 26)));
            value /= 26;
        }

        return builder.ToString();
    }
}
