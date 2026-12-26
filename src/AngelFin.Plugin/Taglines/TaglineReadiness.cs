using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Session;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// Pure tagline readiness evaluation. Reuses the plugin's existing matching
/// path (<see cref="EditionMatchService.Decide"/> + <see cref="EditionMatchPredicate"/>)
/// — it does NOT reimplement the matcher: an item is ready only when the same
/// decision the playback coordinator makes is <see cref="MatchOutcome.Confirmed"/>.
/// </summary>
public static class TaglineReadiness
{
    /// <summary>
    /// Movie readiness: a loaded schema v1/v2 document for the movie's TMDB id
    /// whose edition runtime is within tolerance of the movie's runtime.
    /// </summary>
    public static bool IsMovieReady(TaglineItem movie, IReadOnlyList<FilterDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(movie);
        if (documents is null || documents.Count == 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(movie.TmdbId))
        {
            return false;
        }

        var snapshot = BuildSnapshot(movie);
        foreach (var document in documents)
        {
            if (document is null || EffectiveTimeline.IsSeriesDocument(document))
            {
                continue;
            }

            var decision = EditionMatchService.Decide(snapshot, document);
            if (decision.Outcome == MatchOutcome.Confirmed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Episode readiness: a loaded schema v3 series document carrying an episode
    /// block for the series/season/episode whose per-episode runtime matches
    /// (the coordinator's own series decision, <c>decision.Episode</c>).
    /// </summary>
    public static bool IsEpisodeReady(TaglineItem episode, IReadOnlyList<FilterDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(episode);
        if (documents is null || documents.Count == 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(episode.SeriesTmdbId)
            || episode.SeasonNumber is null
            || episode.EpisodeNumber is null)
        {
            return false;
        }

        var snapshot = BuildSnapshot(episode);
        foreach (var document in documents)
        {
            if (document is null || !EffectiveTimeline.IsSeriesDocument(document))
            {
                continue;
            }

            var decision = EditionMatchService.Decide(snapshot, document);
            if (decision.Outcome == MatchOutcome.Confirmed && decision.Episode is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Series readiness: a series item itself has no season/episode, so it is
    /// ready when at least one of its episodes is ready against a loaded v3
    /// series filter for that series.
    /// </summary>
    public static bool IsSeriesReady(
        TaglineItem series,
        IReadOnlyList<TaglineItem> episodes,
        IReadOnlyList<FilterDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (episodes is null || episodes.Count == 0 || documents is null || documents.Count == 0)
        {
            return false;
        }

        foreach (var episode in episodes)
        {
            if (episode is null)
            {
                continue;
            }

            if (IsEpisodeReady(episode, documents))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Build the playback-shaped <see cref="SessionSnapshot"/> for a tagline item
    /// through the existing mapper so both sides feed the matcher identically.
    /// </summary>
    public static SessionSnapshot BuildSnapshot(TaglineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var runtimeTicks = item.RuntimeMs is long runtimeMs && runtimeMs > 0
            ? runtimeMs * TimeSpan.TicksPerMillisecond
            : (long?)null;

        return SessionSnapshotMapper.FromEvent(
            SessionEventType.PlaybackStart,
            sessionId: "tagline:" + item.ItemGuid,
            userId: null,
            itemId: ParseItemGuid(item.ItemGuid),
            playSessionId: null,
            mediaSourceId: null,
            positionTicks: null,
            isPaused: null,
            audioStreamIndex: null,
            mediaStreams: null,
            observedAtUtc: DateTimeOffset.UtcNow,
            playedToCompletion: null,
            providerIds: item.ProviderIds,
            title: item.Title,
            productionYear: item.ProductionYear,
            runtimeTicks: runtimeTicks,
            seriesTmdbId: item.SeriesTmdbId,
            seasonNumber: item.SeasonNumber,
            episodeNumber: item.EpisodeNumber);
    }

    private static Guid ParseItemGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Guid.Empty;
        }

        var trimmed = value.Trim();
        if (Guid.TryParseExact(trimmed, "N", out var guid) || Guid.TryParse(trimmed, out guid))
        {
            return guid;
        }

        return Guid.Empty;
    }
}
