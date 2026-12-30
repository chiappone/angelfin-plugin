using System;
using System.Collections.Generic;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Matches extracted anchors to locally parsed subtitle cues (spec §5).
///
/// A cue is matched by canonical text equality (exact index) or, for masked /
/// elongated / ellipsis-truncated anchors, by a scan restricted to cues sharing
/// the anchor's first-token prefix bucket. Anchors matching more than one cue
/// are disambiguated against a preliminary weighted-median offset computed from
/// the unambiguous matches (≥ 3 required); an ambiguous anchor resolves only
/// when exactly one candidate lies within <c>min(toleranceMs, max(150 ms,
/// 2 × preliminary MAD))</c> of that median (weight × 0.6), otherwise it is
/// dropped. A cue index is used by at most one anchor (highest weight wins) and
/// accepted matches must have strictly increasing local times in reference order.
/// </summary>
public static class SubtitleAnchorMatcher
{
    private const double MinAmbiguityToleranceMs = 150;

    public static AnchorMatchSet Match(
        IReadOnlyList<AnchorCandidate> anchors,
        IReadOnlyList<SubtitleCue> cues,
        long toleranceMs)
    {
        anchors ??= Array.Empty<AnchorCandidate>();
        cues ??= Array.Empty<SubtitleCue>();

        var cueCanonical = new string?[cues.Count];
        var cueMatchForm = new string?[cues.Count];
        var exactIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var buckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < cues.Count; i++)
        {
            var text = cues[i]?.Text;
            var canonical = TextNormalizer.Normalize(text);
            cueCanonical[i] = canonical;
            cueMatchForm[i] = TextNormalizer.MatchForm(text);
            if (canonical is null)
            {
                continue;
            }

            if (!exactIndex.TryGetValue(canonical, out var exactList))
            {
                exactList = new List<int>();
                exactIndex[canonical] = exactList;
            }

            exactList.Add(i);

            var bucket = TextNormalizer.BucketKey(canonical);
            if (bucket.Length > 0)
            {
                if (!buckets.TryGetValue(bucket, out var bucketList))
                {
                    bucketList = new List<int>();
                    buckets[bucket] = bucketList;
                }

                bucketList.Add(i);
            }
        }

        var provisional = new List<AnchorMatch>();
        var ambiguous = new List<(AnchorCandidate Anchor, List<int> CandidateIndices)>();
        var unmatched = 0;
        var prefixMatched = 0;

        foreach (var anchor in anchors)
        {
            if (anchor is null || string.IsNullOrEmpty(anchor.NormalizedText))
            {
                unmatched++;
                continue;
            }

            List<int>? candidates = null;
            var viaPrefix = false;
            if (exactIndex.TryGetValue(anchor.NormalizedText, out var exact) && exact.Count > 0)
            {
                candidates = exact;
            }
            else
            {
                var bucket = TextNormalizer.BucketKey(anchor.NormalizedText);
                if (bucket.Length > 0 && buckets.TryGetValue(bucket, out var bucketIndices))
                {
                    var scanned = new List<int>();
                    foreach (var cueIndex in bucketIndices)
                    {
                        if (TextNormalizer.Matches(
                                anchor.NormalizedText,
                                cueCanonical[cueIndex],
                                anchor.MatchForm,
                                anchor.Truncated,
                                cueMatchForm[cueIndex]))
                        {
                            scanned.Add(cueIndex);
                        }
                    }

                    if (scanned.Count > 0)
                    {
                        candidates = scanned;
                        viaPrefix = true;
                    }
                }
            }

            if (candidates is null || candidates.Count == 0)
            {
                unmatched++;
                continue;
            }

            if (candidates.Count == 1)
            {
                var cueIndex = candidates[0];
                var localMs = cues[cueIndex].StartMs;
                if (viaPrefix)
                {
                    prefixMatched++;
                }

                provisional.Add(new AnchorMatch(
                    anchor,
                    cueIndex,
                    localMs,
                    localMs - anchor.ReferenceAnchorMs,
                    anchor.Weight,
                    ResolvedFromAmbiguity: false));
            }
            else
            {
                ambiguous.Add((anchor, new List<int>(candidates)));
            }
        }

        var accepted = new List<AnchorMatch>(provisional);
        var ambiguousDropped = 0;

        if (ambiguous.Count > 0)
        {
            if (provisional.Count >= 3)
            {
                var preliminary = new List<(long OffsetMs, double Weight)>(provisional.Count);
                foreach (var match in provisional)
                {
                    preliminary.Add((match.OffsetMs, match.Weight));
                }

                var preliminaryMedian = OffsetEstimator.WeightedMedian(preliminary);
                if (preliminaryMedian is double median)
                {
                    var mad = OffsetEstimator.WeightedMad(preliminary, median);
                    var cap = toleranceMs > 0 ? toleranceMs : 400;
                    var threshold = Math.Min(cap, Math.Max(MinAmbiguityToleranceMs, 2 * mad));
                    foreach (var (anchor, candidateIndices) in ambiguous)
                    {
                        var surviving = new List<int>();
                        foreach (var cueIndex in candidateIndices)
                        {
                            var offset = cues[cueIndex].StartMs - anchor.ReferenceAnchorMs;
                            if (Math.Abs(offset - median) <= threshold)
                            {
                                surviving.Add(cueIndex);
                            }
                        }

                        if (surviving.Count == 1)
                        {
                            var cueIndex = surviving[0];
                            var localMs = cues[cueIndex].StartMs;
                            accepted.Add(new AnchorMatch(
                                anchor,
                                cueIndex,
                                localMs,
                                localMs - anchor.ReferenceAnchorMs,
                                anchor.Weight * 0.6,
                                ResolvedFromAmbiguity: true));
                        }
                        else
                        {
                            ambiguousDropped++;
                        }
                    }
                }
                else
                {
                    ambiguousDropped += ambiguous.Count;
                }
            }
            else
            {
                ambiguousDropped += ambiguous.Count;
            }
        }

        // One cue index per anchor: keep the highest-weight match.
        var byCue = new Dictionary<int, AnchorMatch>();
        var duplicateCueDropped = 0;
        foreach (var match in accepted)
        {
            if (!byCue.TryGetValue(match.CueIndex, out var existing))
            {
                byCue[match.CueIndex] = match;
                continue;
            }

            if (match.Weight > existing.Weight
                || (match.Weight == existing.Weight
                    && match.Anchor.ReferenceAnchorMs < existing.Anchor.ReferenceAnchorMs))
            {
                byCue[match.CueIndex] = match;
            }

            duplicateCueDropped++;
        }

        // Chronological consistency in reference order: strictly increasing local times.
        var ordered = new List<AnchorMatch>(byCue.Values);
        ordered.Sort(static (a, b) =>
        {
            var byRef = a.Anchor.ReferenceAnchorMs.CompareTo(b.Anchor.ReferenceAnchorMs);
            if (byRef != 0)
            {
                return byRef;
            }

            var byCueIndex = a.CueIndex.CompareTo(b.CueIndex);
            return byCueIndex != 0 ? byCueIndex : a.LocalMs.CompareTo(b.LocalMs);
        });

        var final = new List<AnchorMatch>(ordered.Count);
        var chronologyDropped = 0;
        long previousLocal = long.MinValue;
        foreach (var match in ordered)
        {
            if (match.LocalMs <= previousLocal)
            {
                chronologyDropped++;
                continue;
            }

            final.Add(match);
            previousLocal = match.LocalMs;
        }

        return new AnchorMatchSet(
            final,
            anchors.Count,
            ambiguousDropped,
            chronologyDropped,
            duplicateCueDropped,
            prefixMatched,
            unmatched);
    }
}
