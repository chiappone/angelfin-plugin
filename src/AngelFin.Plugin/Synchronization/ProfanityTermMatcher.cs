using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Result of <see cref="ProfanityTermMatcher.Match"/> (same counters as <see cref="AnchorMatchSet"/> plus term diagnostics).</summary>
public sealed record TermMatchResult(
    IReadOnlyList<AnchorMatch> Matched,
    int TotalAnchors,
    int AmbiguousDropped,
    int ChronologyDropped,
    int DuplicateCueDropped,
    int PeakSupport,
    int SecondPeakSupport,
    double PeakRatio,
    long SearchRangeMs,
    string PassUsed,
    int ResolvedTokens,
    int UnresolvedTokens)
{
    public static TermMatchResult Empty(int totalAnchors, long searchRangeMs) => new(
        Array.Empty<AnchorMatch>(),
        totalAnchors,
        0,
        0,
        0,
        0,
        0,
        0,
        searchRangeMs,
        "exact",
        0,
        0);
}

/// <summary>
/// Wave 6 pure profanity-term matcher for imported/JCF filters whose language
/// entries carry masked profanity-term labels (e.g. <c>G*d</c>, <c>Sh*t</c>).
///
/// Algorithm:
/// 1. Each term anchor's masked label compiles to a case-insensitive whole-word
///    pattern: resolved tokens use exact canonical candidates (from
///    <see cref="MaskedTokenResolver"/>); unresolved tokens use one <c>[a-z]</c>
///    per mask character. A flexible <c>{k-1,k,k+1}</c> fallback pass runs only
///    when the exact pass yields no peak.
/// 2. Candidate offsets are <c>cue.StartMs − anchor.ReferenceAnchorMs</c> kept
///    inside ±<c>TermAnchorSearchRangeMs</c> (cap 400 cues per anchor).
/// 3. Consensus histogram over 100 ms bins with ±1-bin smoothing; peak support
///    counts DISTINCT anchors (never candidate pairs). Requires peak support ≥
///    <c>MinMatchedAnchors</c> and ≥ 1.5 × second-peak support (best bin outside
///    ±500 ms of the peak centre).
/// 4. The inlier offsets within ±200 ms of the peak bin centre give a median
///    refined offset. Each anchor picks its candidate cue closest to the refined
///    offset within <c>max(200 ms, 2 × MinInlierToleranceMs)</c>; one cue per
///    anchor (heavier / earlier anchor wins a shared cue) and strictly
///    increasing local times in reference order are enforced.
///
/// Never throws; deterministic; no cue text retained in diagnostics.
/// </summary>
public static class ProfanityTermMatcher
{
    private const long BinMs = 100;
    private const long RefineWindowMs = 200;
    private const long SecondPeakExclusionMs = 500;
    private const int MaxCuesPerAnchor = 400;

    public static TermMatchResult Match(
        IReadOnlyList<AnchorCandidate>? termAnchors,
        IReadOnlyList<SubtitleCue>? cues,
        long? runtimeMs,
        SynchronizationSettings? settings)
    {
        settings ??= new SynchronizationSettings().Clamp();
        var searchRange = Math.Clamp(settings.TermAnchorSearchRangeMs, 10_000, 600_000);
        var anchors = termAnchors ?? Array.Empty<AnchorCandidate>();
        if (anchors.Count == 0 || cues is not { Count: > 0 })
        {
            return TermMatchResult.Empty(anchors.Count, searchRange);
        }

        try
        {
            var (resolvedTokens, unresolvedTokens) = CountTokens(anchors);

            var exact = FindCandidates(anchors, cues, searchRange, flexible: false);
            var exactPeak = EvaluatePeak(exact, settings.MinMatchedAnchors);
            if (exactPeak is not null)
            {
                return BuildResult(
                    anchors, cues, exact, exactPeak, settings, searchRange,
                    "exact", resolvedTokens, unresolvedTokens);
            }

            // Real imported/JCF labels are coarse (profanity word inside a
            // subtitle line, 1-6 s mute windows), so cue-start offsets jitter
            // by seconds. When the strict 100 ms histogram finds no peak, try
            // a windowed distinct-anchor cluster (radius max(250 ms, 2 ×
            // minInlierToleranceMs)) that still enforces the same minimum
            // support and 1.5x peak ratio against raw 100 ms bins outside
            // ±500 ms.
            var clusterExact = EvaluateClusterPeak(exact, settings);
            if (clusterExact is not null)
            {
                return BuildResult(
                    anchors, cues, exact, clusterExact, settings, searchRange,
                    "cluster-exact", resolvedTokens, unresolvedTokens);
            }

            var flexible = FindCandidates(anchors, cues, searchRange, flexible: true);
            var flexiblePeak = EvaluatePeak(flexible, settings.MinMatchedAnchors);
            if (flexiblePeak is not null)
            {
                return BuildResult(
                    anchors, cues, flexible, flexiblePeak, settings, searchRange,
                    "flexible", resolvedTokens, unresolvedTokens);
            }

            var clusterFlexible = EvaluateClusterPeak(flexible, settings);
            if (clusterFlexible is not null)
            {
                return BuildResult(
                    anchors, cues, flexible, clusterFlexible, settings, searchRange,
                    "cluster-flexible", resolvedTokens, unresolvedTokens);
            }

            var failed = EvaluatePeakDiagnostics(exact, settings.MinMatchedAnchors);
            return new TermMatchResult(
                Array.Empty<AnchorMatch>(),
                anchors.Count,
                0,
                0,
                0,
                failed.PeakSupport,
                failed.SecondPeakSupport,
                failed.PeakRatio,
                searchRange,
                "exact",
                resolvedTokens,
                unresolvedTokens);
        }
        catch
        {
            return TermMatchResult.Empty(anchors.Count, searchRange);
        }
    }

    private static (int Resolved, int Unresolved) CountTokens(IReadOnlyList<AnchorCandidate> anchors)
    {
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in anchors)
        {
            if (anchor is null || string.IsNullOrWhiteSpace(anchor.MatchForm))
            {
                continue;
            }

            foreach (var part in anchor.MatchForm.Split(
                (char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = part.Trim().Trim('\'', '’', '"', '.', ',', '!', '?', ';', ':', '(', ')', '[', ']')
                    .ToLowerInvariant();
                if (token.Length > 0)
                {
                    distinct.Add(token);
                }
            }
        }

        var resolved = 0;
        var unresolved = 0;
        foreach (var token in distinct)
        {
            if (MaskedTokenResolver.Resolve(token).Count > 0 || !MaskedTokenResolver.IsMasked(token))
            {
                resolved++;
            }
            else
            {
                unresolved++;
            }
        }

        return (resolved, unresolved);
    }

    private static List<(int AnchorIndex, int CueIndex, long OffsetMs)> FindCandidates(
        IReadOnlyList<AnchorCandidate> anchors,
        IReadOnlyList<SubtitleCue> cues,
        long searchRange,
        bool flexible)
    {
        var cueCanonical = new string?[cues.Count];
        for (var i = 0; i < cues.Count; i++)
        {
            cueCanonical[i] = cues[i] is null ? null : TextNormalizer.Normalize(cues[i]!.Text);
        }

        var candidates = new List<(int AnchorIndex, int CueIndex, long OffsetMs)>();
        for (var anchorIndex = 0; anchorIndex < anchors.Count; anchorIndex++)
        {
            var anchor = anchors[anchorIndex];
            if (anchor is null || string.IsNullOrWhiteSpace(anchor.MatchForm))
            {
                continue;
            }

            var pattern = BuildAnchorPattern(anchor.MatchForm, flexible);
            if (pattern.Length == 0)
            {
                continue;
            }

            var regex = new Regex(pattern, RegexOptions.CultureInvariant);
            var low = anchor.ReferenceAnchorMs - searchRange;
            var high = anchor.ReferenceAnchorMs + searchRange;
            var added = 0;
            for (var cueIndex = 0; cueIndex < cues.Count; cueIndex++)
            {
                var cue = cues[cueIndex];
                var canonical = cueCanonical[cueIndex];
                if (cue is null || string.IsNullOrEmpty(canonical))
                {
                    continue;
                }

                if (cue.StartMs < low || cue.StartMs > high)
                {
                    continue;
                }

                if (!regex.IsMatch(canonical))
                {
                    continue;
                }

                candidates.Add((anchorIndex, cueIndex, cue.StartMs - anchor.ReferenceAnchorMs));
                added++;
                if (added >= MaxCuesPerAnchor)
                {
                    break;
                }
            }
        }

        return candidates;
    }

    private static string BuildAnchorPattern(string maskedForm, bool flexible)
    {
        var parts = maskedForm.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder("(?<![a-z0-9])");
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                builder.Append("\\s+");
            }

            var part = parts[i];
            string tokenPattern;
            if (flexible)
            {
                tokenPattern = MaskedTokenResolver.BuildMaskPattern(part, flexibleRuns: true);
            }
            else
            {
                tokenPattern = MaskedTokenResolver.BuildTokenPattern(part, flexibleRuns: false);
            }

            if (string.IsNullOrEmpty(tokenPattern))
            {
                return string.Empty;
            }

            builder.Append(tokenPattern);
        }

        builder.Append("(?![a-z0-9])");
        return builder.ToString();
    }

    private sealed record PeakInfo(
        long PeakCentreMs,
        int PeakSupport,
        int SecondPeakSupport,
        double PeakRatio);

    private static PeakInfo? EvaluateClusterPeak(
        IReadOnlyList<(int AnchorIndex, int CueIndex, long OffsetMs)> candidates,
        SynchronizationSettings settings)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var radius = Math.Max(250, 2 * settings.MinInlierToleranceMs);
        var centres = new SortedSet<long>();
        foreach (var candidate in candidates)
        {
            centres.Add(candidate.OffsetMs);
        }

        var bestCentre = 0L;
        var bestSupport = -1;
        var bestAbs = long.MaxValue;
        foreach (var centre in centres)
        {
            var support = DistinctAnchorsInWindow(candidates, centre, radius);
            var abs = Math.Abs(centre);
            if (support > bestSupport
                || (support == bestSupport
                    && (abs < bestAbs || (abs == bestAbs && centre < bestCentre))))
            {
                bestCentre = centre;
                bestSupport = support;
                bestAbs = abs;
            }
        }

        if (bestSupport < settings.MinMatchedAnchors)
        {
            return null;
        }

        // Second peak: best raw 100 ms bin outside ±500 ms of the cluster centre.
        var rawBins = new Dictionary<long, HashSet<int>>();
        foreach (var candidate in candidates)
        {
            var bin = FloorDiv(candidate.OffsetMs, BinMs);
            if (!rawBins.TryGetValue(bin, out var set))
            {
                set = new HashSet<int>();
                rawBins[bin] = set;
            }

            set.Add(candidate.AnchorIndex);
        }

        var secondSupport = 0;
        foreach (var pair in rawBins)
        {
            var centre = pair.Key * BinMs + BinMs / 2;
            if (Math.Abs(centre - bestCentre) <= SecondPeakExclusionMs)
            {
                continue;
            }

            if (pair.Value.Count > secondSupport)
            {
                secondSupport = pair.Value.Count;
            }
        }

        if (bestSupport * 2 < secondSupport * 3)
        {
            return null;
        }

        var ratio = secondSupport == 0
            ? bestSupport
            : bestSupport / (double)secondSupport;
        return new PeakInfo(
            bestCentre,
            bestSupport,
            secondSupport,
            Math.Round(ratio, 4));
    }

    private static int DistinctAnchorsInWindow(
        IReadOnlyList<(int AnchorIndex, int CueIndex, long OffsetMs)> candidates,
        long centre,
        long radius)
    {
        var anchors = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            if (Math.Abs(candidate.OffsetMs - centre) <= radius)
            {
                anchors.Add(candidate.AnchorIndex);
            }
        }

        return anchors.Count;
    }

    private static PeakInfo? EvaluatePeak(
        IReadOnlyList<(int AnchorIndex, int CueIndex, long OffsetMs)> candidates,
        int minMatchedAnchors)
    {
        var diagnostics = EvaluatePeakDiagnostics(candidates, minMatchedAnchors);
        if (diagnostics.PeakSupport <= 0
            || diagnostics.PeakSupport < minMatchedAnchors
            || diagnostics.PeakSupport * 2 < diagnostics.SecondPeakSupport * 3)
        {
            return null;
        }

        return new PeakInfo(
            diagnostics.PeakCentreMs,
            diagnostics.PeakSupport,
            diagnostics.SecondPeakSupport,
            diagnostics.PeakRatio);
    }

    private static PeakInfo EvaluatePeakDiagnostics(
        IReadOnlyList<(int AnchorIndex, int CueIndex, long OffsetMs)> candidates,
        int minMatchedAnchors)
    {
        if (candidates.Count == 0)
        {
            return new PeakInfo(0, 0, 0, 0);
        }

        var binAnchors = new Dictionary<long, HashSet<int>>();
        foreach (var candidate in candidates)
        {
            var bin = FloorDiv(candidate.OffsetMs, BinMs);
            if (!binAnchors.TryGetValue(bin, out var set))
            {
                set = new HashSet<int>();
                binAnchors[bin] = set;
            }

            set.Add(candidate.AnchorIndex);
        }

        var bins = new List<long>(binAnchors.Keys);
        bins.Sort();

        var bestBin = 0L;
        var bestSupport = -1;
        var bestAbsCentre = long.MaxValue;
        foreach (var bin in bins)
        {
            var support = SmoothedSupport(binAnchors, bin);
            var centre = bin * BinMs + BinMs / 2;
            var absCentre = Math.Abs(centre);
            if (support > bestSupport
                || (support == bestSupport
                    && (absCentre < bestAbsCentre || (absCentre == bestAbsCentre && bin < bestBin))))
            {
                bestBin = bin;
                bestSupport = support;
                bestAbsCentre = absCentre;
            }
        }

        if (bestSupport < 0)
        {
            return new PeakInfo(0, 0, 0, 0);
        }

        var peakCentre = bestBin * BinMs + BinMs / 2;
        var secondSupport = 0;
        foreach (var bin in bins)
        {
            var centre = bin * BinMs + BinMs / 2;
            if (Math.Abs(centre - peakCentre) <= SecondPeakExclusionMs)
            {
                continue;
            }

            var support = SmoothedSupport(binAnchors, bin);
            if (support > secondSupport)
            {
                secondSupport = support;
            }
        }

        var ratio = secondSupport == 0
            ? bestSupport
            : bestSupport / (double)secondSupport;
        return new PeakInfo(peakCentre, bestSupport, secondSupport, Math.Round(ratio, 4));
    }

    private static int SmoothedSupport(Dictionary<long, HashSet<int>> binAnchors, long bin)
    {
        var union = new HashSet<int>();
        for (var delta = -1; delta <= 1; delta++)
        {
            if (binAnchors.TryGetValue(bin + delta, out var set))
            {
                foreach (var anchorIndex in set)
                {
                    union.Add(anchorIndex);
                }
            }
        }

        return union.Count;
    }

    private static TermMatchResult BuildResult(
        IReadOnlyList<AnchorCandidate> anchors,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<(int AnchorIndex, int CueIndex, long OffsetMs)> candidates,
        PeakInfo peak,
        SynchronizationSettings settings,
        long searchRange,
        string passUsed,
        int resolvedTokens,
        int unresolvedTokens)
    {
        var peakCentre = peak.PeakCentreMs;
        var inlierOffsets = new List<long>();
        foreach (var candidate in candidates)
        {
            if (Math.Abs(candidate.OffsetMs - peakCentre) <= RefineWindowMs)
            {
                inlierOffsets.Add(candidate.OffsetMs);
            }
        }

        if (inlierOffsets.Count == 0)
        {
            return new TermMatchResult(
                Array.Empty<AnchorMatch>(),
                anchors.Count,
                0,
                0,
                0,
                peak.PeakSupport,
                peak.SecondPeakSupport,
                peak.PeakRatio,
                searchRange,
                passUsed,
                resolvedTokens,
                unresolvedTokens);
        }

        inlierOffsets.Sort();
        var refinedOffset = Median(inlierOffsets);
        var tolerance = Math.Max(200, 2 * settings.MinInlierToleranceMs);

        var order = new int[anchors.Count];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) =>
        {
            var byRef = anchors[a].ReferenceAnchorMs.CompareTo(anchors[b].ReferenceAnchorMs);
            return byRef != 0 ? byRef : a.CompareTo(b);
        });

        var bestByAnchor = new Dictionary<int, (int CueIndex, long OffsetMs, long Distance)>();
        foreach (var candidate in candidates)
        {
            var distance = Math.Abs(candidate.OffsetMs - refinedOffset);
            if (distance > tolerance)
            {
                continue;
            }

            if (!bestByAnchor.TryGetValue(candidate.AnchorIndex, out var existing)
                || distance < existing.Distance
                || (distance == existing.Distance && candidate.CueIndex < existing.CueIndex))
            {
                bestByAnchor[candidate.AnchorIndex] = (candidate.CueIndex, candidate.OffsetMs, distance);
            }
        }

        var provisional = new List<AnchorMatch>(bestByAnchor.Count);
        var ambiguousDropped = 0;
        foreach (var anchorIndex in order)
        {
            if (!bestByAnchor.TryGetValue(anchorIndex, out var choice))
            {
                continue;
            }

            var anchor = anchors[anchorIndex];
            var cue = cues[choice.CueIndex];
            provisional.Add(new AnchorMatch(
                anchor,
                choice.CueIndex,
                cue.StartMs,
                choice.OffsetMs,
                anchor.Weight,
                ResolvedFromAmbiguity: false));
        }

        // One cue per anchor: a shared cue keeps the heavier (then earlier) anchor.
        var byCue = new Dictionary<int, AnchorMatch>();
        var duplicateCueDropped = 0;
        foreach (var match in provisional)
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

        return new TermMatchResult(
            final,
            anchors.Count,
            ambiguousDropped,
            chronologyDropped,
            duplicateCueDropped,
            peak.PeakSupport,
            peak.SecondPeakSupport,
            peak.PeakRatio,
            searchRange,
            passUsed,
            resolvedTokens,
            unresolvedTokens);
    }

    private static long Median(IReadOnlyList<long> sorted)
    {
        var middle = sorted.Count / 2;
        if (sorted.Count % 2 == 1)
        {
            return sorted[middle];
        }

        return (long)Math.Round(
            (sorted[middle - 1] + (double)sorted[middle]) / 2.0,
            MidpointRounding.AwayFromZero);
    }

    private static long FloorDiv(long value, long divisor) =>
        value >= 0 ? value / divisor : -((-value + divisor - 1) / divisor);
}