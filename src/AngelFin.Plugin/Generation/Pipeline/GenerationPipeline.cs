using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis;
using AngelFin.Plugin.Generation.Analysis.Llm;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Synchronization;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// PLG-100: the generation pipeline ported from the legacy TypeScript app,
/// driven stage-by-stage by the PLG-106 runner via
/// <see cref="IGenerationPipeline"/>. Each stage persists a JSON artifact in
/// the job working directory; the runner checkpoints completed stages, so a
/// Jellyfin restart resumes from the last completed stage and each stage
/// rebuilds its inputs from earlier artifacts.
///
/// Stages (spec §6.1/§6.3):
///   1. acquire-subtitles — ISubtitleAcquisitionService → parsed cues
///   2. wordlist-classify — CPU-only wordlist path (§6.1, runs without an LLM)
///   3. llm-classify      — optional (endpoint + LLM categories)
///   4. vision-confirm    — optional (trickplay sheets + LLM)
///   5. vision-sweep      — optional (trickplay sheets + LLM)
///   6. merge-scenes      — same-category skip merge (≤60s gap; never language/mute)
///   7. assemble-draft    — sort, split >600s intervals, coverage gates, draft file
/// </summary>
public sealed class GenerationPipeline : IGenerationPipeline
{
    public const string DraftFileName = "draft.json";
    private const long MaxIntervalMs = 600_000;

    private static readonly JsonSerializerOptions ArtifactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly ISubtitleAcquisitionService _subtitles;
    private readonly IGenerationItemProvisioner _items;
    private readonly TrickplaySheetReader _trickplay;
    private readonly SceneMergeService _merge;
    private readonly LlmChatClient _llm;
    private readonly VisionConfirmService _visionConfirm;
    private readonly VisionSweepService _visionSweep;
    private readonly IGenerationConfigStore _configStore;
    private readonly string _jellyfinDataPath;
    private readonly ILogger _logger;
    private readonly IImdbParentsGuideService? _imdbParentsGuide;

    public GenerationPipeline(
        ISubtitleAcquisitionService subtitles,
        IGenerationItemProvisioner items,
        TrickplaySheetReader trickplay,
        SceneMergeService merge,
        LlmChatClient llm,
        VisionConfirmService visionConfirm,
        VisionSweepService visionSweep,
        IGenerationConfigStore configStore,
        string jellyfinDataPath,
        ILogger<GenerationPipeline> logger,
        IImdbParentsGuideService? imdbParentsGuide = null)
    {
        _subtitles = subtitles ?? throw new ArgumentNullException(nameof(subtitles));
        _items = items ?? throw new ArgumentNullException(nameof(items));
        _trickplay = trickplay ?? throw new ArgumentNullException(nameof(trickplay));
        _merge = merge ?? throw new ArgumentNullException(nameof(merge));
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _visionConfirm = visionConfirm ?? throw new ArgumentNullException(nameof(visionConfirm));
        _visionSweep = visionSweep ?? throw new ArgumentNullException(nameof(visionSweep));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _jellyfinDataPath = jellyfinDataPath ?? throw new ArgumentNullException(nameof(jellyfinDataPath));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _imdbParentsGuide = imdbParentsGuide;
    }

    /// <summary>
    /// Fingerprint of the pipeline configuration that affects output (spec
    /// §6.1 idempotency: per media source + categories + pipeline config):
    /// enabled paths, vision toggles, category scope and the model.
    /// </summary>
    public string ConfigurationFingerprint
    {
        get
        {
            var config = _configStore.Get();
            var parts = new List<string>
            {
                "port-v1",
                config.LlmGenerationReady ? "llm" : "nollm",
                config.LlmModel,
                config.VisionConfirmEnabled ? "vc" : "novc",
                config.VisionSweepEnabled ? "vs" : "novs",
                $"sg{config.VisionSubgridSize}",
                config.VisionEnhanceTiles ? "enh" : "noenh",
                config.VisionTileConfirmEnabled ? "tc" : "notc",
                config.VisionAutoSkipConfirmed ? "autoskip" : "warn",
                config.ImdbParentsGuideEnabled ? "imdb" : "noimdb",
                string.Join(",", CategoryActions.Categories.Where(c => config.CategoryScope.TryGetValue(c, out var on) && on))
            };
            return string.Join("|", parts);
        }
    }

    public IReadOnlyList<GenerationStageDescriptor> Stages { get; } =
    [
        new("acquire-subtitles", "Acquiring subtitles"),
        new("wordlist-classify", "Wordlist classification (CPU)"),
        new("llm-classify", "LLM classification"),
        new("vision-confirm", "Vision confirmation"),
        new("vision-sweep", "Whole-movie vision sweep"),
        new("merge-scenes", "Merging scene skips"),
        new("assemble-draft", "Assembling draft")
    ];

    public async Task<GenerationStageOutcome> ExecuteStageAsync(
        GenerationStageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(context.WorkingDirectory);

        return context.Stage.StageId switch
        {
            "acquire-subtitles" => await ExecuteAcquireSubtitlesAsync(context, cancellationToken),
            "wordlist-classify" => ExecuteWordlist(context),
            "llm-classify" => await ExecuteLlmClassifyAsync(context, cancellationToken),
            "vision-confirm" => await ExecuteVisionConfirmAsync(context, cancellationToken),
            "vision-sweep" => await ExecuteVisionSweepAsync(context, cancellationToken),
            "merge-scenes" => ExecuteMergeScenes(context),
            "assemble-draft" => ExecuteAssembleDraft(context),
            _ => new GenerationStageOutcome(false, $"Unknown stage '{context.Stage.StageId}'.")
        };
    }

    // ---- stage 1: acquire subtitles --------------------------------------

    private async Task<GenerationStageOutcome> ExecuteAcquireSubtitlesAsync(
        GenerationStageContext context, CancellationToken ct)
    {
        var item = RequireItem(context);
        // Episode jobs carry the series title + coordinates on the item info:
        // query subtitlecat by "Series SxxEyy" and pass the item id so the
        // embedded provider looks the episode up directly (/Items?Ids=...).
        var season = item.SeasonNumber ?? 0;
        var epNo = item.EpisodeNumber ?? 0;
        var isEpisode = item.SeasonNumber is not null && item.EpisodeNumber is not null
                        && !string.IsNullOrWhiteSpace(item.SeriesTitle);
        var queryTitle = isEpisode ? $"{item.SeriesTitle} S{season:00}E{epNo:00}" : item.Title;
        var request = new SubtitleAcquisitionRequest(queryTitle, Year: item.Year, ItemId: item.ItemId,
            SeasonNumber: item.SeasonNumber, EpisodeNumber: item.EpisodeNumber, RuntimeMs: item.RuntimeMs);
        var result = await _subtitles.AcquireAsync(request, ct).ConfigureAwait(false);

        if (!result.HasText)
        {
            return new GenerationStageOutcome(false,
                "No subtitles available (embedded extraction and fallback both failed); cannot generate. " +
                "Rejected tracks: " + FormatRejections(result.Rejections));
        }

        var cues = SubtitleParser.Parse(result.SubtitleText!);
        if (cues.Count == 0)
        {
            return new GenerationStageOutcome(false,
                "Subtitle text acquired but no cues could be parsed.");
        }

        // Truthful scan evidence: use the acquisition service's own shared-gate
        // assessment when present; otherwise (custom/legacy service fakes)
        // evaluate the same shared gate here. Either way never claim checks
        // passed unless the gate actually passed.
        var englishPreferred = SubtitlecatClient.LangMatches(request.PreferredLanguage, "english");
        var assessment = SubtitleQualityGate.Evaluate(result.SubtitleText, item.RuntimeMs, englishPreferred);
        var sourceLabel = result.Source switch
        {
            SubtitleAcquisitionSource.Subtitlecat => "subtitlecat",
            _ => "embedded"
        };
        var analysis = result.Analysis ?? assessment.ToAnalysis(sourceLabel, null);
        WriteArtifact(context.WorkingDirectory, "cues.json", cues);
        WriteArtifact(context.WorkingDirectory, "subtitle-analysis.json", analysis);

        var trackLabel = result.Source == SubtitleAcquisitionSource.Embedded
            ? result.EmbeddedTrackIndex is int trackIndex ? $"track {trackIndex}" : "track unknown"
            : "subtitlecat download";
        var checksLabel = analysis.ChecksPassed
            ? "checks passed"
            : $"checks not passed: {assessment.ChecksNotPassedReason ?? "not verified"}";
        return new GenerationStageOutcome(true,
            $"Acquired {cues.Count} cue(s) via {sourceLabel}, {trackLabel}; {checksLabel}; rejected tracks: {FormatRejections(result.Rejections)}.");
    }

    // ---- stage 2: wordlist (CPU-only, §6.1) -------------------------------

    private GenerationStageOutcome ExecuteWordlist(GenerationStageContext context)
    {
        var cues = RequireArtifact<SubtitleCue[]>(context.WorkingDirectory, "cues.json");

        var entries = context.Job.RequestedCategories.Contains(CategoryActions.Language)
            ? WordlistClassifier.Classify(cues)
            : Array.Empty<FilterEntry>();

        WriteArtifact(context.WorkingDirectory, "wordlist.json", entries);
        return new GenerationStageOutcome(true,
            context.Job.RequestedCategories.Contains(CategoryActions.Language)
                ? $"{entries.Count} language entry(ies) from wordlist."
                : "language not requested — wordlist skipped.");
    }

    // ---- stage 3: LLM classification --------------------------------------

    private async Task<GenerationStageOutcome> ExecuteLlmClassifyAsync(
        GenerationStageContext context, CancellationToken ct)
    {
        var config = context.Config;
        var llmCategories = context.Job.RequestedCategories
            .Where(c => !string.Equals(c, CategoryActions.Language, StringComparison.Ordinal))
            .ToList();

        if (llmCategories.Count == 0 || !config.LlmGenerationReady)
        {
            // Wordlist-only path must produce a valid draft with no LLM
            // configured (spec §6.1) — the stage succeeds with no entries.
            var why = llmCategories.Count == 0
                ? "no LLM categories requested"
                : "no LLM endpoint configured — wordlist-only draft (§6.1)";
            WriteArtifact(context.WorkingDirectory, "llm.json", Array.Empty<FilterEntry>());
            WriteArtifact(context.WorkingDirectory, "llm-stage.json",
                new LlmStageEvidence(false, 0, 0, 0, 0, 0, config.LlmModel, config.LlmProvider,
                    config.LlmEndpointUrl, LlmConfigFingerprint(config)));
            return new GenerationStageOutcome(true, $"LLM classification skipped: {why}.");
        }

        var cues = RequireArtifact<SubtitleCue[]>(context.WorkingDirectory, "cues.json");

        var classification = await LlmClassifier.ClassifyWithStatsAsync(
            _llm, config.LlmEndpointUrl, config.LlmModel, cues, llmCategories, ct,
            config.LlmApiKey, config.LlmProvider,
            onProgress: (cur, total, detail) =>
                GenerationLiveStatus.Shared.ReportUnit("chunk", cur, total, detail, logLine: detail))
            .ConfigureAwait(false);

        var fullySucceeded = classification.FailedChunks == 0 &&
                             classification.UnparseableChunks == 0 &&
                             classification.SucceededChunks == classification.TotalChunks;
        if (!fullySucceeded)
        {
            // Review 3 item 1: an LLM outage or unparseable reply must FAIL the
            // stage so nothing is assembled or published. Never leave an
            // llm.json that a resume would treat as a finished stage.
            TryDeleteArtifact(context.WorkingDirectory, "llm.json");
            WriteArtifact(context.WorkingDirectory, "llm-stage.json",
                new LlmStageEvidence(
                    Ran: false,
                    classification.TotalChunks,
                    classification.SucceededChunks,
                    classification.FailedChunks,
                    classification.UnparseableChunks,
                    classification.Entries.Count,
                    config.LlmModel,
                    config.LlmProvider,
                    config.LlmEndpointUrl,
                    LlmConfigFingerprint(config),
                    classification.TotalAttempts));
            return new GenerationStageOutcome(false,
                $"LLM classification failed: {classification.SucceededChunks}/{classification.TotalChunks} chunk(s) succeeded, " +
                $"{classification.FailedChunks} failed, {classification.UnparseableChunks} unparseable " +
                $"after up to {LlmClassifier.MaxChunkAttempts} attempt(s) each ({classification.TotalAttempts} total attempts); " +
                "nothing was assembled or published — retry/resume will re-run this stage.");
        }

        WriteArtifact(context.WorkingDirectory, "llm.json", classification.Entries);
        WriteArtifact(context.WorkingDirectory, "llm-stage.json",
            new LlmStageEvidence(
                Ran: classification.SucceededChunks > 0,
                classification.TotalChunks,
                classification.SucceededChunks,
                classification.FailedChunks,
                classification.UnparseableChunks,
                classification.Entries.Count,
                config.LlmModel,
                config.LlmProvider,
                config.LlmEndpointUrl,
                LlmConfigFingerprint(config),
                classification.TotalAttempts));
        return new GenerationStageOutcome(true,
            $"{classification.Entries.Count} entry(ies) from LLM classification " +
            $"({classification.SucceededChunks}/{classification.TotalChunks} chunk(s) succeeded, " +
            $"{classification.FailedChunks} failed, {classification.UnparseableChunks} unparseable, " +
            $"{classification.TotalAttempts} attempt(s)).");
    }

    // ---- stage 4: vision confirmation -------------------------------------

    private async Task<GenerationStageOutcome> ExecuteVisionConfirmAsync(
        GenerationStageContext context, CancellationToken ct)
    {
        var config = context.Config;
        var pre = LoadPreVisionEntries(context.WorkingDirectory);

        if (!CanRunVision(config, out var confirmReason) || !config.VisionConfirmEnabled)
        {
            WriteArtifact(context.WorkingDirectory, "vision-confirm.json",
                new VisionConfirmResult(pre, 0, 0, 0, Array.Empty<VisionConfirmedEntry>(), 0));
            VisionEvidenceBuilder.WriteCandidates(
                context.WorkingDirectory, Array.Empty<VisionEvidenceCandidate>());
            return new GenerationStageOutcome(true, $"Vision confirmation skipped ({confirmReason}).");
        }

        var set = _trickplay.Locate(_jellyfinDataPath, context.Job.ItemId);
        if (set is null)
        {
            WriteArtifact(context.WorkingDirectory, "vision-confirm.json",
                new VisionConfirmResult(pre, 0, 0, 0, Array.Empty<VisionConfirmedEntry>(), 0));
            VisionEvidenceBuilder.WriteCandidates(
                context.WorkingDirectory, Array.Empty<VisionEvidenceCandidate>());
            return new GenerationStageOutcome(true,
                "No trickplay sheets for this item — visual entries left unverified.");
        }

        var result = await _visionConfirm.ConfirmAsync(
            set, pre, config.LlmModel, config.LlmEndpointUrl, config.LlmApiKey, ct,
            config.LlmProvider,
            onProgress: (cur, total, detail) =>
                GenerationLiveStatus.Shared.ReportUnit("window", cur, total, detail, logLine: detail))
            .ConfigureAwait(false);

        WriteArtifact(context.WorkingDirectory, "vision-confirm.json", result);
        // Evidence candidates: one per entry the vision model confirmed.
        VisionEvidenceBuilder.WriteCandidates(
            context.WorkingDirectory,
            (result.ConfirmedEntries ?? Array.Empty<VisionConfirmedEntry>())
                .Select(c => new VisionEvidenceCandidate(c.HitStartMs, c.Type, c.Confidence)));
        return new GenerationStageOutcome(true,
            $"Vision confirm: {result.Confirmed} confirmed, {result.Dropped} dropped, {result.Unverified} unverified.");
    }

    // ---- stage 5: whole-movie sweep ---------------------------------------

    private async Task<GenerationStageOutcome> ExecuteVisionSweepAsync(
        GenerationStageContext context, CancellationToken ct)
    {
        var config = context.Config;
        var current = LoadPostVisionEntries(context.WorkingDirectory);

        if (!CanRunVision(config, out var sweepReason) || !config.VisionSweepEnabled)
        {
            WriteArtifact(context.WorkingDirectory, "vision-sweep.json", current);
            VisionEvidenceBuilder.WriteSweepHits(context.WorkingDirectory, Array.Empty<VisionSweepHit>());
            WriteArtifact(context.WorkingDirectory, "vision-sweep-stats.json",
                new VisionSweepStats(0, 0, 0));
            return new GenerationStageOutcome(true, $"Vision sweep skipped ({sweepReason}).");
        }

        var set = _trickplay.Locate(_jellyfinDataPath, context.Job.ItemId);
        if (set is null)
        {
            WriteArtifact(context.WorkingDirectory, "vision-sweep.json", current);
            VisionEvidenceBuilder.WriteSweepHits(context.WorkingDirectory, Array.Empty<VisionSweepHit>());
            WriteArtifact(context.WorkingDirectory, "vision-sweep-stats.json",
                new VisionSweepStats(0, 0, 0));
            return new GenerationStageOutcome(true,
                "No trickplay sheets for this item — whole-movie sweep unavailable.");
        }

        IReadOnlyList<string>? imdbBullets = null;
        string? imdbId = null;
        if (config.ImdbParentsGuideEnabled && _imdbParentsGuide is not null)
        {
            var item = _items.Resolve(context.Job.ItemId);
            imdbId = ResolveImdbId(item);
            if (!string.IsNullOrWhiteSpace(imdbId))
            {
                imdbBullets = await _imdbParentsGuide.GetSexNudityBulletsAsync(imdbId, ct).ConfigureAwait(false);
                if (imdbBullets.Count > 0)
                {
                    _logger.LogInformation(
                        "AngelFin IMDb Parents Guide: loaded {Count} Sex & Nudity bullet(s) for {ImdbId}.",
                        imdbBullets.Count, imdbId);
                }
            }
        }

        var requestedCategories = context.Job.RequestedCategories;
        var hasScope = requestedCategories is { Count: > 0 };
        var includeSexNudity = !hasScope || requestedCategories!.Contains(CategoryActions.SexNudity);
        var includeViolence = !hasScope || requestedCategories!.Contains(CategoryActions.Violence);

        var sweepOptions = new VisionSweepOptions(
            SubgridSize: config.VisionSubgridSize,
            EnhanceTiles: config.VisionEnhanceTiles,
            ConfirmTiles: config.VisionTileConfirmEnabled,
            AutoSkipConfirmed: config.VisionAutoSkipConfirmed,
            ImdbSexNudityBullets: imdbBullets,
            OnProgress: p =>
            {
                var window = $"{FormatClock(p.WindowStartMs)}–{FormatClock(p.WindowEndMs)}";
                var detail = $"{p.Detail} ({window})";
                var logLine = p.Detail.StartsWith("Done sheet ", StringComparison.Ordinal) ||
                              p.Detail.StartsWith("Confirming ", StringComparison.Ordinal)
                    ? detail
                    : null;
                GenerationLiveStatus.Shared.ReportUnit("sheet", p.SheetIndex, p.TotalSheets, detail, p.HitsSoFar, logLine);
            },
            IncludeSexNudity: includeSexNudity,
            IncludeViolence: includeViolence);

        var sweep = await _visionSweep.SweepWithStatsAsync(
            set, config.LlmModel, config.LlmEndpointUrl, config.LlmApiKey, ct,
            config.LlmProvider, sweepOptions).ConfigureAwait(false);
        var hits = sweep.Hits;
        var imdbWarning = string.Empty;
        var recheckRecovered = false;

        // If IMDb Parents Guide describes Sex & Nudity scenes but the confirmed sweep
        // produced 0 sexNudity hits, re-check once without tile confirmation and warn if still 0.
        var sexNudityHitCount = hits.Count(h => !string.Equals(h.Type, "violence", StringComparison.Ordinal));
        if (imdbBullets is { Count: > 0 } && sexNudityHitCount == 0 && sweep.SheetsAnalyzed > 0)
        {
            _logger.LogWarning(
                "AngelFin IMDb Parents Guide lists {Count} Sex & Nudity bullet(s) for {ImdbId}, " +
                "but Trickplay sweep found 0 hits — re-checking without tile confirmation filter.",
                imdbBullets.Count, imdbId);

            if (config.VisionTileConfirmEnabled)
            {
                var recheckOptions = sweepOptions with { ConfirmTiles = false };
                var recheck = await _visionSweep.SweepWithStatsAsync(
                    set, config.LlmModel, config.LlmEndpointUrl, config.LlmApiKey, ct,
                    config.LlmProvider, recheckOptions).ConfigureAwait(false);
                var recheckSexHits = recheck.Hits.Count(h => !string.Equals(h.Type, "violence", StringComparison.Ordinal));
                if (recheckSexHits > 0)
                {
                    hits = recheck.Hits;
                    sweep = recheck;
                    recheckRecovered = true;
                    imdbWarning = $" — IMDb Parents Guide re-check recovered {recheckSexHits} unconfirmed hit(s) (saved as warn)";
                }
                else
                {
                    imdbWarning = $" — WARNING: IMDb Parents Guide lists {imdbBullets.Count} Sex & Nudity scene(s) for {imdbId} but sweep found 0 hits";
                }
            }
            else
            {
                imdbWarning = $" — WARNING: IMDb Parents Guide lists {imdbBullets.Count} Sex & Nudity scene(s) for {imdbId} but sweep found 0 hits";
            }
        }

        var sweepEntries = _visionSweep.HitsToEntries(
            set, hits, current, autoSkipConfirmed: config.VisionAutoSkipConfirmed && !recheckRecovered);
        var merged = current.Concat(sweepEntries).ToList();

        WriteArtifact(context.WorkingDirectory, "vision-sweep.json", merged);
        // Raw hits for evidence matching at assemble time (absolute timestamps).
        VisionEvidenceBuilder.WriteSweepHits(context.WorkingDirectory, hits);
        // Sheet accounting for draft assembly: proves visual analysis happened
        // even when the sweep found zero hits.
        WriteArtifact(context.WorkingDirectory, "vision-sweep-stats.json",
            new VisionSweepStats(
                sweep.SheetsTotal, sweep.SheetsAnalyzed, sweep.SheetsFailed,
                sweep.SummaryEvidenceSheets));
        var failedDetail = sweep.SheetsFailed > 0
            ? $" — {sweep.SheetsFailed} sheet(s) failed/unparseable"
            : string.Empty;
        return new GenerationStageOutcome(true,
            $"Sweep added {sweepEntries.Count} entry(ies) from {hits.Count} hit(s); " +
            $"{sweep.SheetsAnalyzed}/{sweep.SheetsTotal} sheet(s) analyzed{failedDetail}{imdbWarning}.");
    }

    // ---- stage 6: scene merge ---------------------------------------------

    private GenerationStageOutcome ExecuteMergeScenes(GenerationStageContext context)
    {
        var entries = LoadPostVisionEntries(context.WorkingDirectory);
        var result = _merge.Merge(entries);
        WriteArtifact(context.WorkingDirectory, "merged.json", result.Entries);
        return new GenerationStageOutcome(true,
            $"{result.Entries.Count} entry(ies) after merging ({result.MergedCount} skip(s) merged).");
    }

    // ---- stage 7: assemble draft ------------------------------------------

    private FilterMeta BuildDraftMeta(
        GenerationConfig config, CoverageGateDecision? decision, List<FilterEntry> entries,
        FilterAnalysis analysis, bool subtitlesRan, bool llmRan, bool confirmRan, bool sweepRan,
        VisionDisclosureState visionDisclosure)
    {
        // §3.4 method disclosure: which analyzers ACTUALLY ran, not what was
        // configured. A stage that was skipped, had no trickplay sheets,
        // scanned nothing or failed did not run.
        var vision = confirmRan || sweepRan;

        var methodBits = new List<string>();
        if (subtitlesRan)
        {
            methodBits.Add("subtitles");
        }

        if (llmRan)
        {
            methodBits.Add("LLM");
        }

        if (vision)
        {
            methodBits.Add("vision");
        }

        if (methodBits.Count == 0)
        {
            methodBits.Add("no analysis");
        }

        var warnCount = entries.Count(e => string.Equals(e.RecommendedAction, "warn", StringComparison.OrdinalIgnoreCase));
        return new FilterMeta
        {
            Label = "Auto-generated (plugin)",
            Description = "Generated in-plugin from " + string.Join(" + ", methodBits) +
                (vision ? string.Empty : " — no vision analysis") +
                (decision is { ExceedsWarning: true } ? " — skip coverage warning" : "") + ".",
            Method = new FilterMethod
            {
                Vision = vision,
                Subtitles = subtitlesRan,
                Llm = llmRan,
                VisionConfirm = confirmRan,
                VisionSweep = sweepRan,
                Model = config.LlmModel
            },
            Counts = new MetaCounts
            {
                Mute = entries.Count(e => string.Equals(e.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase)),
                Skip = entries.Count(e => string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase)),
                Warn = warnCount > 0 ? warnCount : null
            },
            Analysis = analysis,
            FilteredContentSummary = FilteredContentSummaryBuilder.Build(entries, visionDisclosure)
        };
    }

    private GenerationStageOutcome ExecuteAssembleDraft(GenerationStageContext context)
    {
        var item = RequireItem(context);
        var entries = DedupeLanguageEntries(LoadPostVisionEntries(context.WorkingDirectory));

        // Normalize: sort by startMs, guarantee schema-valid spans (0 <=
        // startMs < endMs, entries clamped to the edition runtime) and split
        // any interval above the 600s cap (spec §3.2 — the loader quarantines
        // documents violating it; Community rejects them with 400).
        var normalized = NormalizeForDraft(entries, item.RuntimeMs ?? 0);

        // Coverage gates at draft time (§6.3/§7): 15% warn, 50% hard cap.
        var runtimeMs = item.RuntimeMs ?? 0;
        CoverageGateDecision? decision = null;
        if (runtimeMs > 0)
        {
            decision = DraftCoverageGates.Evaluate(normalized, runtimeMs);
            if (decision.ExceedsHardCap)
            {
                return new GenerationStageOutcome(false,
                    $"Draft rejected: skip coverage {decision.SkipCoverage:P0} exceeds the 50% hard cap. " +
                    string.Join(" ", decision.Messages));
            }
        }

        var config = context.Config;
        var trickplaySet = _trickplay.Locate(_jellyfinDataPath, context.Job.ItemId);
        var sheetsAvailable = trickplaySet is not null && trickplaySet.SheetPaths.Count > 0;

        var subtitleEvidence = LoadSubtitleEvidence(context, item);
        var subtitleAnalysis = subtitleEvidence.Analysis;
        var visionAnalysis = BuildVisionAnalysis(context, sheetsAvailable, trickplaySet);
        var llmEvidence = ReadArtifact<LlmStageEvidence>(context.WorkingDirectory, "llm-stage.json");
        var llmRan = LlmEvidenceClaimsRun(llmEvidence, config);
        var llmCoverageSatisfied =
            !LlmStageRequired(config, context.Job.RequestedCategories) ||
            LlmEvidenceFullySucceeded(llmEvidence, config);
        var subtitlesRan = subtitleEvidence.CueCount > 0;
        var analysis = ToFilterAnalysis(subtitleAnalysis, visionAnalysis);

        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            Work = new WorkInfo
            {
                Title = item.Title,
                Year = item.Year,
                MediaType = item.MediaType
            },
            Edition = new EditionInfo { RuntimeMs = runtimeMs },
            Entries = normalized,
            Coverage = BuildCoverage(
                context, subtitleAnalysis, llmRan, visionAnalysis.ConfirmRan, visionAnalysis.SweepRan,
                llmCoverageSatisfied),
            Meta = BuildDraftMeta(
                config, decision, normalized, analysis, subtitlesRan, llmRan,
                visionAnalysis.ConfirmRan, visionAnalysis.SweepRan,
                visionDisclosure: DetermineVisionDisclosure(context.WorkingDirectory, normalized))
        };

        // Wave 4: attach a text-free timing fingerprint when the reference
        // subtitle evidence is valid (quality gate passed AND the 0.97–1.03
        // runtime-ratio gate). Generator gates failing → omitted silently.
        doc.Meta!.Synchronization = BuildTimingFingerprint(context, subtitleAnalysis, runtimeMs);

        var draftPath = Path.Combine(context.WorkingDirectory, DraftFileName);
        AtomicFileWriter.WriteTextAtomic(draftPath, JsonSerializer.Serialize(doc, ArtifactJson), createBackup: false);

        // Reviewer evidence: crop one trickplay frame per surviving vision hit
        // and write evidence/ + evidence.json next to the draft. The runner
        // uploads them to the Community revision after publishing (reviewer-only,
        // deleted when the reviewer approves/corrects/rejects).
        var evidenceFrames = VisionEvidenceBuilder.WriteFrames(
            context.WorkingDirectory, normalized, trickplaySet);
        var evidenceNote = evidenceFrames.Count > 0
            ? $"; {evidenceFrames.Count} evidence frame(s)"
            : string.Empty;
        var subtitleNote = subtitleEvidence.LegacyArtifacts
            ? "; subtitle checks not verified (legacy acquisition artifact)"
            : subtitleAnalysis?.ChecksPassed == true
                ? "; subtitle checks passed"
                : "; subtitle checks not passed";

        var detail = decision is null
            ? $"Draft written with {normalized.Count} entry(ies); runtime unknown — coverage gates not evaluated{subtitleNote}{evidenceNote}."
            : decision.ExceedsWarning
                ? $"Draft written with {normalized.Count} entry(ies); skip coverage {decision.SkipCoverage:P0} (warning threshold){subtitleNote}{evidenceNote}."
                : $"Draft written with {normalized.Count} entry(ies); skip coverage {decision.SkipCoverage:P0}{subtitleNote}{evidenceNote}.";

        return new GenerationStageOutcome(true, detail, draftPath);
    }

    // ---- helpers ----------------------------------------------------------

    private static FilterSynchronizationFingerprint? BuildTimingFingerprint(
        GenerationStageContext context,
        SubtitleAnalysis? subtitles,
        long runtimeMs)
    {
        try
        {
            if (subtitles is null || !subtitles.ChecksPassed || runtimeMs <= 0)
            {
                return null;
            }

            var cues = ReadArtifact<SubtitleCue[]>(context.WorkingDirectory, "cues.json");
            if (cues is null || cues.Length == 0)
            {
                return null;
            }

            return TimingFingerprintGenerator.Generate(
                cues,
                runtimeMs,
                sourceFrameRate: null,
                subtitleRuntimeRatio: subtitles.RuntimeRatio ?? double.NaN);
        }
        catch
        {
            // Fingerprint attachment is best-effort; never fail draft assembly.
            return null;
        }
    }

    private static string FormatClock(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : ts.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string? ResolveImdbId(GenerationItemInfo? item)
    {
        if (item?.ProviderIds is not null)
        {
            foreach (var kvp in item.ProviderIds)
            {
                if ((string.Equals(kvp.Key, "imdb", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Key, "imdbId", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    return kvp.Value.Trim();
                }
            }
        }

        return string.IsNullOrWhiteSpace(item?.SeriesImdbId) ? null : item.SeriesImdbId.Trim();
    }

    private GenerationItemInfo RequireItem(GenerationStageContext context)
    {
        var item = _items.Resolve(context.Job.ItemId);
        if (item is null)
        {
            throw new InvalidOperationException(
                $"Item {context.Job.ItemId} could not be resolved in the library.");
        }

        return item;
    }

    private bool CanRunVision(GenerationConfig config, out string reason)
    {
        if (!config.LlmGenerationReady) { reason = "no LLM endpoint configured"; return false; }
        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Single explicit disclosure state for <c>meta.filteredContentSummary</c>:
    /// - trusted visual analysis evidence (see <see cref="HasSuccessfulVisionAnalysis"/>)
    ///   → omit any limitation;
    /// - otherwise, if ANY vision stage changed the recommendations — confirm
    ///   confirmed or dropped an entry (promotion keeps LLM provenance and a
    ///   drop removes the entry altogether), sweep added entries, or the
    ///   entries carry vision provenance — use the neutral "could not be
    ///   verified" note;
    /// - only when no vision decision affected the result is the subtitle-only
    ///   sentence truthful.
    /// </summary>
    private static VisionDisclosureState DetermineVisionDisclosure(
        string workDir, IReadOnlyList<FilterEntry> entries)
    {
        if (HasSuccessfulVisionAnalysis(workDir))
        {
            return VisionDisclosureState.VisionVerified;
        }

        return VisionStageChangedRecommendations(workDir, entries)
            ? VisionDisclosureState.VisionChangedUnverified
            : VisionDisclosureState.SubtitleOnly;
    }

    private static bool VisionStageChangedRecommendations(
        string workDir, IReadOnlyList<FilterEntry> entries)
    {
        if (entries.Any(e => e is not null && IsVisionDerivedProvenance(e)))
        {
            return true;
        }

        var confirm = ReadArtifact<VisionConfirmResult>(workDir, "vision-confirm.json");
        if (confirm is not null && (confirm.Confirmed > 0 || confirm.Dropped > 0))
        {
            return true;
        }

        // Sweep-added entries are recorded with vision-sweep provenance in
        // vision-sweep.json; check the artifact as well so scene merging cannot
        // hide the stage's effect on the recommendations.
        var sweepEntries = ReadArtifact<FilterEntry[]>(workDir, "vision-sweep.json");
        return sweepEntries is not null &&
               sweepEntries.Any(e => e is not null && IsVisionDerivedProvenance(e));
    }

    private static bool IsVisionDerivedProvenance(FilterEntry entry)
    {
        var source = entry.Provenance?.Source;
        return string.Equals(source, "vision-sweep", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(source, "vision-confirm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True only when a persisted vision artifact proves at least one visual
    /// analysis actually succeeded:
    /// - modern confirm checkpoint: its explicit <c>windowsAnalyzed</c>
    ///   counter is authoritative (recognizable verdicts only, so an explicit
    ///   zero is not reclassified through legacy counters);
    /// - legacy confirm checkpoint (counter absent): persisted positive
    ///   confirm/drop decisions are the only proof a verdict was parsed, while
    ///   unverified-only checkpoints prove nothing;
    /// - modern sweep checkpoint: its <c>vision-sweep-stats.json</c> summary
    ///   evidence sheet count is authoritative (independent of the legacy
    ///   candidate/status accounting, so parsed wrapped hits or error replies
    ///   with an empty array do not suppress the caveat);
    /// - legacy sweep checkpoint (stats file absent): only persisted sweep
    ///   hits count.
    /// Configuration toggles, trickplay presence, unverified candidates,
    /// empty hit lists and mere artifact presence are not proof of analysis.
    /// </summary>
    private static bool HasSuccessfulVisionAnalysis(string workDir)
    {
        var confirm = ReadArtifact<VisionConfirmResult>(workDir, "vision-confirm.json");
        if (confirm is not null)
        {
            if (confirm.WindowsAnalyzed is { } analyzedWindows)
            {
                if (analyzedWindows > 0)
                {
                    return true;
                }
            }
            else if (confirm.Confirmed > 0 || confirm.Dropped > 0)
            {
                return true;
            }
        }

        var sweepStats = ReadArtifact<VisionSweepStats>(workDir, "vision-sweep-stats.json");
        if (sweepStats is not null)
        {
            return sweepStats.SummaryEvidenceSheets > 0;
        }

        var legacyHits = ReadArtifact<VisionSweepHit[]>(
            workDir, VisionEvidenceBuilder.SweepHitsArtifact);
        return legacyHits is { Length: > 0 };
    }

    /// <summary>Entries as of before vision stages: wordlist + LLM outputs.</summary>
    private static List<FilterEntry> LoadPreVisionEntries(string workDir)
    {
        var wordlist = ReadArtifact<FilterEntry[]>(workDir, "wordlist.json")
            ?? Array.Empty<FilterEntry>();
        var llm = ReadArtifact<FilterEntry[]>(workDir, "llm.json")
            ?? Array.Empty<FilterEntry>();
        return wordlist.Concat(llm).ToList();
    }

    private static List<FilterEntry> LoadPostVisionEntries(string workDir)
    {
        var sweep = ReadArtifact<FilterEntry[]>(workDir, "vision-sweep.json");
        if (sweep is not null) return sweep.ToList();

        var confirm = ReadArtifact<VisionConfirmResult>(workDir, "vision-confirm.json");
        if (confirm is not null) return confirm.Entries.ToList();

        return LoadPreVisionEntries(workDir);
    }

    private sealed record LoadedSubtitleEvidence(
        SubtitleAnalysis? Analysis, bool LegacyArtifacts, int CueCount);

    private static string FormatRejections(IReadOnlyList<string>? rejections) =>
        rejections is { Count: > 0 }
            ? string.Join("; ", rejections.Take(6)) +
              (rejections.Count > 6 ? $"; (+{rejections.Count - 6} more)" : string.Empty)
            : "none";

    /// <summary>
    /// Loads the contract subtitle evidence block written by acquire-subtitles.
    /// Resumed legacy artifacts lack <c>subtitle-analysis.json</c>: when the old
    /// acquire-stage detail names the source, reconstruct the block from cues
    /// with <c>checksPassed=false</c>; when the source is UNKNOWN, omit the
    /// subtitles block entirely instead of guessing (vision evidence still
    /// stands and language coverage stays <c>partial</c>).
    /// </summary>
    private static LoadedSubtitleEvidence LoadSubtitleEvidence(
        GenerationStageContext context, GenerationItemInfo item)
    {
        var persisted = ReadArtifact<SubtitleAnalysis>(context.WorkingDirectory, "subtitle-analysis.json");
        if (persisted is not null && !string.IsNullOrWhiteSpace(persisted.Source))
        {
            return new LoadedSubtitleEvidence(persisted, LegacyArtifacts: false, persisted.CueCount);
        }

        var cues = ReadArtifact<SubtitleCue[]>(context.WorkingDirectory, "cues.json")
                   ?? Array.Empty<SubtitleCue>();
        var source = InferLegacySource(context);
        if (source is null)
        {
            return new LoadedSubtitleEvidence(null, LegacyArtifacts: true, cues.Length);
        }

        return new LoadedSubtitleEvidence(
            SubtitleQualityGate.FromCues(cues, item.RuntimeMs, source, null),
            LegacyArtifacts: true,
            cues.Length);
    }

    /// <summary>Returns null when old artifacts do not prove the subtitle source.</summary>
    private static string? InferLegacySource(GenerationStageContext context)
    {
        if (context.CompletedStages.TryGetValue("acquire-subtitles", out var state) &&
            state.Detail is { Length: > 0 } detail)
        {
            if (detail.Contains("via Subtitlecat", StringComparison.OrdinalIgnoreCase))
            {
                return "subtitlecat";
            }

            if (detail.Contains("via Embedded", StringComparison.OrdinalIgnoreCase))
            {
                return "embedded";
            }
        }

        return null;
    }

    /// <summary>
    /// Truthful vision evidence: a stage "ran" only when it was enabled, an LLM
    /// endpoint was available, trickplay sheets existed AND it actually scanned
    /// something. Skipped stages, missing sheets, zero analyzed windows/sheets
    /// and fully failed scans all report false.
    /// </summary>
    private FilterVisionAnalysis BuildVisionAnalysis(
        GenerationStageContext context, bool sheetsAvailable, TrickplaySheetSet? set)
    {
        var config = context.Config;
        var canRun = CanRunVision(config, out _);
        var confirm = ReadArtifact<VisionConfirmResult>(context.WorkingDirectory, "vision-confirm.json");
        var sweepStats = ReadArtifact<VisionSweepStats>(context.WorkingDirectory, "vision-sweep-stats.json");

        var confirmRan = false;
        if (canRun && config.VisionConfirmEnabled && sheetsAvailable && confirm is not null)
        {
            confirmRan = confirm.WindowsAnalyzed is int windows
                ? windows > 0
                : confirm.Confirmed > 0 || confirm.Dropped > 0; // legacy checkpoint evidence
        }

        var sweepRan = false;
        if (canRun && config.VisionSweepEnabled && sheetsAvailable)
        {
            if (sweepStats is not null)
            {
                sweepRan = sweepStats.SheetsAnalyzed > 0;
            }
            else
            {
                // Legacy checkpoint without stats: only persisted vision output proves a scan happened.
                var legacySweep = ReadArtifact<FilterEntry[]>(context.WorkingDirectory, "vision-sweep.json");
                var legacyHits = ReadArtifact<VisionSweepHit[]>(
                    context.WorkingDirectory, VisionEvidenceBuilder.SweepHitsArtifact);
                sweepRan = (legacySweep is not null &&
                            legacySweep.Any(e => e is not null && IsVisionDerivedProvenance(e))) ||
                           legacyHits is { Length: > 0 };
            }
        }

        int? framesScanned = null;
        if (confirmRan || sweepRan)
        {
            var tilesPerSheet = sheetsAvailable && set is not null ? set.TileWidth * set.TileHeight : 0;
            var sheets = (sweepRan ? sweepStats?.SheetsAnalyzed ?? 0 : 0) +
                         (confirmRan ? confirm?.SheetsScanned ?? 0 : 0);
            if (tilesPerSheet > 0 && sheets > 0)
            {
                framesScanned = tilesPerSheet * sheets;
            }
        }

        return new FilterVisionAnalysis
        {
            ConfirmRan = confirmRan,
            SweepRan = sweepRan,
            SheetsAvailable = sheetsAvailable,
            FramesScanned = framesScanned
        };
    }

    /// <summary>LLM configuration identity recorded in llm-stage.json so a resumed job whose config changed cannot claim the old run.</summary>
    internal static string LlmConfigFingerprint(GenerationConfig config) =>
        $"{(config.LlmGenerationReady ? "ready" : "not-ready")}|" +
        $"{(config.LlmProvider ?? string.Empty).Trim().ToLowerInvariant()}|" +
        $"{(config.LlmModel ?? string.Empty).Trim()}|" +
        $"{(config.LlmEndpointUrl ?? string.Empty).Trim()}";

    /// <summary>
    /// True only when the LLM stage's OWN recorded evidence proves successful
    /// chunks ran under the CURRENT configuration. Missing legacy evidence,
    /// all-failed/all-unparseable chunks and config changes all yield false.
    /// </summary>
    private static bool LlmEvidenceClaimsRun(LlmStageEvidence? evidence, GenerationConfig config) =>
        config.LlmGenerationReady &&
        evidence is { Ran: true, SucceededChunks: > 0 } &&
        string.Equals(evidence.ConfigFingerprint, LlmConfigFingerprint(config), StringComparison.Ordinal);

    /// <summary>True when the LLM stage is deliberately required (configured AND non-language categories requested).</summary>
    private static bool LlmStageRequired(GenerationConfig config, IReadOnlyList<string> requestedCategories) =>
        config.LlmGenerationReady &&
        requestedCategories.Any(c => !string.Equals(c, CategoryActions.Language, StringComparison.Ordinal));

    /// <summary>
    /// Coverage-complete LLM evidence (review 3 item 2): every chunk succeeded
    /// under the current configuration. Missing/mismatched/partial evidence is
    /// not complete, even if the subtitle gate itself passed.
    /// </summary>
    private static bool LlmEvidenceFullySucceeded(LlmStageEvidence? evidence, GenerationConfig config) =>
        LlmEvidenceClaimsRun(evidence, config) &&
        evidence is { TotalChunks: > 0, FailedChunks: 0, UnparseableChunks: 0 } &&
        evidence.SucceededChunks == evidence.TotalChunks;

    private static FilterAnalysis ToFilterAnalysis(
        SubtitleAnalysis? subtitles, FilterVisionAnalysis vision) => new()
    {
        Subtitles = subtitles is null
            ? null
            : new FilterSubtitlesAnalysis
            {
                Source = subtitles.Source,
                Language = subtitles.Language,
                CueCount = subtitles.CueCount,
                DialogueWordCount = subtitles.DialogueWordCount,
                FirstCueMs = subtitles.FirstCueMs,
                LastCueMs = subtitles.LastCueMs,
                RuntimeRatio = subtitles.RuntimeRatio,
                ChecksPassed = subtitles.ChecksPassed
            },
        Vision = vision
    };

    /// <summary>
    /// Coverage tells the truth about what was analyzed:
    /// - language: <c>complete</c> ONLY when the shared subtitle gate passed,
    ///   otherwise <c>partial</c> (requested) or <c>notAnalyzed</c> (not requested);
    /// - a visual category: <c>partial</c> only when a subtitle LLM pass or a
    ///   vision stage that covers it really ran, otherwise <c>notAnalyzed</c>.
    ///   Vision confirm/sweep cover sexNudity and violence (their prompts only
    ///   classify sexual/nudity/violence); substances and misc are subtitle-LLM only.
    /// </summary>
    private static CoverageInfo BuildCoverage(
        GenerationStageContext context,
        SubtitleAnalysis? subtitles,
        bool llmRan,
        bool confirmRan,
        bool sweepRan,
        bool llmCoverageSatisfied)
    {
        var categories = context.Job.RequestedCategories;

        var language = !categories.Contains(CategoryActions.Language)
            ? "notAnalyzed"
            : subtitles?.ChecksPassed == true && llmCoverageSatisfied
                ? "complete"
                : "partial";

        string VisualCoverageFor(string category)
        {
            if (!categories.Contains(category))
            {
                return "notAnalyzed";
            }

            var visionCovers = category is CategoryActions.SexNudity or CategoryActions.Violence &&
                               (confirmRan || sweepRan);
            return llmRan || visionCovers ? "partial" : "notAnalyzed";
        }

        return new CoverageInfo
        {
            Language = language,
            SexNudity = VisualCoverageFor(CategoryActions.SexNudity),
            Violence = VisualCoverageFor(CategoryActions.Violence),
            Substances = VisualCoverageFor(CategoryActions.Substances),
            Misc = VisualCoverageFor(CategoryActions.Misc)
        };
    }

    /// <summary>
    /// Review 3 item 4 correction: when the word list and the LLM flag the
    /// same cue, merge ONE language mute ONLY when the union of both spans is
    /// at most 1.5x the word-list cue span. The merged entry gets the higher
    /// severity and the union span; the LLM entry is dropped only if the
    /// resulting merged entries fully cover its span (otherwise it is kept
    /// unchanged with its own timing/severity). When the union exceeds 1.5x
    /// the word-list cue, BOTH entries are kept unchanged — overlapping mutes
    /// are harmless, and nothing either source muted is un-muted. This also
    /// guarantees every millisecond muted before dedupe stays muted after it
    /// with at least the same maximum severity.
    /// </summary>
    internal static List<FilterEntry> DedupeLanguageEntries(IReadOnlyList<FilterEntry> entries)
    {
        var indexed = entries
            .Select((entry, index) => (Entry: entry, Index: index))
            .Where(x => x.Entry is not null)
            .ToList();

        var wordlistByIndex = new Dictionary<int, FilterEntry>();
        var llmByIndex = new Dictionary<int, FilterEntry>();
        var otherByIndex = new Dictionary<int, FilterEntry>();
        foreach (var (entry, index) in indexed)
        {
            if (!IsLanguageMute(entry))
            {
                otherByIndex[index] = entry;
                continue;
            }

            if (IsSource(entry, "wordlist"))
            {
                wordlistByIndex[index] = entry;
            }
            else if (IsSource(entry, "llm"))
            {
                llmByIndex[index] = entry;
            }
            else
            {
                otherByIndex[index] = entry;
            }
        }

        var mergedWordlist = wordlistByIndex
            .ToDictionary(kv => kv.Key, kv => CloneEntry(kv.Value, kv.Value.StartMs, kv.Value.EndMs));
        var droppedLlmIndices = new HashSet<int>();
        foreach (var (llmIndex, llm) in llmByIndex)
        {
            var mergedEntries = new List<FilterEntry>();
            foreach (var (wordlistIndex, baseWordlist) in wordlistByIndex)
            {
                if (!OverlapsAtLeastHalf(baseWordlist, llm))
                {
                    continue;
                }

                var current = mergedWordlist[wordlistIndex];
                var wordlistDuration = Math.Max(0, baseWordlist.EndMs - baseWordlist.StartMs);
                var unionStart = Math.Min(current.StartMs, llm.StartMs);
                var unionEnd = Math.Max(current.EndMs, llm.EndMs);
                var unionDuration = Math.Max(0, unionEnd - unionStart);
                if (wordlistDuration <= 0 || unionDuration > wordlistDuration * 1.5)
                {
                    // Too long to merge: keep BOTH entries unchanged for this pair.
                    continue;
                }

                var merged = CloneEntry(current, unionStart, unionEnd);
                merged.Severity = Math.Max(current.Severity, llm.Severity);
                mergedWordlist[wordlistIndex] = merged;
                mergedEntries.Add(merged);
            }

            if (mergedEntries.Count > 0 && CoversSpan(mergedEntries, llm.StartMs, llm.EndMs))
            {
                droppedLlmIndices.Add(llmIndex);
            }
        }

        var result = new List<FilterEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is null)
            {
                continue;
            }

            if (wordlistByIndex.ContainsKey(i))
            {
                result.Add(mergedWordlist[i]);
            }
            else if (llmByIndex.ContainsKey(i))
            {
                if (!droppedLlmIndices.Contains(i))
                {
                    result.Add(CloneEntry(entries[i], entries[i].StartMs, entries[i].EndMs));
                }
            }
            else if (otherByIndex.ContainsKey(i))
            {
                result.Add(entries[i]);
            }
        }

        return result;
    }

    private static bool IsSource(FilterEntry entry, string source) =>
        string.Equals(entry.Provenance?.Source, source, StringComparison.OrdinalIgnoreCase);

    private static bool CoversSpan(IReadOnlyList<FilterEntry> entries, long startMs, long endMs)
    {
        var cursor = startMs;
        foreach (var entry in entries.OrderBy(e => e.StartMs).ThenBy(e => e.EndMs))
        {
            if (entry.EndMs <= cursor)
            {
                continue;
            }

            if (entry.StartMs > cursor)
            {
                return false;
            }

            cursor = Math.Max(cursor, entry.EndMs);
            if (cursor >= endMs)
            {
                return true;
            }
        }

        return cursor >= endMs;
    }

    private static bool IsLanguageMute(FilterEntry entry) =>
        string.Equals(entry.Category, CategoryActions.Language, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase);

    private static bool OverlapsAtLeastHalf(FilterEntry a, FilterEntry b)
    {
        var overlap = Math.Min(a.EndMs, b.EndMs) - Math.Max(a.StartMs, b.StartMs);
        if (overlap <= 0)
        {
            return false;
        }

        var minDuration = Math.Min(a.EndMs - a.StartMs, b.EndMs - b.StartMs);
        return minDuration > 0 && overlap / (double)minDuration >= 0.5;
    }

    private static FilterEntry CloneEntry(FilterEntry e, long startMs, long endMs) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = e.RecommendedAction,
        Category = e.Category,
        Subcategory = e.Subcategory,
        Severity = e.Severity,
        Label = e.Label,
        Provenance = e.Provenance
    };

    /// <summary>
    /// Final schema-validity pass for the assembled draft (spec §3.2 — the
    /// Community registry rejects any entry without 0 &lt;= startMs &lt; endMs
    /// and rejects endMs beyond the edition runtime; the local loader
    /// quarantines such documents). Drops degenerate spans, clamps to the
    /// known runtime when there is one, sorts by startMs and splits intervals
    /// over the 600 s cap.
    /// </summary>
    internal static List<FilterEntry> NormalizeForDraft(IEnumerable<FilterEntry> entries, long runtimeMs)
    {
        var normalized = new List<FilterEntry>();
        foreach (var e in entries.OrderBy(e => e.StartMs).ThenBy(e => e.EndMs))
        {
            var start = Math.Max(0, e.StartMs);
            var end = e.EndMs;
            if (runtimeMs > 0 && end > runtimeMs)
            {
                end = runtimeMs; // clamp to the edition runtime
            }

            if (end <= start)
            {
                continue; // degenerate span (zero-length/reversed/beyond runtime) — not publishable
            }

            if (end - start > MaxIntervalMs)
            {
                while (start < end)
                {
                    var chunkEnd = Math.Min(start + MaxIntervalMs, end);
                    normalized.Add(CloneEntry(e, start, chunkEnd));
                    start = chunkEnd;
                }
            }
            else if (start != e.StartMs || end != e.EndMs)
            {
                normalized.Add(CloneEntry(e, start, end));
            }
            else
            {
                normalized.Add(e);
            }
        }

        return normalized;
    }

    private static T RequireArtifact<T>(string dir, string name)
    {
        return ReadArtifact<T>(dir, name)
            ?? throw new InvalidOperationException($"{name} missing — resume state broken.");
    }

    private static T? ReadArtifact<T>(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), ArtifactJson)
            : default;
    }

    private static void WriteArtifact<T>(string dir, string name, T value)
    {
        File.WriteAllText(Path.Combine(dir, name), JsonSerializer.Serialize(value, ArtifactJson));
    }

    private static void TryDeleteArtifact(string dir, string name)
    {
        try
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort — failure to remove a stale artifact must not mask the stage failure
        }
    }
}
