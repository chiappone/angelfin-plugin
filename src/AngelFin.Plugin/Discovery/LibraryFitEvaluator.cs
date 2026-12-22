namespace AngelFin.Plugin.Discovery;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;

/// <summary>
/// Pre-flight library-fit verdict for a loaded filter document against the
/// local library inventory snapshot. Pure/Jellyfin-agnostic: mirrors the real
/// edition-match gate (<see cref="EditionMatchPredicate"/>) so the dashboard
/// and the Deploy-from-Community result can show, before playback, whether a
/// filter can actually confirm-match a file in this library and why not.
/// </summary>
public enum LibraryFitState
{
    /// <summary>At least one library item satisfies the edition-match gate.</summary>
    Fits,

    /// <summary>A library item matches the work id, but its runtime is outside tolerance.</summary>
    RuntimeMismatch,

    /// <summary>No library item matches the work id (or series identity).</summary>
    NoLibraryFile,

    /// <summary>The filter document carries no work.tmdbId to match on.</summary>
    NoWorkId,

    /// <summary>Inventory missing/empty, or the snapshot cannot be evaluated (e.g. no episode coordinates).</summary>
    Unknown
}

/// <summary>One mismatching episode block for a v3 series fit evaluation.</summary>
public sealed record EpisodeFitMismatch
{
    public int? SeasonNumber { get; init; }

    public int? EpisodeNumber { get; init; }

    public long? LibraryRuntimeMs { get; init; }

    public long? FilterRuntimeMs { get; init; }

    public long? DeltaMs { get; init; }

    public bool? LibraryLonger { get; init; }

    public required string Reason { get; init; }

    public string Label =>
        (SeasonNumber is int s ? $"S{s:D2}" : "S??")
        + (EpisodeNumber is int e ? $"E{e:D2}" : "E??");
}

/// <summary>Result of evaluating one filter document against the library inventory.</summary>
public sealed record LibraryFitResult
{
    public required LibraryFitState State { get; init; }

    /// <summary>Human-readable detail; the dashboard/result note renders this text.</summary>
    public required string Detail { get; init; }

    /// <summary>True when the document was evaluated with the v3 series rules.</summary>
    public bool IsSeries { get; init; }

    /// <summary>Runtime of the matching library file (movies, <see cref="LibraryFitState.Fits"/> only).</summary>
    public long? MatchedRuntimeMs { get; init; }

    /// <summary>Number of library items that satisfied the gate (movies) or matched series episodes.</summary>
    public int MatchedCandidateCount { get; init; }

    /// <summary>Closest library runtime when the state is <see cref="LibraryFitState.RuntimeMismatch"/>.</summary>
    public long? ClosestRuntimeMs { get; init; }

    /// <summary>The filter/edition runtime the comparison used.</summary>
    public long? FilterRuntimeMs { get; init; }

    /// <summary>Signed delta = library runtime - filter runtime (positive = library longer).</summary>
    public long? DeltaMs { get; init; }

    /// <summary>True when the closest library file is longer than the filter edition runtime.</summary>
    public bool? LibraryLonger { get; init; }

    public int FittingEpisodes { get; init; }

    public int TotalEpisodes { get; init; }

    /// <summary>Compact list of mismatching episodes (series partial only).</summary>
    public string? MismatchSummary { get; init; }

    public IReadOnlyList<EpisodeFitMismatch> MismatchedEpisodes { get; init; } =
        Array.Empty<EpisodeFitMismatch>();

    public static LibraryFitResult UnknownResult(string detail, bool isSeries = false) => new()
    {
        State = LibraryFitState.Unknown,
        Detail = detail,
        IsSeries = isSeries
    };
}

/// <summary>Pure library-fit evaluator (movie v1/v2 and series v3 documents).</summary>
public static class LibraryFitEvaluator
{
    /// <summary>
    /// Evaluate <paramref name="document"/> against <paramref name="inventory"/>.
    /// Never throws for ordinary data gaps; missing metadata yields
    /// <see cref="LibraryFitState.Unknown"/> or <see cref="LibraryFitState.NoWorkId"/>.
    /// </summary>
    public static LibraryFitResult Evaluate(FilterDocument document, LibraryInventorySnapshot? inventory)
    {
        ArgumentNullException.ThrowIfNull(document);

        var isSeries = document.SchemaVersion == 3 || EffectiveTimeline.IsSeriesDocument(document);
        if (inventory is null || inventory.Items is null || inventory.Items.Count == 0)
        {
            return LibraryFitResult.UnknownResult("library inventory not scanned yet", isSeries);
        }

        var tmdbId = document.Work?.TmdbId;
        if (tmdbId is null)
        {
            return new LibraryFitResult
            {
                State = LibraryFitState.NoWorkId,
                Detail = "no TMDB id",
                IsSeries = isSeries
            };
        }

        return isSeries
            ? EvaluateSeries(document, inventory, tmdbId.Value)
            : EvaluateMovie(document, inventory, tmdbId.Value);
    }

    /// <summary>Format a duration as "2 h 51 m" / "22 m" (rounded to the nearest minute).</summary>
    public static string FormatRuntime(long runtimeMs)
    {
        var minutes = (long)Math.Round(Math.Abs(runtimeMs) / 60000.0, MidpointRounding.AwayFromZero);
        if (minutes >= 60)
        {
            var hours = minutes / 60;
            var rem = minutes % 60;
            return rem == 0 ? $"{hours} h" : $"{hours} h {rem} m";
        }

        return $"{minutes} m";
    }

    private static LibraryFitResult EvaluateMovie(
        FilterDocument document, LibraryInventorySnapshot inventory, long tmdbId)
    {
        var tmdb = tmdbId.ToString(CultureInfo.InvariantCulture);
        var editionRuntimeMs = document.Edition?.RuntimeMs ?? 0;
        var editionName = document.Edition?.Name;

        var candidates = inventory.Items.Values
            .Where(item => item is not null
                && !IsEpisode(item)
                && string.Equals(item.TmdbId?.Trim(), tmdb, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count > 0 && editionRuntimeMs <= 0)
        {
            return LibraryFitResult.UnknownResult("filter edition runtime missing");
        }

        var matched = new List<LibraryItemInfo>();
        foreach (var candidate in candidates)
        {
            var outcome = EditionMatchPredicate.Match(
                candidate.TmdbId,
                candidate.RuntimeMs,
                localEditionLabel: null,
                tmdb,
                editionRuntimeMs,
                editionName);
            if (outcome == MatchOutcome.Confirmed)
            {
                matched.Add(candidate);
            }
        }

        if (matched.Count > 0)
        {
            var best = matched
                .OrderBy(c => Math.Abs((c.RuntimeMs ?? 0) - editionRuntimeMs))
                .First();
            var runtime = best.RuntimeMs!.Value;
            return new LibraryFitResult
            {
                State = LibraryFitState.Fits,
                Detail = $"file {FormatRuntime(runtime)}",
                IsSeries = false,
                MatchedRuntimeMs = runtime,
                MatchedCandidateCount = matched.Count,
                FilterRuntimeMs = editionRuntimeMs
            };
        }

        if (candidates.Count > 0)
        {
            var withRuntime = candidates.Where(c => c.RuntimeMs is not null).ToList();
            if (withRuntime.Count == 0)
            {
                return LibraryFitResult.UnknownResult("library file runtime missing");
            }

            var closest = withRuntime
                .OrderBy(c => Math.Abs(c.RuntimeMs!.Value - editionRuntimeMs))
                .First();
            var closestRuntime = closest.RuntimeMs!.Value;
            var delta = closestRuntime - editionRuntimeMs;
            return new LibraryFitResult
            {
                State = LibraryFitState.RuntimeMismatch,
                Detail = FormatMismatch(closestRuntime, editionRuntimeMs, delta),
                IsSeries = false,
                ClosestRuntimeMs = closestRuntime,
                FilterRuntimeMs = editionRuntimeMs,
                DeltaMs = delta,
                LibraryLonger = delta > 0
            };
        }

        return new LibraryFitResult
        {
            State = LibraryFitState.NoLibraryFile,
            Detail = "no library file",
            IsSeries = false
        };
    }

    private static LibraryFitResult EvaluateSeries(
        FilterDocument document, LibraryInventorySnapshot inventory, long tmdbId)
    {
        var seriesTmdb = tmdbId.ToString(CultureInfo.InvariantCulture);
        var blocks = document.Episodes ?? new List<FilterEpisode>();
        if (blocks.Count == 0)
        {
            return new LibraryFitResult
            {
                State = LibraryFitState.NoLibraryFile,
                Detail = "no library file",
                IsSeries = true
            };
        }

        var episodeItems = inventory.Items.Values
            .Where(item => item is not null && IsEpisode(item))
            .ToList();
        if (episodeItems.Count == 0)
        {
            return new LibraryFitResult
            {
                State = LibraryFitState.NoLibraryFile,
                Detail = "no library file",
                IsSeries = true
            };
        }

        var coordinated = episodeItems
            .Where(e => !string.IsNullOrWhiteSpace(e.SeriesTmdbId)
                && e.SeasonNumber is not null
                && e.EpisodeNumber is not null)
            .ToList();
        if (coordinated.Count == 0)
        {
            // Older inventory snapshots carried episode items without series
            // coordinates — do not report a false "no library file".
            return LibraryFitResult.UnknownResult(
                "library inventory has no episode coordinates — rescan needed", isSeries: true);
        }

        var seriesEpisodes = coordinated
            .Where(e => string.Equals(e.SeriesTmdbId!.Trim(), seriesTmdb, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (seriesEpisodes.Count == 0)
        {
            return new LibraryFitResult
            {
                State = LibraryFitState.NoLibraryFile,
                Detail = "no library file",
                IsSeries = true
            };
        }

        var fitting = 0;
        var mismatches = new List<EpisodeFitMismatch>();
        foreach (var block in blocks)
        {
            var blockRuntime = block.Edition?.RuntimeMs ?? 0;
            if (block.SeasonNumber is null || block.EpisodeNumber is null)
            {
                mismatches.Add(new EpisodeFitMismatch
                {
                    SeasonNumber = block.SeasonNumber,
                    EpisodeNumber = block.EpisodeNumber,
                    FilterRuntimeMs = blockRuntime > 0 ? blockRuntime : null,
                    Reason = "filter episode coordinates missing"
                });
                continue;
            }

            var candidates = seriesEpisodes
                .Where(e => e.SeasonNumber == block.SeasonNumber
                    && e.EpisodeNumber == block.EpisodeNumber)
                .ToList();
            if (candidates.Count == 0)
            {
                mismatches.Add(new EpisodeFitMismatch
                {
                    SeasonNumber = block.SeasonNumber,
                    EpisodeNumber = block.EpisodeNumber,
                    FilterRuntimeMs = blockRuntime > 0 ? blockRuntime : null,
                    Reason = "not in library"
                });
                continue;
            }

            if (blockRuntime <= 0)
            {
                mismatches.Add(new EpisodeFitMismatch
                {
                    SeasonNumber = block.SeasonNumber,
                    EpisodeNumber = block.EpisodeNumber,
                    Reason = "filter runtime missing"
                });
                continue;
            }

            var anyFit = false;
            foreach (var candidate in candidates)
            {
                var outcome = EditionMatchPredicate.Match(
                    seriesTmdb,
                    candidate.RuntimeMs,
                    localEditionLabel: null,
                    seriesTmdb,
                    blockRuntime,
                    block.Edition?.Name);
                if (outcome == MatchOutcome.Confirmed)
                {
                    anyFit = true;
                    break;
                }
            }

            if (anyFit)
            {
                fitting++;
                continue;
            }

            var withRuntime = candidates.Where(c => c.RuntimeMs is not null).ToList();
            if (withRuntime.Count == 0)
            {
                mismatches.Add(new EpisodeFitMismatch
                {
                    SeasonNumber = block.SeasonNumber,
                    EpisodeNumber = block.EpisodeNumber,
                    FilterRuntimeMs = blockRuntime,
                    Reason = "library runtime missing"
                });
                continue;
            }

            var closest = withRuntime
                .OrderBy(c => Math.Abs(c.RuntimeMs!.Value - blockRuntime))
                .First();
            var closestRuntime = closest.RuntimeMs!.Value;
            var delta = closestRuntime - blockRuntime;
            mismatches.Add(new EpisodeFitMismatch
            {
                SeasonNumber = block.SeasonNumber,
                EpisodeNumber = block.EpisodeNumber,
                LibraryRuntimeMs = closestRuntime,
                FilterRuntimeMs = blockRuntime,
                DeltaMs = delta,
                LibraryLonger = delta > 0,
                Reason = "runtime mismatch"
            });
        }

        if (mismatches.Count == 0)
        {
            return new LibraryFitResult
            {
                State = LibraryFitState.Fits,
                Detail = $"fits {fitting} of {blocks.Count} episodes",
                IsSeries = true,
                FittingEpisodes = fitting,
                TotalEpisodes = blocks.Count,
                MatchedCandidateCount = seriesEpisodes.Count
            };
        }

        var summary = string.Join("; ", mismatches.Select(FormatEpisodeMismatch));
        return new LibraryFitResult
        {
            State = LibraryFitState.RuntimeMismatch,
            Detail = $"fits {fitting} of {blocks.Count} episodes; {summary}",
            IsSeries = true,
            FittingEpisodes = fitting,
            TotalEpisodes = blocks.Count,
            MismatchSummary = summary,
            MismatchedEpisodes = mismatches,
            FilterRuntimeMs = blocks[0].Edition?.RuntimeMs
        };
    }

    private static bool IsEpisode(LibraryItemInfo item) =>
        string.Equals(item.MediaType, "Episode", StringComparison.OrdinalIgnoreCase);

    private static string FormatMismatch(long libraryRuntimeMs, long filterRuntimeMs, long deltaMs) =>
        $"library {FormatRuntime(libraryRuntimeMs)} vs filter {FormatRuntime(filterRuntimeMs)} "
        + $"(Δ {FormatRuntime(Math.Abs(deltaMs))})";

    private static string FormatEpisodeMismatch(EpisodeFitMismatch mismatch) => mismatch.Reason switch
    {
        "runtime mismatch" => $"{mismatch.Label} {FormatMismatch(
            mismatch.LibraryRuntimeMs ?? 0,
            mismatch.FilterRuntimeMs ?? 0,
            mismatch.DeltaMs ?? 0)}",
        "not in library" => $"{mismatch.Label} not in library",
        "library runtime missing" => $"{mismatch.Label} library runtime missing",
        "filter runtime missing" => $"{mismatch.Label} filter runtime missing",
        "filter episode coordinates missing" => $"{mismatch.Label} filter episode coordinates missing",
        _ => $"{mismatch.Label} {mismatch.Reason}"
    };
}
