using System;
using System.Collections.Generic;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Session;
using Xunit;

namespace AngelFin.Plugin.Tests.Matching;

/// <summary>
/// Series-document edition matching (series filters contract §2.4): series TMDB
/// id + episode coordinates + episode edition runtime in the predicate, plus
/// accepted-binding revalidation against the episode edition runtime.
/// </summary>
public class SeriesEditionMatchServiceTests
{
    private const long EpisodeRuntimeMs = 3_480_000;
    private const string FilterId = "flt_breaking-bad_2008";
    private const string RevisionId = "rev-1";

    private static readonly Guid ItemId = Guid.NewGuid();

    private static FilterDocument SeriesDocument(long? workTmdbId = 1396, long ep1RuntimeMs = EpisodeRuntimeMs) => new()
    {
        SchemaVersion = 3,
        FilterId = FilterId,
        RevisionId = RevisionId,
        Work = new WorkInfo { TmdbId = workTmdbId, Title = "Breaking Bad", Year = 2008, MediaType = "series" },
        Episodes = new List<FilterEpisode>
        {
            new()
            {
                SeasonNumber = 1,
                EpisodeNumber = 1,
                EpisodeTitle = "Pilot",
                EpisodeTmdbId = 62085,
                Edition = new EditionInfo { Name = "theatrical", RuntimeMs = ep1RuntimeMs },
                Entries = new List<FilterEntry>
                {
                    new() { StartMs = 1000, EndMs = 2000, RecommendedAction = "skip", Category = "violence", Severity = 2 }
                }
            },
            new()
            {
                SeasonNumber = 1,
                EpisodeNumber = 2,
                Edition = new EditionInfo { Name = "theatrical", RuntimeMs = 3_000_000 },
                Entries = new List<FilterEntry>()
            }
        }
    };

    private static SessionSnapshot Snapshot(
        string? seriesTmdbId = "1396",
        int? seasonNumber = 1,
        int? episodeNumber = 1,
        long? runtimeMs = EpisodeRuntimeMs,
        string? tmdbId = "62085") => new()
    {
        EventType = SessionEventType.PlaybackStart,
        SessionId = "sess-series",
        ItemId = ItemId,
        ObservedAtUtc = DateTimeOffset.UtcNow,
        RuntimeMs = runtimeMs,
        TmdbId = tmdbId,
        Title = "Pilot",
        SeriesTmdbId = seriesTmdbId,
        SeasonNumber = seasonNumber,
        EpisodeNumber = episodeNumber
    };

    private static EditionBinding Binding(long? editionRuntimeMs = EpisodeRuntimeMs, long? itemRuntimeMs = EpisodeRuntimeMs) => new()
    {
        ItemGuid = ItemId,
        MediaSourceId = string.Empty,
        FilterId = FilterId,
        RevisionId = RevisionId,
        MatchOutcome = MatchOutcome.Unconfirmed,
        BoundAtUtc = DateTimeOffset.UtcNow,
        Edition = new EditionDetails
        {
            RuntimeMs = editionRuntimeMs,
            ItemRuntimeMs = itemRuntimeMs,
            Label = "theatrical",
            TmdbId = "1396"
        }
    };

    // ---- confirmed ----

    [Fact]
    public void SeriesConfirmed_WhenIdEpisodeAndRuntimeMatch()
    {
        var decision = EditionMatchService.Decide(Snapshot(), SeriesDocument());

        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.False(decision.FromAcceptedBinding);
        Assert.NotNull(decision.Episode);
        Assert.Equal(1, decision.Episode!.SeasonNumber);
        Assert.Equal(1, decision.Episode.EpisodeNumber);
        Assert.Equal("Pilot", decision.Episode.EpisodeTitle);
        Assert.Contains("series tmdb + S01E01 + runtime confirmed", decision.Reason);
        Assert.Contains("Δ0 ms", decision.Reason);
    }

    [Fact]
    public void SeriesConfirmed_AtRuntimeToleranceBoundary()
    {
        var within = EditionMatchService.Decide(
            Snapshot(runtimeMs: EpisodeRuntimeMs + 60_000), SeriesDocument());
        Assert.Equal(MatchOutcome.Confirmed, within.Outcome);
        Assert.True(within.EnforceAllowed);

        var beyond = EditionMatchService.Decide(
            Snapshot(runtimeMs: EpisodeRuntimeMs + 61_000), SeriesDocument());
        Assert.Equal(MatchOutcome.Unconfirmed, beyond.Outcome);
        Assert.False(beyond.EnforceAllowed);
    }

    // ---- unconfirmed + binding revalidation ----

    [Fact]
    public void SeriesRuntimeMismatch_IsUnconfirmed_ReportOnly_WithoutBinding()
    {
        var decision = EditionMatchService.Decide(
            Snapshot(runtimeMs: EpisodeRuntimeMs + 120_000), SeriesDocument());

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.False(decision.FromAcceptedBinding);
        Assert.NotNull(decision.Episode);
        Assert.Contains($"runtime mismatch (item {EpisodeRuntimeMs + 120_000} ms vs episode {EpisodeRuntimeMs} ms, Δ120000 ms > 60000 ms)", decision.Reason);
        Assert.Contains("no accepted binding", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMismatch_WithValidAcceptedBinding_IsEnforced()
    {
        var snapshot = Snapshot(runtimeMs: EpisodeRuntimeMs + 120_000);
        var binding = Binding(editionRuntimeMs: EpisodeRuntimeMs, itemRuntimeMs: EpisodeRuntimeMs + 120_000);

        var decision = EditionMatchService.Decide(snapshot, SeriesDocument(), binding);

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.True(decision.FromAcceptedBinding);
        Assert.Same(binding, decision.Binding);
        Assert.NotNull(decision.Episode);
        Assert.Contains($"enforced via accepted binding {FilterId}", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMismatch_StaleBinding_WhenEditionRuntimeChanged()
    {
        var snapshot = Snapshot(runtimeMs: EpisodeRuntimeMs + 120_000);
        // Bound against a different episode edition runtime (document changed since bind).
        var binding = Binding(editionRuntimeMs: EpisodeRuntimeMs - 120_000, itemRuntimeMs: EpisodeRuntimeMs + 120_000);

        var decision = EditionMatchService.Decide(snapshot, SeriesDocument(), binding);

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.False(decision.FromAcceptedBinding);
        Assert.Same(binding, decision.Binding);
        Assert.Contains("accepted binding is STALE (edition/file changed since bind)", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMismatch_StaleBinding_WhenPlayingFileChanged()
    {
        var binding = Binding(editionRuntimeMs: EpisodeRuntimeMs, itemRuntimeMs: EpisodeRuntimeMs + 120_000);
        var snapshot = Snapshot(runtimeMs: EpisodeRuntimeMs + 600_000);

        var decision = EditionMatchService.Decide(snapshot, SeriesDocument(), binding);

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.Contains("accepted binding is STALE (edition/file changed since bind)", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMismatch_StaleBinding_WhenRevisionChanged()
    {
        var snapshot = Snapshot(runtimeMs: EpisodeRuntimeMs + 120_000);
        var binding = Binding(editionRuntimeMs: EpisodeRuntimeMs, itemRuntimeMs: EpisodeRuntimeMs + 120_000) with
        {
            RevisionId = "rev-old"
        };

        var decision = EditionMatchService.Decide(snapshot, SeriesDocument(), binding);

        Assert.False(decision.EnforceAllowed);
        Assert.Contains("STALE", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMissingOnItem_IsUnconfirmed_ReportOnly()
    {
        var decision = EditionMatchService.Decide(
            Snapshot(runtimeMs: null), SeriesDocument());

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.NotNull(decision.Episode);
        Assert.Contains("runtime missing on item", decision.Reason);
        Assert.Contains("no accepted binding", decision.Reason);
    }

    [Fact]
    public void SeriesRuntimeMissingOnEpisodeEdition_IsUnconfirmed_ReportOnly()
    {
        var decision = EditionMatchService.Decide(
            Snapshot(), SeriesDocument(ep1RuntimeMs: 0));

        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.Contains("runtime missing on filter episode edition", decision.Reason);
    }

    // ---- incompatible outcomes ----

    [Fact]
    public void SeriesFilterWithoutWorkTmdbId_IsIncompatible()
    {
        var decision = EditionMatchService.Decide(Snapshot(), SeriesDocument(workTmdbId: null));

        Assert.Equal(MatchOutcome.Incompatible, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.Equal("series filter has no work.tmdbId", decision.Reason);
    }

    [Fact]
    public void EpisodeWithoutSeriesTmdbId_IsIncompatible()
    {
        var nullId = EditionMatchService.Decide(Snapshot(seriesTmdbId: null), SeriesDocument());
        Assert.Equal(MatchOutcome.Incompatible, nullId.Outcome);
        Assert.False(nullId.EnforceAllowed);
        Assert.Equal("no series TMDB id on episode (SeriesProviderIds.Tmdb missing)", nullId.Reason);

        var blankId = EditionMatchService.Decide(Snapshot(seriesTmdbId: "  "), SeriesDocument());
        Assert.Equal(MatchOutcome.Incompatible, blankId.Outcome);
        Assert.Equal("no series TMDB id on episode (SeriesProviderIds.Tmdb missing)", blankId.Reason);
    }

    [Fact]
    public void SeriesTmdbIdMismatch_IsIncompatible()
    {
        var decision = EditionMatchService.Decide(Snapshot(seriesTmdbId: "999"), SeriesDocument());

        Assert.Equal(MatchOutcome.Incompatible, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.Equal("series TMDB id mismatch (item 999 vs filter 1396)", decision.Reason);
    }

    [Fact]
    public void MissingEpisodeCoordinates_IsIncompatible()
    {
        var noSeason = EditionMatchService.Decide(
            Snapshot(seasonNumber: null), SeriesDocument());
        Assert.Equal(MatchOutcome.Incompatible, noSeason.Outcome);
        Assert.Equal("episode coordinates missing (season/episode number)", noSeason.Reason);

        var noEpisode = EditionMatchService.Decide(
            Snapshot(episodeNumber: null), SeriesDocument());
        Assert.Equal(MatchOutcome.Incompatible, noEpisode.Outcome);
        Assert.Equal("episode coordinates missing (season/episode number)", noEpisode.Reason);
    }

    [Fact]
    public void EpisodeNotCovered_IsIncompatible()
    {
        var decision = EditionMatchService.Decide(
            Snapshot(seasonNumber: 1, episodeNumber: 3), SeriesDocument());

        Assert.Equal(MatchOutcome.Incompatible, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
        Assert.Equal("episode S01E03 is not covered by this series filter", decision.Reason);
    }

    [Fact]
    public void SecondEpisode_MatchesItsOwnEpisodeBlock()
    {
        var decision = EditionMatchService.Decide(
            Snapshot(seasonNumber: 1, episodeNumber: 2, runtimeMs: 3_000_000), SeriesDocument());

        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.Equal(2, decision.Episode!.EpisodeNumber);
        Assert.Contains("S01E02", decision.Reason);
    }

    [Fact]
    public void SeriesNeverFallsBackToTitleYear()
    {
        // Item has no series TMDB id but a matching title/year: still Incompatible.
        var snapshot = Snapshot(seriesTmdbId: null) with { Title = "Breaking Bad", ProductionYear = 2008 };
        var decision = EditionMatchService.Decide(snapshot, SeriesDocument());

        Assert.Equal(MatchOutcome.Incompatible, decision.Outcome);
        Assert.False(decision.LowConfidenceResolution);
    }

    // ---- movie path unchanged ----

    [Fact]
    public void MovieDocument_DecisionHasNoEpisode()
    {
        var movieDoc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt_movie",
            Work = new WorkInfo { TmdbId = 12345, Title = "Test Movie", MediaType = "movie" },
            Edition = new EditionInfo { Name = "theatrical", RuntimeMs = 7_200_000 }
        };
        var movieSnapshot = Snapshot(seriesTmdbId: null, seasonNumber: null, episodeNumber: null, runtimeMs: 7_200_000, tmdbId: "12345");

        var decision = EditionMatchService.Decide(movieSnapshot, movieDoc);

        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.Null(decision.Episode);
    }

    [Fact]
    public void IsBindingValid_FourArgMovieCallSite_StillCompilesAndWorks()
    {
        var movieDoc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = FilterId,
            RevisionId = RevisionId,
            Work = new WorkInfo { TmdbId = 1396, Title = "Breaking Bad" },
            Edition = new EditionInfo { RuntimeMs = EpisodeRuntimeMs }
        };
        var binding = Binding(editionRuntimeMs: EpisodeRuntimeMs, itemRuntimeMs: EpisodeRuntimeMs);

        Assert.True(EditionMatchService.IsBindingValid(binding, movieDoc, "1396", EpisodeRuntimeMs));
        Assert.False(EditionMatchService.IsBindingValid(binding, movieDoc, "1396", EpisodeRuntimeMs + 120_000));
    }
}
