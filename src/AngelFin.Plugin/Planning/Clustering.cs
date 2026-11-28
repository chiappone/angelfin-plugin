namespace AngelFin.Plugin.Planning;

/// <summary>
/// A normalized skip interval on the playback timeline (milliseconds).
/// Produced by the PLG-015 preference compiler (spec §4) and consumed by the
/// PLG-013 skip execution engine.
/// </summary>
public sealed record SkipInterval(long StartMs, long EndMs, string Category);

/// <summary>
/// Scene clustering (PLG-016, spec §4): merges same-category skip intervals
/// whose gap is at most <c>clusterSkipGapMs</c> (default 60,000 ms — the value
/// validated live on Wuthering Heights across 15s/30s/60s experiments) into a
/// single contiguous skip block spanning from the first interval's start to
/// the last interval's end.
///
/// Rules (verified live with the user):
/// - SAME-CATEGORY ONLY: sexNudity merges with sexNudity, violence with
///   violence. Language/mute entries NEVER merge into scene skips.
/// - A gap of exactly the tolerance merges; a gap larger than the tolerance
///   does not.
/// - Passing <paramref name="gapMs"/> &lt;= 0 disables clustering entirely
///   (the input is returned unchanged, still sorted).
///
/// Pipeline position (spec §4): clustering runs on the compiled plan's skip
/// intervals AFTER preference filtering (PLG-015 compiler output) and BEFORE
/// cap enforcement (single-interval / total-duration limits). Integration for
/// the PLG-015 compile-engine owner is a one-liner, e.g.:
/// <code>
/// plan.SkipIntervals = Clustering.Cluster(plan.SkipIntervals, prefs.ClusterSkipGapMs);
/// </code>
/// This file intentionally does not modify PLG-015's sources.
/// </summary>
public static class Clustering
{
    /// <summary>Default cluster gap preference (spec §4, live-validated).</summary>
    public const long DefaultClusterSkipGapMs = 60_000;

    /// <summary>
    /// Merge same-category skip intervals separated by a gap of at most
    /// <paramref name="gapMs"/> into contiguous blocks. Input need not be
    /// sorted; the output is sorted by start time. Touching intervals (gap 0)
    /// merge whenever clustering is enabled.
    /// </summary>
    public static IReadOnlyList<SkipInterval> Cluster(IEnumerable<SkipInterval> skips, long gapMs = DefaultClusterSkipGapMs)
    {
        ArgumentNullException.ThrowIfNull(skips);

        var sorted = skips.OrderBy(s => s.StartMs).ToList();
        if (gapMs <= 0 || sorted.Count < 2)
        {
            return sorted;
        }

        var result = new List<SkipInterval>(sorted.Count);
        var current = sorted[0];
        for (var i = 1; i < sorted.Count; i++)
        {
            var next = sorted[i];
            // Same category only; gap measured end-of-current to start-of-next.
            // Language/mute entries NEVER merge into scene skips (user-corrected
            // in live testing): language intervals always pass through untouched.
            var languageCurrent = IsLanguageEntry(current);
            var languageNext = IsLanguageEntry(next);
            if (!languageCurrent && !languageNext
                && string.Equals(current.Category, next.Category, StringComparison.Ordinal)
                && next.StartMs - current.EndMs <= gapMs)
            {
                // Extend the block; keep the later end (overlaps are already
                // normalized upstream, but this keeps the merge total-order safe).
                var endMs = next.EndMs > current.EndMs ? next.EndMs : current.EndMs;
                current = new SkipInterval(current.StartMs, endMs, current.Category);
            }
            else
            {
                result.Add(current);
                current = next;
            }
        }

        result.Add(current);
        return result;
    }

    /// <summary>
    /// Language/dialogue entries are exempt from scene clustering: they carry
    /// per-audio-track semantics and must never be folded into visual scene
    /// skip blocks (spec §3.3, user-corrected in live testing).
    /// </summary>
    private static bool IsLanguageEntry(SkipInterval skip) =>
        string.Equals(skip.Category, "language", StringComparison.OrdinalIgnoreCase);
}
