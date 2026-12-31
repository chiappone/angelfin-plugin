using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Result of a deterministic timeline transformation.</summary>
public sealed record TimelineTransformResult(
    FilterDocument Document,
    TimelineTransformSummary Summary,
    bool Rejected,
    string? RejectReason);

/// <summary>
/// Pure, deterministic timeline transformation (spec §7 / §13). Applies
/// <c>localMs = round(referenceMs * scaleFactor + offsetMs)</c> to every entry's
/// start and end (rounded once, MidpointRounding.AwayFromZero), clamps to
/// <c>[0, runtimeMs]`, and drops invalid spans. Never mutates the input
/// document or its entries: the result is a new document copying the shared
/// immutable metadata by reference with a new entries list (or the ORIGINAL
/// document instance when <c>AnyChange == false</c>).
/// </summary>
public static class TimelineTransformer
{
    public static readonly double MinScaleFactor = 0.9;
    public static readonly double MaxScaleFactor = 1.1;

    private const long MaxAbsOffsetMs = 1_000_000;

    /// <summary>
    /// Transforms <paramref name="timeline"/> with the given scale/offset. Invalid
    /// inputs are rejected (original document returned, Rejected=true,
    /// Summary.AnyChange=false). <c>runtimeMs</c> falls back to
    /// <c>timeline.Edition.RuntimeMs</c>; a non-positive runtime disables the
    /// upper clamp (negatives are still clamped to 0).
    /// </summary>
    public static TimelineTransformResult Transform(
        FilterDocument timeline,
        double scaleFactor,
        long offsetMs,
        long? runtimeMs,
        double excessiveClippingEntryRatio,
        IReadOnlyList<EntryAdjustment>? adjustments = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        var entries = timeline.Entries ?? new List<FilterEntry>();
        var total = entries.Count;

        // Input validation (spec §7): reject -> original document, Rejected=true.
        if (!double.IsFinite(scaleFactor) || scaleFactor <= 0)
        {
            return Rejected(timeline, total, "invalid scale factor");
        }

        if (scaleFactor < MinScaleFactor || scaleFactor > MaxScaleFactor)
        {
            return Rejected(timeline, total, "scale factor out of range");
        }

        if (Math.Abs(offsetMs) > MaxAbsOffsetMs)
        {
            return Rejected(timeline, total, "offset out of range");
        }

        Dictionary<int, EntryAdjustment>? adjustmentByIndex = null;
        if (adjustments is { Count: > 0 })
        {
            adjustmentByIndex = new Dictionary<int, EntryAdjustment>();
            foreach (var adjustment in adjustments)
            {
                if (adjustment is not null)
                {
                    adjustmentByIndex[adjustment.EntryIndex] = adjustment;
                }
            }
        }

        // Identity transform: no copy, original instance, AnyChange=false.
        if (scaleFactor == 1.0 && offsetMs == 0 && adjustmentByIndex is not { Count: > 0 })
        {
            return new TimelineTransformResult(
                timeline,
                new TimelineTransformSummary(
                    TotalEntries: total,
                    TransformedEntries: 0,
                    ClampedStarts: 0,
                    ClampedEnds: 0,
                    DroppedBeforeStart: 0,
                    DroppedAfterEnd: 0,
                    DroppedDegenerate: 0,
                    ClippedEntryRatio: 0,
                    ExcessiveClipping: false,
                    AnyChange: false),
                Rejected: false,
                RejectReason: null);
        }

        var edition = timeline.Edition;
        var effectiveRuntime = runtimeMs ?? (edition is null ? 0 : edition.RuntimeMs);
        if (effectiveRuntime < 0)
        {
            effectiveRuntime = 0;
        }

        var clampedStarts = 0;
        var clampedEnds = 0;
        var droppedBeforeStart = 0;
        var droppedAfterEnd = 0;
        var droppedDegenerate = 0;
        var kept = new List<FilterEntry>(total);
        var anyAdjustmentApplied = false;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is null)
            {
                continue;
            }

            var newStart = (long)Math.Round(entry.StartMs * scaleFactor + offsetMs, MidpointRounding.AwayFromZero);
            var newEnd = (long)Math.Round(entry.EndMs * scaleFactor + offsetMs, MidpointRounding.AwayFromZero);

            // Wave 8: per-entry snap overrides the global transform when the
            // index + original start guard matches the ORIGINAL entry.
            if (adjustmentByIndex is not null
                && adjustmentByIndex.TryGetValue(i, out var adjustment)
                && adjustment.OriginalStartMs == entry.StartMs)
            {
                newStart = adjustment.StartMs;
                newEnd = adjustment.EndMs;
                anyAdjustmentApplied = true;
            }

            // 1. Entry fully before timeline start.
            if (newEnd <= 0)
            {
                droppedBeforeStart++;
                continue;
            }

            // 2. Start before 0 (end still positive) -> clamp to 0.
            if (newStart < 0)
            {
                newStart = 0;
                clampedStarts++;
            }

            // 3. Starts at/after the runtime -> dropped.
            if (effectiveRuntime > 0 && newStart >= effectiveRuntime)
            {
                droppedAfterEnd++;
                continue;
            }

            // 4. End past the runtime -> clamp.
            if (effectiveRuntime > 0 && newEnd > effectiveRuntime)
            {
                newEnd = effectiveRuntime;
                clampedEnds++;
            }

            // 5. Zero-length or reversed span -> dropped.
            if (newEnd <= newStart)
            {
                droppedDegenerate++;
                continue;
            }

            // 6. Keep a fresh clone for every field.
            kept.Add(CloneEntry(entry, newStart, newEnd));
        }

        var transformed = kept.Count;
        var clippedTotal = clampedStarts + clampedEnds + droppedBeforeStart + droppedAfterEnd + droppedDegenerate;
        var ratio = clippedTotal / (double)Math.Max(total, 1);
        var excessive = ratio > excessiveClippingEntryRatio;
        var anyChange = ((scaleFactor != 1.0 || offsetMs != 0) || anyAdjustmentApplied) && transformed > 0;

        var summary = new TimelineTransformSummary(
            TotalEntries: total,
            TransformedEntries: transformed,
            ClampedStarts: clampedStarts,
            ClampedEnds: clampedEnds,
            DroppedBeforeStart: droppedBeforeStart,
            DroppedAfterEnd: droppedAfterEnd,
            DroppedDegenerate: droppedDegenerate,
            ClippedEntryRatio: ratio,
            ExcessiveClipping: excessive,
            AnyChange: anyChange);

        if (!anyChange)
        {
            // No change (e.g. every entry dropped): return the ORIGINAL instance.
            return new TimelineTransformResult(timeline, summary, Rejected: false, RejectReason: null);
        }

        var document = new FilterDocument
        {
            SchemaVersion = timeline.SchemaVersion,
            FilterId = timeline.FilterId,
            RevisionId = timeline.RevisionId,
            Revision = timeline.Revision,
            Work = timeline.Work,
            Edition = edition ?? new EditionInfo(),
            Coverage = timeline.Coverage,
            Entries = kept,
            Episodes = null,
            Meta = timeline.Meta
        };

        return new TimelineTransformResult(document, summary, Rejected: false, RejectReason: null);
    }

    /// <summary>Creates a cloned <see cref="FilterEntry"/> with new timestamps.</summary>
    public static FilterEntry CloneEntry(FilterEntry entry, long startMs, long endMs) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = entry.RecommendedAction,
        Category = entry.Category,
        Subcategory = entry.Subcategory,
        Severity = entry.Severity,
        Label = entry.Label,
        Provenance = entry.Provenance is null ? null : new ProvenanceInfo
        {
            Source = entry.Provenance.Source,
            Confidence = entry.Provenance.Confidence,
            Reviewed = entry.Provenance.Reviewed
        }
    };

    private static TimelineTransformResult Rejected(FilterDocument timeline, int totalEntries, string reason) =>
        new(
            timeline,
            new TimelineTransformSummary(
                TotalEntries: totalEntries,
                TransformedEntries: 0,
                ClampedStarts: 0,
                ClampedEnds: 0,
                DroppedBeforeStart: 0,
                DroppedAfterEnd: 0,
                DroppedDegenerate: 0,
                ClippedEntryRatio: 0,
                ExcessiveClipping: false,
                AnyChange: false),
            Rejected: true,
            RejectReason: reason);
}
