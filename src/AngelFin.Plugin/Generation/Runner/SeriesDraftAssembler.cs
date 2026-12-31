using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Result of one series draft assembly attempt (series filters wave 2):
/// either a clean, validated schemaVersion 3 series <see cref="FilterDocument"/>
/// (with its serialized JSON) or an error. Never throws.
/// </summary>
public sealed record SeriesAssemblyResult(
    bool Ok,
    string? Error = null,
    string? DraftJson = null,
    FilterDocument? Document = null,
    string? FilterId = null,
    int EpisodeCount = 0,
    IReadOnlyList<SeriesAssembledEpisodeSource>? EpisodeSources = null,
    IReadOnlyList<string>? Notes = null);

/// <summary>
/// Provenance of one assembled episode block: which library episode the block
/// covers and the child job whose draft supplied it (its work directory holds
/// the reviewer-evidence manifest uploaded with the series revision).
/// </summary>
public sealed record SeriesAssembledEpisodeSource(
    int SeasonNumber,
    int EpisodeNumber,
    string EpisodeItemId,
    string JobId);

/// <summary>
/// Assembles per-episode generation drafts (schemaVersion 1 intermediate
/// drafts written by each child job of a series batch) into ONE schemaVersion
/// 3 series filter document (series filters contract §1.1/§2.2).
///
/// Selection spans ALL batches of the same series so a season-scope
/// regeneration never drops previously generated episodes: for each distinct
/// episode item the latest Completed child job with an existing, parseable
/// draft (runtimeMs &gt; 0) wins. Blocks are sorted by (seasonNumber,
/// episodeNumber); duplicate coordinates keep the first after sorting by
/// episode item id. The assembled document is self-validated through the real
/// <see cref="FilterLoader"/> before being returned.
///
/// Serialization is normative: only <c>schemaVersion</c>, <c>filterId</c>,
/// <c>revision</c> (when &gt; 0), <c>work</c>, <c>episodes</c> and <c>meta</c>
/// are ever emitted at the top level — NEVER top-level <c>edition</c>,
/// <c>entries</c> or <c>coverage</c> (the community v3 schema validates
/// <c>edition</c> whenever present and requires runtimeMs &gt; 0, so an empty
/// edition object would 400 the publish).
/// </summary>
public static class SeriesDraftAssembler
{
    /// <summary>
    /// Pipeline identifier stamped into <c>meta.generatedBy.pipeline</c>.
    /// Movie pipeline drafts do not carry a generatedBy block in the
    /// FilterMeta model; this matches the documented pipeline name in
    /// docs/ARCHITECTURE-v2.md §3.
    /// </summary>
    public const string GeneratedByPipeline = "angelfin-llm-vision";

    private static readonly JsonSerializerOptions NodeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Upper bound on per-episode fault isolation passes (each pass drops at least one episode).</summary>
    private const int MaxIsolationPasses = 8;

    private sealed record PreparedEpisode(
        string EpisodeItemId,
        int SeasonNumber,
        int EpisodeNumber,
        string? EpisodeTitle,
        string JobId,
        FilterDocument Draft,
        List<FilterEntry> Entries);

    /// <summary>
    /// Assembles the series document for <paramref name="triggeringBatch"/>
    /// from every episode draft of every batch of the same series.
    /// </summary>
    public static SeriesAssemblyResult Assemble(
        SeriesGenerationBatch triggeringBatch,
        IReadOnlyList<SeriesGenerationBatch> allSeriesBatches,
        IReadOnlyList<GenerationJob> jobs,
        IGenerationItemProvisioner? provisioner,
        DateTimeOffset nowUtc)
    {
        if (triggeringBatch is null)
        {
            return new SeriesAssemblyResult(false, Error: "series batch is required");
        }

        // 1. Series facts: resolved SERIES item first, batch facts as fallback.
        var seriesItem = ResolveSeriesItem(provisioner, triggeringBatch.SeriesItemId);
        var title = !string.IsNullOrWhiteSpace(seriesItem?.Title)
            ? seriesItem!.Title
            : triggeringBatch.SeriesTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            return new SeriesAssemblyResult(false, Error: "series has no title — cannot assemble a series filter");
        }

        var year = seriesItem?.Year ?? triggeringBatch.SeriesYear;
        var tmdbId = TryParsePositiveInteger(LookupProviderValue(seriesItem, "tmdb"))
                     ?? triggeringBatch.SeriesTmdbId;
        if (tmdbId is not long seriesTmdbId || seriesTmdbId <= 0)
        {
            return new SeriesAssemblyResult(false, Error: "series has no TMDB id — cannot assemble a series filter");
        }

        var imdbId = LookupProviderValue(seriesItem, "imdb");

        // 2. Episode selection ACROSS ALL batches of the same series.
        var jobById = new Dictionary<string, GenerationJob>(StringComparer.Ordinal);
        if (jobs is not null)
        {
            foreach (var job in jobs)
            {
                if (job is not null)
                {
                    jobById[job.JobId] = job;
                }
            }
        }

        var candidatesByEpisode = new Dictionary<string, List<(SeriesBatchEpisode Episode, GenerationJob Job)>>(
            StringComparer.Ordinal);
        if (allSeriesBatches is not null)
        {
            foreach (var batch in allSeriesBatches)
            {
                if (batch is null || !SameSeriesItemId(batch.SeriesItemId, triggeringBatch.SeriesItemId))
                {
                    continue;
                }

                if (batch.Episodes is null)
                {
                    continue;
                }

                foreach (var episode in batch.Episodes)
                {
                    if (episode is null || string.IsNullOrWhiteSpace(episode.EpisodeItemId))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(episode.JobId) ||
                        !jobById.TryGetValue(episode.JobId, out var job))
                    {
                        continue;
                    }

                    if (!candidatesByEpisode.TryGetValue(episode.EpisodeItemId, out var list))
                    {
                        list = new List<(SeriesBatchEpisode, GenerationJob)>();
                        candidatesByEpisode[episode.EpisodeItemId] = list;
                    }

                    if (!list.Any(c => string.Equals(c.Job.JobId, job.JobId, StringComparison.Ordinal)))
                    {
                        list.Add((episode, job));
                    }
                }
            }
        }

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var selected = new List<(string EpisodeItemId, int SeasonNumber, int EpisodeNumber, string? EpisodeTitle, string JobId, FilterDocument Draft)>();
        foreach (var entry in candidatesByEpisode)
        {
            var candidates = entry.Value
                .OrderByDescending(c => c.Job.UpdatedUtc ?? c.Job.CreatedUtc)
                .ThenByDescending(c => c.Job.JobId, StringComparer.Ordinal);

            foreach (var (episode, job) in candidates)
            {
                if (job.Status != GenerationJobStatus.Completed ||
                    string.IsNullOrWhiteSpace(job.DraftPath) ||
                    !File.Exists(job.DraftPath))
                {
                    continue;
                }

                FilterDocument? draft;
                try
                {
                    draft = loader.TryParseJson(File.ReadAllText(job.DraftPath), job.DraftPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    continue;
                }

                if (draft is null || draft.Edition is null || draft.Edition.RuntimeMs <= 0)
                {
                    continue;
                }

                selected.Add((entry.Key, episode.SeasonNumber, episode.EpisodeNumber, episode.EpisodeTitle, job.JobId, draft));
                break;
            }
        }

        // 3. Order & dedupe: duplicate coordinates keep the first after sorting
        // by episode item id; final blocks sorted by (seasonNumber, episodeNumber).
        selected.Sort((a, b) => string.CompareOrdinal(a.EpisodeItemId, b.EpisodeItemId));
        var seenCoordinates = new HashSet<(int Season, int Episode)>();
        var deduped = new List<(string EpisodeItemId, int SeasonNumber, int EpisodeNumber, string? EpisodeTitle, string JobId, FilterDocument Draft)>();
        foreach (var item in selected)
        {
            if (!seenCoordinates.Add((item.SeasonNumber, item.EpisodeNumber)))
            {
                continue;
            }

            deduped.Add(item);
        }

        deduped.Sort((a, b) =>
            a.SeasonNumber != b.SeasonNumber
                ? a.SeasonNumber.CompareTo(b.SeasonNumber)
                : a.EpisodeNumber.CompareTo(b.EpisodeNumber));

        if (deduped.Count == 0)
        {
            return new SeriesAssemblyResult(false, Error: "no completed episode drafts to assemble");
        }

        // 4. filterId via the deployer's slug helpers.
        var slug = GenerationDraftDeployer.UnderscoreSlug(title);
        if (string.IsNullOrEmpty(slug))
        {
            return new SeriesAssemblyResult(false, Error: "series title produced an empty filterId slug — cannot assemble a series filter");
        }

        var filterId = year is int yearValue ? $"flt_{slug}_{yearValue}" : $"flt_{slug}";

        // 5. Clamp per-episode cumulative mute/skip coverage to the loader's
        // own hard caps so the assembled document always agrees with
        // FilterLoader.Validate's cumulative-cap arithmetic. Entries already
        // arrive sorted by startMs (pipeline normalization); clamping keeps a
        // chronological prefix of each capped action, so the result stays
        // sorted and non-capped entries are untouched.
        var caps = new FilterLoadOptions();
        var notes = new List<string>();
        var prepared = new List<PreparedEpisode>(deduped.Count);
        foreach (var item in deduped)
        {
            var draft = item.Draft;
            var runtimeMs = draft.Edition?.RuntimeMs ?? 0;
            var entries = ClampEntries(
                draft.Entries ?? new List<FilterEntry>(),
                runtimeMs,
                item.SeasonNumber,
                item.EpisodeNumber,
                caps,
                notes);
            prepared.Add(new PreparedEpisode(
                item.EpisodeItemId,
                item.SeasonNumber,
                item.EpisodeNumber,
                item.EpisodeTitle,
                item.JobId,
                draft,
                entries));
        }

        // 6. Build + serialize (clean v3 JSON) + 7. self-validate through
        // FilterLoader. A per-episode failure is isolated: episode-scoped
        // validation errors drop only the offending episode blocks (with a
        // note) and the document is rebuilt from the kept drafts until clean.
        // Non-episode errors (work/filterId/meta) still fail the assembly.
        var selfLoader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        string json = string.Empty;
        FilterDocument? reparsed = null;
        var episodeSources = new List<SeriesAssembledEpisodeSource>();
        var errors = new List<string>();
        for (var pass = 0; ; pass++)
        {
            if (prepared.Count == 0)
            {
                return new SeriesAssemblyResult(
                    false,
                    Error: "assembled series draft failed validation: " + string.Join("; ", errors),
                    Notes: notes);
            }

            var (doc, sources) = BuildDocument(
                prepared,
                filterId,
                seriesTmdbId,
                imdbId,
                title,
                year,
                nowUtc);
            episodeSources = sources;

            json = Serialize(doc);
            reparsed = selfLoader.TryParseJson(json, "series-draft");
            errors = reparsed is null
                ? new List<string> { "series draft JSON failed to parse" }
                : selfLoader.Validate(reparsed).ToList();
            if (reparsed is not null && errors.Count == 0)
            {
                break;
            }

            var badIndices = new HashSet<int>();
            var nonEpisodeErrors = new List<string>();
            foreach (var error in errors)
            {
                var blockIndex = TryParseEpisodeBlockIndex(error);
                if (blockIndex is int idx && idx >= 0 && idx < prepared.Count)
                {
                    badIndices.Add(idx);
                }
                else
                {
                    nonEpisodeErrors.Add(error);
                }
            }

            if (nonEpisodeErrors.Count > 0 || badIndices.Count == 0 || pass >= MaxIsolationPasses)
            {
                return new SeriesAssemblyResult(
                    false,
                    Error: "assembled series draft failed validation: " + string.Join("; ", errors),
                    Notes: notes);
            }

            foreach (var index in badIndices.OrderBy(i => i))
            {
                var ep = prepared[index];
                var epErrors = errors
                    .Where(e => TryParseEpisodeBlockIndex(e) == index)
                    .ToList();
                var reason = epErrors.Count > 0
                    ? string.Join("; ", epErrors)
                    : "episode failed validation";
                notes.Add(
                    $"{SeasonEpisodeLabel(ep.SeasonNumber, ep.EpisodeNumber)}: episode dropped from series draft ({reason})");
            }

            prepared = prepared
                .Where((_, index) => !badIndices.Contains(index))
                .ToList();
        }

        return new SeriesAssemblyResult(
            true,
            DraftJson: json,
            Document: reparsed,
            FilterId: filterId,
            EpisodeCount: prepared.Count,
            EpisodeSources: episodeSources,
            Notes: notes);
    }

    /// <summary>Builds the v3 document (blocks, counts, method aggregation) from the kept episodes.</summary>
    private static (FilterDocument Document, List<SeriesAssembledEpisodeSource> Sources) BuildDocument(
        IReadOnlyList<PreparedEpisode> episodes,
        string filterId,
        long seriesTmdbId,
        string? imdbId,
        string title,
        int? year,
        DateTimeOffset nowUtc)
    {
        var blocks = new List<FilterEpisode>(episodes.Count);
        var draftsInOrder = new List<FilterDocument>(episodes.Count);
        var episodeSources = new List<SeriesAssembledEpisodeSource>(episodes.Count);
        var muteCount = 0;
        var skipCount = 0;
        foreach (var item in episodes)
        {
            var draft = item.Draft;
            foreach (var entry in item.Entries)
            {
                if (entry is null)
                {
                    continue;
                }

                if (string.Equals(entry.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase))
                {
                    muteCount++;
                }
                else if (string.Equals(entry.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
                {
                    skipCount++;
                }
            }

            blocks.Add(new FilterEpisode
            {
                SeasonNumber = item.SeasonNumber,
                EpisodeNumber = item.EpisodeNumber,
                EpisodeTitle = !string.IsNullOrWhiteSpace(item.EpisodeTitle)
                    ? item.EpisodeTitle
                    : draft.Work?.Title,
                EpisodeTmdbId = null,
                Edition = new EditionInfo
                {
                    Name = !string.IsNullOrWhiteSpace(draft.Edition?.Name)
                        ? draft.Edition!.Name
                        : "theatrical",
                    RuntimeMs = draft.Edition?.RuntimeMs ?? 0,
                    FrameRate = draft.Edition?.FrameRate,
                    AudioLanguage = draft.Edition?.AudioLanguage
                },
                Coverage = draft.Coverage,
                Analysis = draft.Meta?.Analysis,
                Synchronization = draft.Meta?.Synchronization,
                Entries = item.Entries
            });
            draftsInOrder.Add(draft);
            episodeSources.Add(new SeriesAssembledEpisodeSource(
                item.SeasonNumber, item.EpisodeNumber, item.EpisodeItemId, item.JobId));
        }

        var methods = draftsInOrder.Select(d => d.Meta?.Method).ToList();
        var anyVisionConfirm = methods.Any(m => m?.VisionConfirm is not null);
        var anyVisionSweep = methods.Any(m => m?.VisionSweep is not null);
        var model = methods.Select(m => m?.Model).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));

        var method = new FilterMethod
        {
            Vision = methods.Any(m => m?.Vision == true),
            Subtitles = methods.Any(m => m?.Subtitles == true),
            Llm = methods.Any(m => m?.Llm == true),
            VisionConfirm = anyVisionConfirm ? methods.Any(m => m?.VisionConfirm == true) : null,
            VisionSweep = anyVisionSweep ? methods.Any(m => m?.VisionSweep == true) : null,
            Model = model
        };

        var doc = new FilterDocument
        {
            SchemaVersion = 3,
            FilterId = filterId,
            Work = new WorkInfo
            {
                TmdbId = seriesTmdbId,
                ImdbId = string.IsNullOrWhiteSpace(imdbId) ? null : imdbId.Trim(),
                Title = title,
                Year = year,
                MediaType = "series"
            },
            Episodes = blocks,
            Meta = new FilterMeta
            {
                License = "CC-BY-4.0",
                Language = "en",
                Counts = new MetaCounts { Mute = muteCount, Skip = skipCount },
                Method = method,
                FilteredContentSummary = null,
                GeneratedBy = new GeneratedByInfo
                {
                    Pipeline = GeneratedByPipeline,
                    Model = model,
                    GeneratedAt = nowUtc.ToString("o", CultureInfo.InvariantCulture)
                }
            }
        };

        return (doc, episodeSources);
    }

    /// <summary>
    /// Clamps one episode's cumulative mute/skip coverage to the loader hard
    /// caps so the assembled document always passes
    /// FilterLoader.ValidateCumulativeCaps. The per-action budget is
    /// <c>(long)Math.Floor(runtimeMs * cap)</c> — the same simple-sum
    /// arithmetic the loader validates with (sum of Math.Max(0, endMs - startMs)
    /// per action, minus the action filter).
    ///
    /// Entries are walked in their (startMs-sorted) order with a running
    /// remaining budget per action:
    ///  - a non-capped entry is always kept unchanged;
    ///  - an action entry that fits the remaining budget is kept as-is and
    ///    consumes its duration;
    ///  - an action entry that does NOT fit but has budget left is kept as a
    ///    NEW cloned <see cref="FilterEntry"/> truncated to
    ///    <c>StartMs + remainingBudget</c> (clamped to the runtime), so the
    ///    full cap budget is still used instead of dropping everything after
    ///    an oversized boundary entry — the truncated clone is never a
    ///    mutation of the draft's original object;
    ///  - an action entry with no budget left is dropped.
    ///
    /// Guarantees: the simple sum of the kept action durations is &lt;= the
    /// budget, and entries stay sorted by startMs (a subsequence of the
    /// original order with truncated ends &lt;= original ends &lt;= runtime).
    /// Non-capped and structurally malformed entries are kept untouched so
    /// validation can still reject unfixable episode-local faults (which the
    /// per-episode isolation loop then drops).
    /// </summary>
    private static List<FilterEntry> ClampEntries(
        IReadOnlyList<FilterEntry> entries,
        long runtimeMs,
        int seasonNumber,
        int episodeNumber,
        FilterLoadOptions caps,
        List<string> notes)
    {
        var ordered = entries
            .Where(e => e is not null)
            .OrderBy(e => e.StartMs)
            .ToList();
        if (ordered.Count == 0)
        {
            return new List<FilterEntry>();
        }

        if (runtimeMs <= 0)
        {
            return ordered;
        }

        var muteBudget = Math.Max(0L, (long)Math.Floor(runtimeMs * caps.MuteCapHard));
        var skipBudget = Math.Max(0L, (long)Math.Floor(runtimeMs * caps.SkipCapHard));

        long origMuteMs = 0;
        long origSkipMs = 0;
        var kept = new List<FilterEntry>(ordered.Count);
        var remainingMute = muteBudget;
        var remainingSkip = skipBudget;
        var muteTruncated = 0;
        var skipTruncated = 0;
        var muteDropped = 0;
        var skipDropped = 0;

        foreach (var entry in ordered)
        {
            var isMute = string.Equals(entry.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase);
            var isSkip = string.Equals(entry.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase);
            if (!isMute && !isSkip)
            {
                kept.Add(entry);
                continue;
            }

            var duration = Math.Max(0, entry.EndMs - entry.StartMs);
            var wellFormed = entry.StartMs >= 0
                             && entry.EndMs > entry.StartMs
                             && entry.EndMs <= runtimeMs
                             && duration <= caps.MaxSingleIntervalMs;
            if (isMute)
            {
                origMuteMs += duration;
            }
            else
            {
                origSkipMs += duration;
            }

            if (!wellFormed)
            {
                // Structurally malformed entries stay untouched so validation
                // still rejects the episode-local fault.
                kept.Add(entry);
                continue;
            }

            var remaining = isMute ? remainingMute : remainingSkip;
            if (remaining >= duration)
            {
                kept.Add(entry);
                remaining -= duration;
            }
            else if (remaining > 0)
            {
                var clampedEnd = Math.Min(entry.StartMs + remaining, runtimeMs);
                if (clampedEnd > entry.StartMs)
                {
                    kept.Add(CloneTruncated(entry, clampedEnd));
                    if (isMute)
                    {
                        muteTruncated++;
                    }
                    else
                    {
                        skipTruncated++;
                    }
                }
                else if (isMute)
                {
                    muteDropped++;
                }
                else
                {
                    skipDropped++;
                }

                remaining = 0;
            }
            else if (isMute)
            {
                muteDropped++;
            }
            else
            {
                skipDropped++;
            }

            if (isMute)
            {
                remainingMute = remaining;
            }
            else
            {
                remainingSkip = remaining;
            }
        }

        var label = SeasonEpisodeLabel(seasonNumber, episodeNumber);
        AddClampNote(notes, label, "mute", origMuteMs, runtimeMs, caps.MuteCapHard, muteTruncated, muteDropped);
        AddClampNote(notes, label, "skip", origSkipMs, runtimeMs, caps.SkipCapHard, skipTruncated, skipDropped);

        return kept;
    }

    /// <summary>
    /// Builds a NEW <see cref="FilterEntry"/> carrying every field of
    /// <paramref name="source"/> except a truncated end offset — the draft's
    /// original entry object is never mutated.
    /// </summary>
    private static FilterEntry CloneTruncated(FilterEntry source, long clampedEndMs) => new()
    {
        StartMs = source.StartMs,
        EndMs = clampedEndMs,
        RecommendedAction = source.RecommendedAction,
        Category = source.Category,
        Subcategory = source.Subcategory,
        Severity = source.Severity,
        Label = source.Label,
        Provenance = source.Provenance
    };

    /// <summary>
    /// Records a clamp note for one action (manual formatting: the invariant
    /// globalization <c>P1</c> format renders with a space, which this keeps
    /// stable). Silent when nothing was clamped for the action.
    /// </summary>
    private static void AddClampNote(
        List<string> notes,
        string episodeLabel,
        string action,
        long originalMs,
        long runtimeMs,
        double capFraction,
        int truncated,
        int dropped)
    {
        if (truncated <= 0 && dropped <= 0)
        {
            return;
        }

        var origPercent = ((double)originalMs / runtimeMs * 100.0)
            .ToString("0.0", CultureInfo.InvariantCulture);
        var capPercent = (capFraction * 100.0)
            .ToString("0", CultureInfo.InvariantCulture);
        var noun = truncated == 1 ? $"{action} entry" : $"{action} entries";
        string breakdown;
        if (truncated > 0 && dropped > 0)
        {
            breakdown = $"{truncated} {noun} truncated, {dropped} dropped";
        }
        else if (truncated > 0)
        {
            breakdown = $"{truncated} {noun} truncated";
        }
        else
        {
            breakdown = $"{dropped} {noun} dropped";
        }

        notes.Add($"{episodeLabel}: {action} coverage {origPercent}% clamped to {capPercent}% cap ({breakdown})");
    }

    private static string SeasonEpisodeLabel(int seasonNumber, int episodeNumber) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"S{seasonNumber:00}E{episodeNumber:00}");

    /// <summary>
    /// Extracts the episode block index from an episode-scoped validation
    /// error (prefix <c>episodes[k]</c> or <c>episodes[k].entries[i]</c>).
    /// Returns null for non-episode errors (work/filterId/meta/global).
    /// </summary>
    private static int? TryParseEpisodeBlockIndex(string? error)
    {
        const string prefix = "episodes[";
        if (error is null || !error.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var close = error.IndexOf(']', prefix.Length);
        if (close < 0)
        {
            return null;
        }

        if (int.TryParse(
                error.AsSpan(prefix.Length, close - prefix.Length),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var index) && index >= 0)
        {
            return index;
        }

        return null;
    }

    /// <summary>
    /// Serializes a schema-v3 series document as clean camelCase JSON with ONLY
    /// the top-level keys <c>schemaVersion</c>, <c>filterId</c>, <c>revision</c>
    /// (when &gt; 0), <c>work</c>, <c>episodes</c> and <c>meta</c>.
    /// </summary>
    public static string Serialize(FilterDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var root = new JsonObject
        {
            ["schemaVersion"] = doc.SchemaVersion,
            ["filterId"] = doc.FilterId ?? string.Empty
        };

        if (doc.Revision is int revision && revision > 0)
        {
            root["revision"] = revision;
        }

        root["work"] = BuildWork(doc.Work);

        var episodes = new JsonArray();
        foreach (var episode in doc.Episodes ?? new List<FilterEpisode>())
        {
            if (episode is not null)
            {
                episodes.Add(BuildEpisode(episode));
            }
        }

        root["episodes"] = episodes;
        root["meta"] = BuildMeta(doc);

        return root.ToJsonString();
    }

    private static JsonObject BuildWork(WorkInfo? work)
    {
        var obj = new JsonObject();
        if (work?.TmdbId is long tmdbId)
        {
            obj["tmdbId"] = tmdbId;
        }

        if (!string.IsNullOrWhiteSpace(work?.ImdbId))
        {
            obj["imdbId"] = work!.ImdbId;
        }

        if (work?.Title is not null)
        {
            obj["title"] = work.Title;
        }

        if (work?.Year is int year)
        {
            obj["year"] = year;
        }

        obj["mediaType"] = string.IsNullOrWhiteSpace(work?.MediaType) ? "series" : work!.MediaType;
        return obj;
    }

    private static JsonObject BuildEpisode(FilterEpisode episode)
    {
        var obj = new JsonObject();
        if (episode.SeasonNumber is int season)
        {
            obj["seasonNumber"] = season;
        }

        if (episode.EpisodeNumber is int number)
        {
            obj["episodeNumber"] = number;
        }

        if (!string.IsNullOrWhiteSpace(episode.EpisodeTitle))
        {
            obj["episodeTitle"] = episode.EpisodeTitle;
        }

        if (episode.EpisodeTmdbId is long tmdbId)
        {
            obj["episodeTmdbId"] = tmdbId;
        }

        var edition = new JsonObject
        {
            ["name"] = string.IsNullOrWhiteSpace(episode.Edition?.Name) ? "theatrical" : episode.Edition!.Name,
            ["runtimeMs"] = episode.Edition?.RuntimeMs ?? 0
        };
        if (episode.Edition?.FrameRate is double frameRate)
        {
            edition["frameRate"] = frameRate;
        }

        if (!string.IsNullOrWhiteSpace(episode.Edition?.AudioLanguage))
        {
            edition["audioLanguage"] = episode.Edition!.AudioLanguage;
        }

        obj["edition"] = edition;

        if (episode.Coverage is not null)
        {
            obj["coverage"] = JsonSerializer.SerializeToNode(episode.Coverage, NodeJsonOptions);
        }

        if (episode.Analysis is not null)
        {
            obj["analysis"] = BuildAnalysisJson(episode.Analysis);
        }

        if (episode.Synchronization is not null)
        {
            obj["synchronization"] = BuildSynchronizationJson(episode.Synchronization);
        }

        var entries = new JsonArray();
        foreach (var entry in episode.Entries ?? new List<FilterEntry>())
        {
            if (entry is not null)
            {
                entries.Add(JsonSerializer.SerializeToNode(entry, NodeJsonOptions));
            }
        }

        obj["entries"] = entries;
        return obj;
    }

    private static JsonObject BuildAnalysisJson(FilterAnalysis analysis)
    {
        var obj = new JsonObject();
        if (analysis.Subtitles is FilterSubtitlesAnalysis subtitles)
        {
            obj["subtitles"] = new JsonObject
            {
                ["source"] = subtitles.Source,
                ["language"] = subtitles.Language,
                ["cueCount"] = subtitles.CueCount,
                ["dialogueWordCount"] = subtitles.DialogueWordCount,
                ["firstCueMs"] = subtitles.FirstCueMs,
                ["lastCueMs"] = subtitles.LastCueMs,
                ["runtimeRatio"] = subtitles.RuntimeRatio,
                ["checksPassed"] = subtitles.ChecksPassed
            };
        }

        if (analysis.Vision is FilterVisionAnalysis vision)
        {
            obj["vision"] = new JsonObject
            {
                ["confirmRan"] = vision.ConfirmRan,
                ["sweepRan"] = vision.SweepRan,
                ["sheetsAvailable"] = vision.SheetsAvailable,
                ["framesScanned"] = vision.FramesScanned
            };
        }

        return obj;
    }

    private static JsonObject BuildSynchronizationJson(FilterSynchronizationFingerprint sync)
    {
        var obj = new JsonObject
        {
            ["version"] = sync.Version,
            ["method"] = sync.Method,
            ["sourceRuntimeMs"] = sync.SourceRuntimeMs
        };
        if (sync.SourceFrameRate is double frameRate)
        {
            obj["sourceFrameRate"] = frameRate;
        }

        var windows = new JsonArray();
        foreach (var window in sync.Windows ?? new List<SynchronizationFingerprintWindow>())
        {
            if (window is null)
            {
                continue;
            }

            windows.Add(new JsonObject
            {
                ["referenceTimeMs"] = window.ReferenceTimeMs,
                ["cueDeltasMs"] = JsonSerializer.SerializeToNode(window.CueDeltasMs, NodeJsonOptions),
                ["cueDurationsMs"] = JsonSerializer.SerializeToNode(window.CueDurationsMs, NodeJsonOptions)
            });
        }

        obj["windows"] = windows;
        return obj;
    }

    private static JsonObject BuildMeta(FilterDocument doc)
    {
        var meta = doc.Meta;
        var obj = new JsonObject();

        if (!string.IsNullOrWhiteSpace(meta?.Label))
        {
            obj["label"] = meta!.Label;
        }

        if (!string.IsNullOrWhiteSpace(meta?.Description))
        {
            obj["description"] = meta!.Description;
        }

        if (!string.IsNullOrWhiteSpace(meta?.Language))
        {
            obj["language"] = meta!.Language;
        }

        if (!string.IsNullOrWhiteSpace(meta?.License))
        {
            obj["license"] = meta!.License;
        }

        if (meta?.Counts is MetaCounts counts)
        {
            obj["counts"] = new JsonObject
            {
                ["mute"] = counts.Mute,
                ["skip"] = counts.Skip
            };
        }

        if (meta?.Method is FilterMethod method)
        {
            var methodObj = new JsonObject
            {
                ["vision"] = method.Vision,
                ["subtitles"] = method.Subtitles,
                ["llm"] = method.Llm
            };
            if (method.VisionConfirm is bool visionConfirm)
            {
                methodObj["visionConfirm"] = visionConfirm;
            }

            if (method.VisionSweep is bool visionSweep)
            {
                methodObj["visionSweep"] = visionSweep;
            }

            if (!string.IsNullOrWhiteSpace(method.Model))
            {
                methodObj["model"] = method.Model;
            }

            obj["method"] = methodObj;
        }

        if (!string.IsNullOrWhiteSpace(meta?.FilteredContentSummary))
        {
            obj["filteredContentSummary"] = meta!.FilteredContentSummary;
        }

        if (meta?.GeneratedBy is GeneratedByInfo generatedBy)
        {
            var generatedByObj = new JsonObject();
            if (!string.IsNullOrWhiteSpace(generatedBy.Pipeline))
            {
                generatedByObj["pipeline"] = generatedBy.Pipeline;
            }

            if (!string.IsNullOrWhiteSpace(generatedBy.Model))
            {
                generatedByObj["model"] = generatedBy.Model;
            }

            if (!string.IsNullOrWhiteSpace(generatedBy.GeneratedAt))
            {
                generatedByObj["generatedAt"] = generatedBy.GeneratedAt;
            }

            if (generatedByObj.Count > 0)
            {
                obj["generatedBy"] = generatedByObj;
            }
        }

        return obj;
    }

    /// <summary>
    /// Compares two series item ids: Guid values compare by parsed Guid (so
    /// dashed vs N-form matches), otherwise trimmed OrdinalIgnoreCase.
    /// </summary>
    internal static bool SameSeriesItemId(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var left = a.Trim();
        var right = b.Trim();
        if (Guid.TryParse(left, out var leftGuid) && Guid.TryParse(right, out var rightGuid))
        {
            return leftGuid == rightGuid;
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static GenerationItemInfo? ResolveSeriesItem(IGenerationItemProvisioner? provisioner, string? seriesItemId)
    {
        if (provisioner is null || string.IsNullOrWhiteSpace(seriesItemId))
        {
            return null;
        }

        try
        {
            return provisioner.Resolve(seriesItemId);
        }
        catch
        {
            return null;
        }
    }

    private static string? LookupProviderValue(GenerationItemInfo? item, string key)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        foreach (var kvp in item.ProviderIds)
        {
            var isMatch = string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(kvp.Key, key + "Id", StringComparison.OrdinalIgnoreCase);
            if (isMatch && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                return kvp.Value.Trim();
            }
        }

        return null;
    }

    private static long? TryParsePositiveInteger(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }
}
