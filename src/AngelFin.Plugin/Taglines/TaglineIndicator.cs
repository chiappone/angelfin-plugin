using System;
using System.Collections.Generic;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// The client-visible "AngelFin filter ready" tagline indicator. For every
/// Jellyfin item whose loaded AngelFin filter would be enforced (the same
/// <c>MatchOutcome.Confirmed</c> decision the playback path makes), the item's
/// Tagline is replaced with <see cref="AppliedText"/> so clients' detail pages
/// (Moonfin uses DetailSection.tagline in every detail style; Jellyfin Web
/// renders Taglines[0]) show that a filter is ready for the title. The original
/// tagline is recorded in a plugin state file before the first write and
/// restored when the item stops being ready.
/// </summary>
public static class TaglineIndicator
{
    /// <summary>Exact user-visible indicator text (single line, plain text).</summary>
    public const string AppliedText = "AngelFin filter ready";
}

/// <summary>Which Jellyfin item shape an indicator evaluation is about.</summary>
public enum TaglineItemKind
{
    Movie,
    Series,
    Episode
}

/// <summary>
/// The Jellyfin-independent projection of one library item used to evaluate
/// tagline readiness (provider ids, runtime, episode coordinates, current
/// tagline). Built by the adapter from a live <c>BaseItem</c>.
/// </summary>
public sealed record TaglineItem
{
    /// <summary>Jellyfin item id in N format (the state-file key).</summary>
    public required string ItemGuid { get; init; }

    public required TaglineItemKind Kind { get; init; }

    public IReadOnlyDictionary<string, string> ProviderIds { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The item's own TMDB provider id, when present.</summary>
    public string? TmdbId => TryGetProviderId(ProviderIds, "Tmdb");

    /// <summary>IMDb provider id, when present.</summary>
    public string? ImdbId => TryGetProviderId(ProviderIds, "Imdb");

    /// <summary>Series TMDB id for episode items (resolved from the series item).</summary>
    public string? SeriesTmdbId { get; init; }

    public int? SeasonNumber { get; init; }

    public int? EpisodeNumber { get; init; }

    /// <summary>Runtime in milliseconds (Jellyfin RunTimeTicks / 10,000), when known.</summary>
    public long? RuntimeMs { get; init; }

    public string? Title { get; init; }

    public int? ProductionYear { get; init; }

    /// <summary>The item's current tagline as stored in Jellyfin (may be null/empty).</summary>
    public string? Tagline { get; init; }

    /// <summary>Case-insensitive provider-id lookup.</summary>
    public static string? TryGetProviderId(IEnumerable<KeyValuePair<string, string>>? ids, string key)
    {
        if (ids is null)
        {
            return null;
        }

        foreach (var pair in ids)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value.Trim();
            }
        }

        return null;
    }
}

/// <summary>A series item together with its live episodes (for series readiness).</summary>
public sealed record TaglineSeriesCandidate(TaglineItem Series, IReadOnlyList<TaglineItem> Episodes);

/// <summary>
/// Item access the tagline indicator needs. The production implementation is
/// the Jellyfin adapter; tests use an in-memory fake. Candidate lookups are
/// filter-scoped (by TMDB id set) so the reconcile pass never scans the whole
/// library.
/// </summary>
public interface ITaglineLibrary
{
    /// <summary>Live movie items whose TMDB id is in <paramref name="tmdbIds"/>.</summary>
    IReadOnlyList<TaglineItem> GetMovieCandidates(IReadOnlyCollection<long> tmdbIds);

    /// <summary>
    /// Live series items plus their episodes for series whose TMDB id is in
    /// <paramref name="tmdbIds"/>.
    /// </summary>
    IReadOnlyList<TaglineSeriesCandidate> GetSeriesCandidates(IReadOnlyCollection<long> tmdbIds);

    /// <summary>Live episodes of one series (empty when the series has none).</summary>
    IReadOnlyList<TaglineItem> GetEpisodesOfSeries(string seriesItemGuid);

    /// <summary>Load one live item by its N-format guid (null when deleted/unknown).</summary>
    TaglineItem? GetItem(string itemGuid);

    /// <summary>
    /// Describe a live Jellyfin item that is already in hand (metadata-refresh
    /// path) without loading it again.
    /// </summary>
    TaglineItem? Describe(MediaBrowser.Controller.Entities.BaseItem item);

    /// <summary>Persist a new tagline on the live item; false on any failure.</summary>
    bool UpdateTagline(string itemGuid, string? tagline);
}

/// <summary>Counts of one reconcile pass (also logged as a single summary line).</summary>
public sealed record TaglineReconcileSummary(
    int Applied = 0,
    int Restored = 0,
    int Unchanged = 0,
    int Skipped = 0,
    int Ready = 0,
    int Documents = 0,
    bool SkippedRun = false)
{
    /// <summary>The filter directory was unset/uninitialized (or loading failed) — no action taken.</summary>
    public static TaglineReconcileSummary Skip(int documents = 0) =>
        new(Documents: documents, SkippedRun: true);
}
