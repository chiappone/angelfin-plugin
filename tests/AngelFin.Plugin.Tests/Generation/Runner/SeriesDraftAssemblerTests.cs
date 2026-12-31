using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using AngelFin.Plugin.Tests.Synchronization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Series draft assembly (series filters wave 2): per-episode intermediate
/// drafts -> ONE clean, validated schemaVersion 3 series document. Covers
/// cross-batch episode selection (latest Completed draft wins; season-scope
/// regeneration keeps earlier seasons), unusable drafts skipped, meta/counts/
/// method aggregation, slug filterId derivation, raw-JSON top-level key
/// assertions (NEVER top-level edition/entries/coverage) and determinism.
/// </summary>
public sealed class SeriesDraftAssemblerTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir;

    public SeriesDraftAssemblerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-series-assembler-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string WriteJobDraft(string jobId, string json)
    {
        var dir = Path.Combine(_dir, "jobs", jobId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "draft.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string EpisodeDraft(
        string title,
        long runtimeMs = 3_480_000,
        string action = "mute",
        string category = "language",
        int startMs = 1000,
        int endMs = 2000,
        bool vision = true,
        bool subtitles = true,
        bool llm = false,
        bool? visionConfirm = true,
        bool? visionSweep = null,
        string? model = "model-a")
    {
        var doc = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["work"] = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["year"] = 2008,
                ["mediaType"] = "Episode"
            },
            ["edition"] = new Dictionary<string, object?>
            {
                ["runtimeMs"] = runtimeMs,
                ["name"] = "theatrical",
                ["frameRate"] = 23.976,
                ["audioLanguage"] = "en"
            },
            ["coverage"] = new Dictionary<string, object?>
            {
                ["language"] = "complete",
                ["sexNudity"] = "notAnalyzed",
                ["violence"] = "notAnalyzed",
                ["substances"] = "notAnalyzed",
                ["misc"] = "notAnalyzed"
            },
            ["entries"] = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["startMs"] = startMs,
                    ["endMs"] = endMs,
                    ["recommendedAction"] = action,
                    ["category"] = category,
                    ["severity"] = 2,
                    ["label"] = "x",
                    ["provenance"] = new Dictionary<string, object?>
                    {
                        ["source"] = "wordlist",
                        ["confidence"] = 0.8,
                        ["reviewed"] = false
                    }
                }
            },
            ["meta"] = new Dictionary<string, object?>
            {
                ["method"] = new Dictionary<string, object?>
                {
                    ["vision"] = vision,
                    ["subtitles"] = subtitles,
                    ["llm"] = llm,
                    ["visionConfirm"] = visionConfirm,
                    ["visionSweep"] = visionSweep,
                    ["model"] = model
                }
            }
        };

        return JsonSerializer.Serialize(doc);
    }

    private static GenerationJob Job(
        string jobId,
        string itemId,
        GenerationJobStatus status,
        string? draftPath,
        DateTimeOffset updatedUtc)
    {
        return new GenerationJob(
            JobId: jobId,
            ItemId: itemId,
            EditionInfo: null,
            RequestedCategories: ["language"],
            DedupeKey: "dedupe",
            Status: status,
            CreatedUtc: updatedUtc.AddMinutes(-1),
            UpdatedUtc: updatedUtc,
            Stages: [],
            DraftPath: draftPath);
    }

    private static SeriesGenerationBatch SeriesBatch(
        string batchId,
        IReadOnlyList<SeriesBatchEpisode> episodes,
        string seriesItemId = "series-1",
        string title = "Breaking Bad",
        long? tmdbId = 1396,
        int? year = 2008,
        SeriesBatchStatus status = SeriesBatchStatus.Completed)
    {
        return new SeriesGenerationBatch(
            batchId,
            seriesItemId,
            title,
            tmdbId,
            year,
            null,
            status,
            new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero),
            null,
            episodes);
    }

    private static GenerationItemInfo SeriesItem(
        string title = "Breaking Bad",
        int? year = 2008,
        long? tmdb = 1396,
        string? imdb = "tt0903747")
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tmdb is long t)
        {
            ids["Tmdb"] = t.ToString(CultureInfo.InvariantCulture);
        }

        if (imdb is not null)
        {
            ids["Imdb"] = imdb;
        }

        return new GenerationItemInfo("series-1", title, year, "Series", null, ids);
    }

    private static FakeItemProvisioner Provisioner(params GenerationItemInfo[] items) => new(items);

    [Fact]
    public void AssemblesTwoEpisodeDrafts_IntoCleanValidatedV3SeriesDocument()
    {
        var ep1Path = WriteJobDraft("job-ep1", EpisodeDraft(
            "Pilot Draft Title", runtimeMs: 3_480_000, action: "mute", category: "language",
            startMs: 1000, endMs: 2000, vision: true, subtitles: true, llm: true,
            visionConfirm: true, visionSweep: null, model: "model-a"));
        var ep2Path = WriteJobDraft("job-ep2", EpisodeDraft(
            "Cat's in the Bag", runtimeMs: 3_600_000, action: "skip", category: "violence",
            startMs: 5000, endMs: 20000, vision: false, subtitles: true, llm: false,
            visionConfirm: false, visionSweep: false, model: "model-b"));

        // Deliberately unsorted in the batch record: output must sort by (season, episode).
        var triggeringBatch = SeriesBatch(
            "sgb-trigger",
            [
                new SeriesBatchEpisode("item-ep2", 1, 2, null, "job-ep2", Reused: false),
                new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-ep1", Reused: false)
            ]);

        var jobs = new List<GenerationJob>
        {
            Job("job-ep1", "item-ep1", GenerationJobStatus.Completed, ep1Path, FixedNow.AddMinutes(-40)),
            Job("job-ep2", "item-ep2", GenerationJobStatus.Completed, ep2Path, FixedNow.AddMinutes(-30))
        };

        var result = SeriesDraftAssembler.Assemble(
            triggeringBatch, [triggeringBatch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.Null(result.Error);
        Assert.Equal("flt_breaking_bad_2008", result.FilterId);
        Assert.Equal(2, result.EpisodeCount);
        Assert.Equal(result.FilterId, result.Document!.FilterId);
        Assert.NotNull(result.DraftJson);

        // Episode sources: the job whose draft fed each block, ordered like episodes.
        Assert.NotNull(result.EpisodeSources);
        Assert.Equal(2, result.EpisodeSources!.Count);
        Assert.Equal(
            (1, 1, "item-ep1", "job-ep1"),
            (result.EpisodeSources[0].SeasonNumber, result.EpisodeSources[0].EpisodeNumber,
                result.EpisodeSources[0].EpisodeItemId, result.EpisodeSources[0].JobId));
        Assert.Equal(
            (1, 2, "item-ep2", "job-ep2"),
            (result.EpisodeSources[1].SeasonNumber, result.EpisodeSources[1].EpisodeNumber,
                result.EpisodeSources[1].EpisodeItemId, result.EpisodeSources[1].JobId));

        var doc = result.Document;
        Assert.Equal(3, doc.SchemaVersion);
        Assert.Equal(1396, doc.Work.TmdbId);
        Assert.Equal("tt0903747", doc.Work.ImdbId);
        Assert.Equal("Breaking Bad", doc.Work.Title);
        Assert.Equal(2008, doc.Work.Year);
        Assert.Equal("series", doc.Work.MediaType);

        Assert.NotNull(doc.Episodes);
        var ep1 = doc.Episodes![0];
        Assert.Equal(1, ep1.SeasonNumber);
        Assert.Equal(1, ep1.EpisodeNumber);
        Assert.Equal("Pilot", ep1.EpisodeTitle);
        Assert.Null(ep1.EpisodeTmdbId);
        Assert.Equal("theatrical", ep1.Edition.Name);
        Assert.Equal(3_480_000, ep1.Edition.RuntimeMs);
        Assert.Equal(23.976, ep1.Edition.FrameRate);
        Assert.Equal("en", ep1.Edition.AudioLanguage);
        Assert.NotNull(ep1.Coverage);
        Assert.Equal("complete", ep1.Coverage!.Language);
        var entry1 = Assert.Single(ep1.Entries);
        Assert.Equal(1000, entry1.StartMs);
        Assert.Equal(2000, entry1.EndMs);
        Assert.Equal("mute", entry1.RecommendedAction);
        Assert.Equal("language", entry1.Category);

        var ep2 = doc.Episodes[1];
        Assert.Equal(1, ep2.SeasonNumber);
        Assert.Equal(2, ep2.EpisodeNumber);
        // EpisodeTitle falls back to the draft's work.title when the batch record has none.
        Assert.Equal("Cat's in the Bag", ep2.EpisodeTitle);
        Assert.Equal(3_600_000, ep2.Edition.RuntimeMs);
        Assert.Equal("skip", Assert.Single(ep2.Entries).RecommendedAction);

        // Meta: license/language, summed mute/skip counts, aggregated method.
        var meta = doc.Meta!;
        Assert.Equal("CC-BY-4.0", meta.License);
        Assert.Equal("en", meta.Language);
        Assert.Null(meta.Label);
        Assert.Null(meta.Description);
        Assert.Null(meta.FilteredContentSummary);
        // generatedBy lives on FilterMeta (no ConditionalWeakTable side table).
        Assert.NotNull(meta.GeneratedBy);
        Assert.Equal(SeriesDraftAssembler.GeneratedByPipeline, meta.GeneratedBy!.Pipeline);
        Assert.Equal("model-a", meta.GeneratedBy.Model);
        Assert.Equal(FixedNow.ToString("o", CultureInfo.InvariantCulture), meta.GeneratedBy.GeneratedAt);
        Assert.Equal(1, meta.Counts!.Mute);
        Assert.Equal(1, meta.Counts.Skip);
        Assert.NotNull(meta.Method);
        Assert.True(meta.Method!.Vision);
        Assert.True(meta.Method.Subtitles);
        Assert.True(meta.Method.Llm);
        Assert.True(meta.Method.VisionConfirm);
        Assert.False(meta.Method.VisionSweep);
        Assert.Equal("model-a", meta.Method.Model);

        // Raw JSON top-level key assertions: ONLY schemaVersion, filterId,
        // work, episodes, meta (revision only when > 0).
        using var raw = JsonDocument.Parse(result.DraftJson!);
        var root = raw.RootElement;
        var topKeys = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "episodes", "filterId", "meta", "schemaVersion", "work" },
            topKeys);
        Assert.False(root.TryGetProperty("edition", out _));
        Assert.False(root.TryGetProperty("entries", out _));
        Assert.False(root.TryGetProperty("coverage", out _));
        Assert.False(root.TryGetProperty("revision", out _));
        Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("flt_breaking_bad_2008", root.GetProperty("filterId").GetString());

        var work = root.GetProperty("work");
        var workKeys = work.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "imdbId", "mediaType", "title", "tmdbId", "year" }, workKeys);
        Assert.Equal("series", work.GetProperty("mediaType").GetString());

        var episodesJson = root.GetProperty("episodes");
        Assert.Equal(2, episodesJson.GetArrayLength());
        var epJson = episodesJson[0];
        var epKeys = epJson.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "coverage", "edition", "entries", "episodeNumber", "episodeTitle", "seasonNumber" },
            epKeys);
        var editionJson = epJson.GetProperty("edition");
        Assert.Equal("theatrical", editionJson.GetProperty("name").GetString());
        Assert.Equal(3_480_000, editionJson.GetProperty("runtimeMs").GetInt64());
        Assert.Equal(23.976, editionJson.GetProperty("frameRate").GetDouble());
        Assert.Equal("en", editionJson.GetProperty("audioLanguage").GetString());

        var metaJson = root.GetProperty("meta");
        Assert.Equal("CC-BY-4.0", metaJson.GetProperty("license").GetString());
        Assert.Equal("en", metaJson.GetProperty("language").GetString());
        Assert.Equal(1, metaJson.GetProperty("counts").GetProperty("mute").GetInt32());
        Assert.Equal(1, metaJson.GetProperty("counts").GetProperty("skip").GetInt32());
        var methodJson = metaJson.GetProperty("method");
        Assert.True(methodJson.GetProperty("vision").GetBoolean());
        Assert.True(methodJson.GetProperty("subtitles").GetBoolean());
        Assert.True(methodJson.GetProperty("llm").GetBoolean());
        Assert.True(methodJson.GetProperty("visionConfirm").GetBoolean());
        Assert.False(methodJson.GetProperty("visionSweep").GetBoolean());
        Assert.Equal("model-a", methodJson.GetProperty("model").GetString());
        var generatedBy = metaJson.GetProperty("generatedBy");
        Assert.Equal("angelfin-llm-vision", generatedBy.GetProperty("pipeline").GetString());
        Assert.Equal("model-a", generatedBy.GetProperty("model").GetString());
        Assert.Equal(FixedNow.ToString("o", CultureInfo.InvariantCulture), generatedBy.GetProperty("generatedAt").GetString());

        // Real loader round trip + validation clean.
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var roundTrip = loader.TryParseJson(result.DraftJson!, "assembled");
        Assert.NotNull(roundTrip);
        Assert.Empty(loader.Validate(roundTrip!));
        Assert.Empty(loader.Validate(doc));

        // The parsed model carries meta.generatedBy (unknown-field tolerance
        // is no longer needed for it — it is a real FilterMeta property).
        Assert.NotNull(roundTrip!.Meta?.GeneratedBy);
        Assert.Equal(SeriesDraftAssembler.GeneratedByPipeline, roundTrip.Meta!.GeneratedBy!.Pipeline);
        Assert.Equal("model-a", roundTrip.Meta.GeneratedBy.Model);
        Assert.Equal(FixedNow.ToString("o", CultureInfo.InvariantCulture), roundTrip.Meta.GeneratedBy.GeneratedAt);

        // Deterministic serialization of the returned document matches DraftJson.
        Assert.Equal(result.DraftJson, SeriesDraftAssembler.Serialize(doc));
    }

    [Fact]
    public void LatestCompletedJobWinsAcrossBatches_AndUnusableDraftsAreSkipped()
    {
        var oldPath = WriteJobDraft("job-ep1-old", EpisodeDraft(
            "Ep1", startMs: 1000, endMs: 2000));
        var newPath = WriteJobDraft("job-ep1-new", EpisodeDraft(
            "Ep1", startMs: 9000, endMs: 12000));

        // Episode ep2: only a Failed job.
        var failedPath = WriteJobDraft("job-ep2-failed", EpisodeDraft("Ep2"));
        // Episode ep3: Completed job whose draft file is missing.
        var missingPath = Path.Combine(_dir, "jobs", "job-ep3-missing", "draft.json");
        // Episode ep4: Completed job whose draft file is corrupt.
        var corruptPath = WriteJobDraft("job-ep4-corrupt", "{ definitely not json");
        // Episode ep5: Completed job whose draft has runtimeMs 0 (unusable).
        var zeroRuntimePath = WriteJobDraft("job-ep5-zero", EpisodeDraft("Ep5", runtimeMs: 0));
        // Episode ep6: Completed but no DraftPath recorded.
        var batchOld = SeriesBatch(
            "sgb-old",
            [new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-ep1-old", Reused: false)]);
        var triggeringBatch = SeriesBatch(
            "sgb-new",
            [
                new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-ep1-new", Reused: false),
                new SeriesBatchEpisode("item-ep2", 1, 2, "Ep2", "job-ep2-failed", Reused: false),
                new SeriesBatchEpisode("item-ep3", 1, 3, "Ep3", "job-ep3-missing", Reused: false),
                new SeriesBatchEpisode("item-ep4", 1, 4, "Ep4", "job-ep4-corrupt", Reused: false),
                new SeriesBatchEpisode("item-ep5", 1, 5, "Ep5", "job-ep5-zero", Reused: false),
                new SeriesBatchEpisode("item-ep6", 1, 6, "Ep6", "job-ep6-nodraft", Reused: false)
            ]);

        var jobs = new List<GenerationJob>
        {
            Job("job-ep1-old", "item-ep1", GenerationJobStatus.Completed, oldPath, FixedNow.AddHours(-5)),
            Job("job-ep1-new", "item-ep1", GenerationJobStatus.Completed, newPath, FixedNow.AddHours(-1)),
            Job("job-ep2-failed", "item-ep2", GenerationJobStatus.Failed, failedPath, FixedNow.AddMinutes(-30)),
            Job("job-ep3-missing", "item-ep3", GenerationJobStatus.Completed, missingPath, FixedNow.AddMinutes(-30)),
            Job("job-ep4-corrupt", "item-ep4", GenerationJobStatus.Completed, corruptPath, FixedNow.AddMinutes(-30)),
            Job("job-ep5-zero", "item-ep5", GenerationJobStatus.Completed, zeroRuntimePath, FixedNow.AddMinutes(-30)),
            Job("job-ep6-nodraft", "item-ep6", GenerationJobStatus.Completed, null, FixedNow.AddMinutes(-30))
        };

        var result = SeriesDraftAssembler.Assemble(
            triggeringBatch, [batchOld, triggeringBatch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.EpisodeCount);
        var episode = Assert.Single(result.Document!.Episodes!);
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(1, episode.EpisodeNumber);
        // The newer batch's job draft (startMs 9000) won over the older one.
        Assert.Equal(9000, Assert.Single(episode.Entries).StartMs);
        // Only the included episode has a source; the winning job id is the older batch's newer job.
        var onlySource = Assert.Single(result.EpisodeSources!);
        Assert.Equal((1, 1, "item-ep1", "job-ep1-new"),
            (onlySource.SeasonNumber, onlySource.EpisodeNumber, onlySource.EpisodeItemId, onlySource.JobId));
    }

    [Fact]
    public void ZeroUsableEpisodeDrafts_ReturnsFailure()
    {
        var failedPath = WriteJobDraft("job-failed", EpisodeDraft("Pilot"));
        var batch = SeriesBatch(
            "sgb-empty",
            [
                new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-failed", Reused: false),
                new SeriesBatchEpisode("item-ep2", 1, 2, "Ep2", "job-missing", Reused: false)
            ]);
        var jobs = new List<GenerationJob>
        {
            Job("job-failed", "item-ep1", GenerationJobStatus.Failed, failedPath, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.False(result.Ok);
        Assert.Equal("no completed episode drafts to assemble", result.Error);
        Assert.Null(result.DraftJson);
    }

    [Fact]
    public void MissingTmdbId_ReturnsFailure()
    {
        var path = WriteJobDraft("job-ep1", EpisodeDraft("Pilot"));
        var batch = SeriesBatch(
            "sgb-no-tmdb",
            [new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-ep1", Reused: false)],
            tmdbId: null);
        var jobs = new List<GenerationJob>
        {
            Job("job-ep1", "item-ep1", GenerationJobStatus.Completed, path, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(
            batch, [batch], jobs, Provisioner(SeriesItem(tmdb: null)), FixedNow);

        Assert.False(result.Ok);
        Assert.Equal("series has no TMDB id — cannot assemble a series filter", result.Error);
    }

    [Fact]
    public void SeasonScopeRegeneration_KeepsEarlierSeasonEpisodesFromOlderBatch()
    {
        var s1Path = WriteJobDraft("job-s1", EpisodeDraft("Pilot", startMs: 1000, endMs: 2000));
        var s2Path = WriteJobDraft("job-s2", EpisodeDraft("Seven Thirty-Seven", startMs: 3000, endMs: 4000));
        var otherSeriesPath = WriteJobDraft("job-other", EpisodeDraft("Other Episode"));

        var batchSeason1 = SeriesBatch(
            "sgb-season1",
            [new SeriesBatchEpisode("item-s1", 1, 1, "Pilot", "job-s1", Reused: false)]);
        var batchSeason2 = SeriesBatch(
            "sgb-season2",
            [new SeriesBatchEpisode("item-s2", 2, 1, "Seven Thirty-Seven", "job-s2", Reused: false)]);
        var otherSeriesBatch = SeriesBatch(
            "sgb-other-series",
            [new SeriesBatchEpisode("item-other", 3, 1, "Other Episode", "job-other", Reused: false)],
            seriesItemId: "series-2",
            title: "Better Call Saul",
            tmdbId: 60059,
            year: 2015);

        var jobs = new List<GenerationJob>
        {
            Job("job-s1", "item-s1", GenerationJobStatus.Completed, s1Path, FixedNow.AddHours(-3)),
            Job("job-s2", "item-s2", GenerationJobStatus.Completed, s2Path, FixedNow.AddHours(-1)),
            Job("job-other", "item-other", GenerationJobStatus.Completed, otherSeriesPath, FixedNow.AddHours(-1))
        };

        var result = SeriesDraftAssembler.Assemble(
            batchSeason2,
            [batchSeason1, batchSeason2, otherSeriesBatch],
            jobs,
            Provisioner(SeriesItem()),
            FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.EpisodeCount);
        var episodes = result.Document!.Episodes!;
        Assert.Equal((1, 1), (episodes[0].SeasonNumber, episodes[0].EpisodeNumber));
        Assert.Equal((2, 1), (episodes[1].SeasonNumber, episodes[1].EpisodeNumber));
        Assert.Equal("flt_breaking_bad_2008", result.FilterId);
        Assert.Equal("Breaking Bad", result.Document.Work.Title);
    }

    [Fact]
    public void DuplicateCoordinates_KeepFirstByEpisodeItemId_AndOutputIsDeterministic()
    {
        var aPath = WriteJobDraft("job-a", EpisodeDraft("A", startMs: 1000, endMs: 2000));
        var bPath = WriteJobDraft("job-b", EpisodeDraft("B", startMs: 9000, endMs: 12000));
        var batch = SeriesBatch(
            "sgb-dupes",
            [
                new SeriesBatchEpisode("item-b", 1, 1, "B", "job-b", Reused: false),
                new SeriesBatchEpisode("item-a", 1, 1, "A", "job-a", Reused: false)
            ]);
        var jobs = new List<GenerationJob>
        {
            Job("job-a", "item-a", GenerationJobStatus.Completed, aPath, FixedNow.AddMinutes(-50)),
            Job("job-b", "item-b", GenerationJobStatus.Completed, bPath, FixedNow.AddMinutes(-10))
        };
        var provisioner = Provisioner(SeriesItem());

        var first = SeriesDraftAssembler.Assemble(batch, [batch], jobs, provisioner, FixedNow);
        var second = SeriesDraftAssembler.Assemble(batch, [batch], jobs, provisioner, FixedNow);

        Assert.True(first.Ok, first.Error);
        Assert.True(second.Ok, second.Error);
        Assert.Equal(first.DraftJson, second.DraftJson);

        var episode = Assert.Single(first.Document!.Episodes!);
        // item-a sorts before item-b, so its draft is kept for the duplicate coordinate.
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(1, episode.EpisodeNumber);
        Assert.Equal("A", episode.EpisodeTitle);
        Assert.Equal(1000, Assert.Single(episode.Entries).StartMs);
        // EpisodeSources follows the deduped, kept episode (item-a/job-a).
        var keptSource = Assert.Single(first.EpisodeSources!);
        Assert.Equal((1, 1, "item-a", "job-a"),
            (keptSource.SeasonNumber, keptSource.EpisodeNumber, keptSource.EpisodeItemId, keptSource.JobId));
    }

    [Fact]
    public void InvalidEpisodeEntry_FailsSelfValidation()
    {
        // Entry beyond the episode runtime: assembly must fail closed via
        // FilterLoader.Validate on the produced document.
        var badPath = WriteJobDraft("job-bad", EpisodeDraft(
            "Pilot", runtimeMs: 3_480_000, startMs: 1_000, endMs: 5_000_000));
        var batch = SeriesBatch(
            "sgb-invalid",
            [new SeriesBatchEpisode("item-bad", 1, 1, "Pilot", "job-bad", Reused: false)]);
        var jobs = new List<GenerationJob>
        {
            Job("job-bad", "item-bad", GenerationJobStatus.Completed, badPath, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.StartsWith("assembled series draft failed validation: ", result.Error);
    }

    [Fact]
    public void Assembler_HasNoConditionalWeakTableRegistry_OrGeneratedByExtractionHelper()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic;

        // meta.generatedBy round-trips through FilterMeta.GeneratedBy now:
        // the side table and the raw-JSON extraction helper are gone.
        var fields = typeof(SeriesDraftAssembler).GetFields(all);
        Assert.DoesNotContain(fields, f => f.FieldType.IsGenericType &&
            f.FieldType.GetGenericTypeDefinition() == typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>));
        Assert.Null(typeof(SeriesDraftAssembler).GetMethod("ExtractGeneratedBy", all));
        Assert.Null(typeof(SeriesDraftAssembler).GetNestedType("GeneratedByInfo", all));
    }

    [Fact]
    public void MovieFilterDocument_WithoutGeneratedBy_SerializesWithoutGeneratedByKey()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt_movie_2000",
            Work = new WorkInfo { Title = "Movie", Year = 2000, MediaType = "movie", TmdbId = 42 },
            Edition = new EditionInfo { Name = "theatrical", RuntimeMs = 7_200_000 },
            Entries = [],
            Meta = new FilterMeta { Language = "en", License = "CC-BY-4.0" }
        };
        Assert.Null(doc.Meta!.GeneratedBy);

        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

        Assert.DoesNotContain("generatedBy", json);
    }

    [Fact]
    public void OverCapMuteCoverage_TruncatesBoundaryEntryToHardCap_AndDropsLaterMutes()
    {
        var path = WriteJobDraft("job-ep51", EpisodeDraftWithEntries(
            "The Bear S05E01",
            runtimeMs: 1_000_000,
            Entry(0, 200_000, "mute", "language"),
            Entry(300_000, 500_000, "mute", "language"),
            Entry(550_000, 570_000, "skip", "violence"),
            Entry(600_000, 707_000, "mute", "language"),
            Entry(800_000, 820_000, "skip", "violence")));
        var batch = SeriesBatch(
            "sgb-clamp",
            [new SeriesBatchEpisode("item-ep51", 5, 1, "The Bear S05E01", "job-ep51", Reused: false)],
            title: "The Bear",
            tmdbId: 136315,
            year: 2022);
        var jobs = new List<GenerationJob>
        {
            Job("job-ep51", "item-ep51", GenerationJobStatus.Completed, path, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(
            batch,
            [batch],
            jobs,
            Provisioner(SeriesItem(title: "The Bear", year: 2022, tmdb: 136315)),
            FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("flt_the_bear_2022", result.FilterId);
        Assert.Equal(1, result.EpisodeCount);
        var episode = Assert.Single(result.Document!.Episodes!);
        Assert.Equal(1_000_000, episode.Edition.RuntimeMs);

        // 507_000 ms of mutes (50.7%) clamped to the 300_000 ms (30%) budget:
        // the first mute (200_000 ms) fits, the second (200_000 ms) crosses the
        // remaining 100_000 ms budget so it is TRUNCATED to 100_000 ms, and
        // the third is dropped. Non-mute entries stay untouched.
        var mutes = episode.Entries.Where(e => e.RecommendedAction == "mute").ToList();
        Assert.Equal(2, mutes.Count);
        Assert.Equal((0L, 200_000L), (mutes[0].StartMs, mutes[0].EndMs));
        Assert.Equal((300_000L, 400_000L), (mutes[1].StartMs, mutes[1].EndMs));
        var skips = episode.Entries.Where(e => e.RecommendedAction == "skip").ToList();
        Assert.Equal(2, skips.Count);
        Assert.Equal((550_000L, 570_000L), (skips[0].StartMs, skips[0].EndMs));
        Assert.Equal((800_000L, 820_000L), (skips[1].StartMs, skips[1].EndMs));
        Assert.Equal(4, episode.Entries.Count);

        var muteMs = mutes.Sum(e => Math.Max(0, e.EndMs - e.StartMs));
        Assert.Equal(300_000, muteMs);
        Assert.True((double)muteMs / episode.Edition.RuntimeMs <= 0.30);
        Assert.Equal(2, result.Document.Meta!.Counts!.Mute);
        Assert.Equal(2, result.Document.Meta.Counts.Skip);

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var roundTrip = loader.TryParseJson(result.DraftJson!, "assembled");
        Assert.NotNull(roundTrip);
        Assert.Empty(loader.Validate(roundTrip!));
        Assert.Empty(loader.Validate(result.Document));

        Assert.NotNull(result.Notes);
        var note = Assert.Single(result.Notes!);
        Assert.Equal(
            "S05E01: mute coverage 50.7% clamped to 30% cap (1 mute entry truncated, 1 dropped)",
            note);
    }

    [Fact]
    public void FirstMuteEntryLargerThanBudget_IsTruncatedToFullBudget_LaterMutesDropped()
    {
        // The Bear S05E01 shape: ONE first mute entry longer than the whole
        // 30% budget — it must be truncated to exactly the budget (not dropped
        // entirely, which would silently publish a zero-entry block).
        const long runtimeMs = 1_305_088;
        var budget = (long)Math.Floor(runtimeMs * new FilterLoadOptions().MuteCapHard);
        Assert.Equal(391_526, budget);
        var path = WriteJobDraft("job-bear-51", EpisodeDraftWithEntries(
            "The Bear S05E01",
            runtimeMs: runtimeMs,
            Entry(60_108, 623_557, "mute", "language", "profanity"),
            Entry(500_000, 520_000, "skip", "violence"),
            Entry(700_000, 705_000, "mute", "language"),
            Entry(1_000_000, 1_010_000, "mute", "language")));
        var batch = SeriesBatch(
            "sgb-bear-51",
            [new SeriesBatchEpisode("item-bear-51", 5, 1, "The Bear S05E01", "job-bear-51", Reused: false)],
            title: "The Bear",
            tmdbId: 136315,
            year: 2022);
        var jobs = new List<GenerationJob>
        {
            Job("job-bear-51", "item-bear-51", GenerationJobStatus.Completed, path, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(
            batch,
            [batch],
            jobs,
            Provisioner(SeriesItem(title: "The Bear", year: 2022, tmdb: 136315)),
            FixedNow);

        Assert.True(result.Ok, result.Error);
        var episode = Assert.Single(result.Document!.Episodes!);
        Assert.Equal(runtimeMs, episode.Edition.RuntimeMs);

        var keptMute = Assert.Single(episode.Entries, e => e.RecommendedAction == "mute");
        Assert.Equal(60_108, keptMute.StartMs);
        Assert.Equal(60_108 + budget, keptMute.EndMs);
        Assert.Equal(451_634, keptMute.EndMs);
        // The truncated clone keeps the source entry's metadata.
        Assert.Equal("language", keptMute.Category);
        Assert.Equal("profanity", keptMute.Subcategory);
        Assert.Equal("language", keptMute.Label);
        Assert.Equal(2, keptMute.Severity);
        Assert.NotNull(keptMute.Provenance);
        Assert.Equal("wordlist", keptMute.Provenance!.Source);
        Assert.Equal(0.8, keptMute.Provenance.Confidence);

        // Later mutes are dropped; the non-mute skip stays untouched.
        var skip = Assert.Single(episode.Entries, e => e.RecommendedAction == "skip");
        Assert.Equal((500_000L, 520_000L), (skip.StartMs, skip.EndMs));
        Assert.Equal(2, episode.Entries.Count);

        var keptMuteMs = episode.Entries
            .Where(e => e.RecommendedAction == "mute")
            .Sum(e => Math.Max(0, e.EndMs - e.StartMs));
        Assert.Equal(budget, keptMuteMs);
        Assert.True((double)keptMuteMs / runtimeMs <= 0.30);
        Assert.Equal(1, result.Document.Meta!.Counts!.Mute);
        Assert.Equal(1, result.Document.Meta.Counts.Skip);

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var roundTrip = loader.TryParseJson(result.DraftJson!, "assembled");
        Assert.NotNull(roundTrip);
        Assert.Empty(loader.Validate(roundTrip!));
        Assert.Empty(loader.Validate(result.Document));

        Assert.NotNull(result.Notes);
        var note = Assert.Single(result.Notes!);
        // 563_449 + 5_000 + 10_000 = 578_449 ms of mutes = 44.3% of runtime.
        Assert.Contains("truncated", note);
        Assert.Equal(
            "S05E01: mute coverage 44.3% clamped to 30% cap (1 mute entry truncated, 2 dropped)",
            note);
    }

    [Fact]
    public void BoundaryEntry_TruncatesToRemainingBudget_AndLaterMutesDrop_SkipBudgetIsIndependent()
    {
        var path = WriteJobDraft("job-ep-boundary", EpisodeDraftWithEntries(
            "Boundary",
            runtimeMs: 1_000_000,
            Entry(10_000, 60_000, "mute", "language"),
            Entry(100_000, 250_000, "mute", "language"),
            Entry(300_000, 500_000, "mute", "language"),
            Entry(600_000, 610_000, "mute", "language"),
            Entry(700_000, 730_000, "skip", "violence")));
        var batch = SeriesBatch(
            "sgb-boundary",
            [new SeriesBatchEpisode("item-boundary", 1, 2, "Boundary", "job-ep-boundary", Reused: false)]);
        var jobs = new List<GenerationJob>
        {
            Job("job-ep-boundary", "item-boundary", GenerationJobStatus.Completed, path, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.True(result.Ok, result.Error);
        var episode = Assert.Single(result.Document!.Episodes!);

        // 50_000 + 150_000 fit; the crossing entry (200_000 ms) is truncated
        // to the remaining 100_000 ms; the last mute is dropped. The skip
        // action keeps its own independent 300_000 ms budget.
        var mutes = episode.Entries.Where(e => e.RecommendedAction == "mute").ToList();
        Assert.Equal(3, mutes.Count);
        Assert.Equal((10_000L, 60_000L), (mutes[0].StartMs, mutes[0].EndMs));
        Assert.Equal((100_000L, 250_000L), (mutes[1].StartMs, mutes[1].EndMs));
        Assert.Equal((300_000L, 400_000L), (mutes[2].StartMs, mutes[2].EndMs));
        var skip = Assert.Single(episode.Entries, e => e.RecommendedAction == "skip");
        Assert.Equal((700_000L, 730_000L), (skip.StartMs, skip.EndMs));

        // Entries stay sorted by startMs.
        var starts = episode.Entries.Select(e => e.StartMs).ToList();
        Assert.Equal(starts.OrderBy(s => s).ToList(), starts);

        var muteMs = mutes.Sum(e => Math.Max(0, e.EndMs - e.StartMs));
        Assert.Equal(300_000, muteMs);

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var roundTrip = loader.TryParseJson(result.DraftJson!, "assembled");
        Assert.NotNull(roundTrip);
        Assert.Empty(loader.Validate(roundTrip!));
        Assert.Empty(loader.Validate(result.Document));

        Assert.NotNull(result.Notes);
        var note = Assert.Single(result.Notes!);
        // 50_000 + 150_000 + 200_000 + 10_000 = 410_000 ms = 41.0%.
        Assert.Equal(
            "S01E02: mute coverage 41.0% clamped to 30% cap (1 mute entry truncated, 1 dropped)",
            note);
    }

    [Fact]
    public void WithinCapCoverage_IsUnchanged_AndEmitsNoClampNote()
    {
        var path = WriteJobDraft("job-ep-fit", EpisodeDraftWithEntries(
            "All Fit",
            runtimeMs: 1_000_000,
            Entry(0, 100_000, "mute", "language"),
            Entry(200_000, 300_000, "mute", "language"),
            Entry(400_000, 450_000, "skip", "violence")));
        var batch = SeriesBatch(
            "sgb-fit",
            [new SeriesBatchEpisode("item-fit", 1, 3, "All Fit", "job-ep-fit", Reused: false)]);
        var jobs = new List<GenerationJob>
        {
            Job("job-ep-fit", "item-fit", GenerationJobStatus.Completed, path, FixedNow)
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.True(result.Ok, result.Error);
        var episode = Assert.Single(result.Document!.Episodes!);
        Assert.Equal(3, episode.Entries.Count);
        Assert.Equal((0L, 100_000L), (episode.Entries[0].StartMs, episode.Entries[0].EndMs));
        Assert.Equal((200_000L, 300_000L), (episode.Entries[1].StartMs, episode.Entries[1].EndMs));
        Assert.Equal((400_000L, 450_000L), (episode.Entries[2].StartMs, episode.Entries[2].EndMs));
        Assert.True(result.Notes is null || result.Notes.Count == 0);
        Assert.Empty(result.Notes ?? Array.Empty<string>());
    }

    [Fact]
    public void UnfixableEpisode_IsDropped_OtherEpisodesRemain()
    {
        var goodPath = WriteJobDraft("job-good", EpisodeDraft(
            "Pilot", runtimeMs: 3_480_000, action: "mute", category: "language",
            startMs: 1000, endMs: 2000));
        var badPath = WriteJobDraft("job-bad", EpisodeDraftWithEntries(
            "Bad Episode",
            runtimeMs: 3_480_000,
            Entry(1000, 2000, "mute", "bogusCategory")));
        var batch = SeriesBatch(
            "sgb-isolate",
            [
                new SeriesBatchEpisode("item-good", 1, 1, "Pilot", "job-good", Reused: false),
                new SeriesBatchEpisode("item-bad", 1, 2, "Bad Episode", "job-bad", Reused: false)
            ]);
        var jobs = new List<GenerationJob>
        {
            Job("job-good", "item-good", GenerationJobStatus.Completed, goodPath, FixedNow.AddMinutes(-20)),
            Job("job-bad", "item-bad", GenerationJobStatus.Completed, badPath, FixedNow.AddMinutes(-10))
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.EpisodeCount);
        var episode = Assert.Single(result.Document!.Episodes!);
        Assert.Equal((1, 1), (episode.SeasonNumber, episode.EpisodeNumber));
        Assert.Equal(1, result.Document.Meta!.Counts!.Mute);
        var source = Assert.Single(result.EpisodeSources!);
        Assert.Equal((1, 1, "item-good", "job-good"),
            (source.SeasonNumber, source.EpisodeNumber, source.EpisodeItemId, source.JobId));

        Assert.NotNull(result.Notes);
        var note = Assert.Single(result.Notes!);
        Assert.StartsWith("S01E02: episode dropped from series draft", note);
        Assert.Contains("unknown category 'bogusCategory'", note);

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var roundTrip = loader.TryParseJson(result.DraftJson!, "assembled");
        Assert.NotNull(roundTrip);
        Assert.Empty(loader.Validate(roundTrip!));
    }

    [Fact]
    public void AllEpisodesUnfixable_ReturnsFailure()
    {
        var bad1 = WriteJobDraft("job-bad1", EpisodeDraftWithEntries(
            "Bad 1", runtimeMs: 3_480_000, Entry(1000, 2000, "mute", "bogusCategory")));
        var bad2 = WriteJobDraft("job-bad2", EpisodeDraftWithEntries(
            "Bad 2", runtimeMs: 3_480_000, Entry(1000, 2000, "skip", "bogusCategory")));
        var batch = SeriesBatch(
            "sgb-all-bad",
            [
                new SeriesBatchEpisode("item-bad1", 1, 1, "Bad 1", "job-bad1", Reused: false),
                new SeriesBatchEpisode("item-bad2", 1, 2, "Bad 2", "job-bad2", Reused: false)
            ]);
        var jobs = new List<GenerationJob>
        {
            Job("job-bad1", "item-bad1", GenerationJobStatus.Completed, bad1, FixedNow.AddMinutes(-20)),
            Job("job-bad2", "item-bad2", GenerationJobStatus.Completed, bad2, FixedNow.AddMinutes(-10))
        };

        var result = SeriesDraftAssembler.Assemble(batch, [batch], jobs, Provisioner(SeriesItem()), FixedNow);

        Assert.False(result.Ok);
        Assert.Null(result.DraftJson);
        Assert.NotNull(result.Error);
        Assert.StartsWith("assembled series draft failed validation: ", result.Error);
        Assert.Contains("unknown category 'bogusCategory'", result.Error);
        Assert.NotNull(result.Notes);
        Assert.Equal(2, result.Notes!.Count);
    }

    [Fact]
    public void FilterMeta_WithGeneratedBy_RoundTripsThroughSerializeAndParse()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 3,
            FilterId = "flt_series_2008",
            Work = new WorkInfo { Title = "Breaking Bad", Year = 2008, MediaType = "series", TmdbId = 1396 },
            Episodes = [],
            Meta = new FilterMeta
            {
                Language = "en",
                License = "CC-BY-4.0",
                GeneratedBy = new GeneratedByInfo
                {
                    Pipeline = "angelfin-llm-vision",
                    Model = "model-a",
                    GeneratedAt = "2026-12-18T12:00:00.0000000+00:00"
                }
            }
        };

        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        var parsed = new FilterLoader(NullLogger.Instance, new FilterLoadOptions())
            .TryParseJson(json, "filter-meta-generated-by");

        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Meta?.GeneratedBy);
        Assert.Equal("angelfin-llm-vision", parsed.Meta!.GeneratedBy!.Pipeline);
        Assert.Equal("model-a", parsed.Meta.GeneratedBy.Model);
        Assert.Equal("2026-12-18T12:00:00.0000000+00:00", parsed.Meta.GeneratedBy.GeneratedAt);
    }

    [Fact]
    public void EpisodeMetaSynchronization_RidesIntoEpisodeBlock_AndSerializedJson()
    {
        var draft = JsonSerializer.Deserialize<FilterDocument>(
            EpisodeDraft("Pilot", runtimeMs: 3_480_000),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var fp = FingerprintTestFixtures.ValidFingerprint(runtimeMs: 3_480_000, windowCount: 4);
        draft.Meta!.Synchronization = fp;
        var draftPath = WriteJobDraft("job-fp-ep", JsonSerializer.Serialize(draft));

        var batch = SeriesBatch(
            "batch-fp",
            [new SeriesBatchEpisode("item-ep1", 1, 1, "Pilot", "job-fp-ep", Reused: false)]);
        var job = Job("job-fp-ep", "item-ep1", GenerationJobStatus.Completed, draftPath, FixedNow);

        var result = SeriesDraftAssembler.Assemble(batch, [batch], [job], null, FixedNow);

        Assert.True(result.Ok, result.Error);
        Assert.NotNull(result.DraftJson);
        using var doc = JsonDocument.Parse(result.DraftJson!);
        var episodeJson = doc.RootElement.GetProperty("episodes")[0];
        Assert.True(episodeJson.TryGetProperty("synchronization", out var syncJson));
        Assert.Equal(1, syncJson.GetProperty("version").GetInt32());
        Assert.Equal("subtitle-timing", syncJson.GetProperty("method").GetString());
        Assert.Equal(3_480_000, syncJson.GetProperty("sourceRuntimeMs").GetInt64());
        Assert.Equal(4, syncJson.GetProperty("windows").GetArrayLength());

        var parsedEpisode = result.Document!.Episodes![0];
        Assert.NotNull(parsedEpisode.Synchronization);
        Assert.Equal(3_480_000, parsedEpisode.Synchronization!.SourceRuntimeMs);
        Assert.Equal(4, parsedEpisode.Synchronization.Windows.Count);
    }

    private static Dictionary<string, object?> Entry(
        int startMs,
        int endMs,
        string action,
        string category,
        string? subcategory = null)
    {
        var entry = new Dictionary<string, object?>
        {
            ["startMs"] = startMs,
            ["endMs"] = endMs,
            ["recommendedAction"] = action,
            ["category"] = category,
            ["severity"] = 2,
            ["label"] = category,
            ["provenance"] = new Dictionary<string, object?>
            {
                ["source"] = "wordlist",
                ["confidence"] = 0.8,
                ["reviewed"] = false
            }
        };
        if (subcategory is not null)
        {
            entry["subcategory"] = subcategory;
        }

        return entry;
    }

    private static string EpisodeDraftWithEntries(
        string title,
        long runtimeMs,
        params Dictionary<string, object?>[] entries)
    {
        var doc = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["work"] = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["year"] = 2022,
                ["mediaType"] = "Episode"
            },
            ["edition"] = new Dictionary<string, object?>
            {
                ["runtimeMs"] = runtimeMs,
                ["name"] = "theatrical",
                ["frameRate"] = 23.976,
                ["audioLanguage"] = "en"
            },
            ["coverage"] = new Dictionary<string, object?>
            {
                ["language"] = "complete",
                ["sexNudity"] = "notAnalyzed",
                ["violence"] = "notAnalyzed",
                ["substances"] = "notAnalyzed",
                ["misc"] = "notAnalyzed"
            },
            ["entries"] = entries.ToList(),
            ["meta"] = new Dictionary<string, object?>
            {
                ["method"] = new Dictionary<string, object?>
                {
                    ["vision"] = true,
                    ["subtitles"] = true,
                    ["llm"] = false,
                    ["visionConfirm"] = true,
                    ["visionSweep"] = null,
                    ["model"] = "model-a"
                }
            }
        };

        return JsonSerializer.Serialize(doc);
    }
}
