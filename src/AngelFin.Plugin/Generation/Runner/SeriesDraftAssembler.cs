using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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
    int EpisodeCount = 0);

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
    /// Movie pipeline drafts do not carry a generatedBy block in the current
    /// FilterMeta model; this matches the documented pipeline name in
    /// docs/ARCHITECTURE-v2.md §3.
    /// </summary>
    public const string GeneratedByPipeline = "angelfin-llm-vision";

    private sealed record GeneratedByInfo(string Pipeline, string? Model, string? GeneratedAt);

    // FilterMeta carries no GeneratedBy member (Filters/** is outside this
    // wave's ownership), so the assembler remembers the generatedBy facts it
    // stamped for a document it created and Serialize emits them without
    // touching the filter model.
    private static readonly ConditionalWeakTable<FilterDocument, GeneratedByInfo> GeneratedByRegistry = new();

    private static readonly JsonSerializerOptions NodeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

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
        var selected = new List<(string EpisodeItemId, int SeasonNumber, int EpisodeNumber, string? EpisodeTitle, FilterDocument Draft)>();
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

                selected.Add((entry.Key, episode.SeasonNumber, episode.EpisodeNumber, episode.EpisodeTitle, draft));
                break;
            }
        }

        // 3. Order & dedupe: duplicate coordinates keep the first after sorting
        // by episode item id; final blocks sorted by (seasonNumber, episodeNumber).
        selected.Sort((a, b) => string.CompareOrdinal(a.EpisodeItemId, b.EpisodeItemId));
        var seenCoordinates = new HashSet<(int Season, int Episode)>();
        var deduped = new List<(string EpisodeItemId, int SeasonNumber, int EpisodeNumber, string? EpisodeTitle, FilterDocument Draft)>();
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

        // 5. Build episode blocks, counts and method aggregation.
        var blocks = new List<FilterEpisode>(deduped.Count);
        var draftsInOrder = new List<FilterDocument>(deduped.Count);
        var muteCount = 0;
        var skipCount = 0;
        foreach (var item in deduped)
        {
            var draft = item.Draft;
            var entries = draft.Entries ?? new List<FilterEntry>();
            foreach (var entry in entries)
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
                Entries = entries
            });
            draftsInOrder.Add(draft);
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
                FilteredContentSummary = null
            }
        };

        var generatedByInfo = new GeneratedByInfo(
            GeneratedByPipeline,
            model,
            nowUtc.ToString("o", CultureInfo.InvariantCulture));
        GeneratedByRegistry.Add(doc, generatedByInfo);

        // 6. Serialize (clean v3 JSON) + 7. self-validate through FilterLoader.
        var json = Serialize(doc);
        var selfLoader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var reparsed = selfLoader.TryParseJson(json, "series-draft");
        var errors = reparsed is null
            ? new List<string> { "series draft JSON failed to parse" }
            : selfLoader.Validate(reparsed).ToList();
        if (reparsed is null || errors.Count > 0)
        {
            return new SeriesAssemblyResult(
                false,
                Error: "assembled series draft failed validation: " + string.Join("; ", errors));
        }

        // Keep Serialize(result.Document) equivalent to Serialize of the
        // assembled document (public Serialize overload).
        GeneratedByRegistry.Add(reparsed, generatedByInfo);

        return new SeriesAssemblyResult(
            true,
            DraftJson: json,
            Document: reparsed,
            FilterId: filterId,
            EpisodeCount: blocks.Count);
    }

    /// <summary>
    /// Serializes a schema-v3 series document as clean camelCase JSON with ONLY
    /// the top-level keys <c>schemaVersion</c>, <c>filterId</c>, <c>revision</c>
    /// (when &gt; 0), <c>work</c>, <c>episodes</c> and <c>meta</c>.
    /// </summary>
    public static string Serialize(FilterDocument doc) => SerializeCore(doc, generatedByOverride: null);

    /// <summary>
    /// Internal overload used by the deployer to preserve the generatedBy
    /// block extracted from the raw draft JSON (FilterMeta does not model it).
    /// </summary>
    internal static string Serialize(FilterDocument doc, JsonObject? generatedByOverride) =>
        SerializeCore(doc, generatedByOverride);

    private static string SerializeCore(FilterDocument doc, JsonObject? generatedByOverride)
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
        root["meta"] = BuildMeta(doc, generatedByOverride);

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

    private static JsonObject BuildMeta(FilterDocument doc, JsonObject? generatedByOverride)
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

        var generatedBy = generatedByOverride ?? ResolveGeneratedBy(doc);
        if (generatedBy is not null)
        {
            // DeepClone detaches the node from any previously-parsed parent.
            obj["generatedBy"] = generatedBy.DeepClone();
        }

        return obj;
    }

    private static JsonObject? ResolveGeneratedBy(FilterDocument doc)
    {
        GeneratedByRegistry.TryGetValue(doc, out var info);
        var model = info?.Model ?? doc.Meta?.Method?.Model;
        var pipeline = info?.Pipeline ?? GeneratedByPipeline;
        var generatedAt = info?.GeneratedAt;
        if (string.IsNullOrWhiteSpace(pipeline) &&
            string.IsNullOrWhiteSpace(model) &&
            string.IsNullOrWhiteSpace(generatedAt))
        {
            return null;
        }

        var obj = new JsonObject { ["pipeline"] = pipeline };
        if (!string.IsNullOrWhiteSpace(model))
        {
            obj["model"] = model;
        }

        if (!string.IsNullOrWhiteSpace(generatedAt))
        {
            obj["generatedAt"] = generatedAt;
        }

        return obj;
    }

    /// <summary>
    /// Extracts the <c>meta.generatedBy</c> object from raw draft JSON (used by
    /// the deployer to preserve it across its parse/re-serialize round trip).
    /// Returns null when absent or unparseable.
    /// </summary>
    internal static JsonObject? ExtractGeneratedBy(string draftJson)
    {
        try
        {
            var root = JsonNode.Parse(draftJson ?? string.Empty);
            if (root is JsonObject obj &&
                obj["meta"] is JsonObject meta &&
                meta["generatedBy"] is JsonObject generatedBy)
            {
                return generatedBy;
            }
        }
        catch (JsonException)
        {
            // Fall through to null.
        }

        return null;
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
