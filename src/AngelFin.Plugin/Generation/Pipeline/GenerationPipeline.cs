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
        ILogger<GenerationPipeline> logger)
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
                "No subtitles available (embedded extraction and fallback both failed); cannot generate.");
        }

        var cues = SubtitleParser.Parse(result.SubtitleText!);
        if (cues.Count == 0)
        {
            return new GenerationStageOutcome(false,
                "Subtitle text acquired but no cues could be parsed.");
        }

        WriteArtifact(context.WorkingDirectory, "cues.json", cues);
        return new GenerationStageOutcome(true,
            $"Acquired {cues.Count} cue(s) via {result.Source}.");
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
            return new GenerationStageOutcome(true, $"LLM classification skipped: {why}.");
        }

        var cues = RequireArtifact<SubtitleCue[]>(context.WorkingDirectory, "cues.json");

        var entries = await LlmClassifier.ClassifyAsync(
            _llm, config.LlmEndpointUrl, config.LlmModel, cues, llmCategories, ct,
            config.LlmApiKey, config.LlmProvider)
            .ConfigureAwait(false);

        WriteArtifact(context.WorkingDirectory, "llm.json", entries);
        return new GenerationStageOutcome(true, $"{entries.Count} entry(ies) from LLM classification.");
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
            config.LlmProvider).ConfigureAwait(false);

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

        var sweep = await _visionSweep.SweepWithStatsAsync(
            set, config.LlmModel, config.LlmEndpointUrl, config.LlmApiKey, ct,
            config.LlmProvider).ConfigureAwait(false);
        var hits = sweep.Hits;
        var sweepEntries = _visionSweep.HitsToEntries(set, hits, current);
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
            $"{sweep.SheetsAnalyzed}/{sweep.SheetsTotal} sheet(s) analyzed{failedDetail}.");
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
        bool hasTrickplay, VisionDisclosureState visionDisclosure)
    {
        // §3.4 method disclosure: which analyzers actually ran. Vision is the
        // headline fact — a subtitles-only draft misses what isn't spoken.
        // A configured path is not the same as a path that ran: the vision
        // stages short-circuit to "done" when the item has no trickplay
        // sheets, so an item without trickplay must not claim vision.
        var visionAvailable = CanRunVision(config, out _) && hasTrickplay;
        var visionConfirm = visionAvailable && config.VisionConfirmEnabled;
        var visionSweep = visionAvailable && config.VisionSweepEnabled;
        var vision = visionConfirm || visionSweep;
        var llm = config.LlmGenerationReady;

        var methodBits = new List<string> { "subtitles" };
        if (llm) methodBits.Add("LLM");
        if (vision) methodBits.Add("vision");

        return new FilterMeta
        {
            Label = "Auto-generated (plugin)",
            Description = "Generated in-plugin from " + string.Join(" + ", methodBits) +
                (vision ? string.Empty : " — no vision analysis") +
                (decision is { ExceedsWarning: true } ? " — skip coverage warning" : "") + ".",
            Method = new FilterMethod
            {
                Vision = vision,
                Subtitles = true,
                Llm = llm,
                VisionConfirm = visionConfirm,
                VisionSweep = visionSweep,
                Model = config.LlmModel
            },
            Counts = new MetaCounts
            {
                Mute = entries.Count(e => string.Equals(e.RecommendedAction, "mute", StringComparison.OrdinalIgnoreCase)),
                Skip = entries.Count(e => string.Equals(e.RecommendedAction, "skip", StringComparison.OrdinalIgnoreCase))
            },
            FilteredContentSummary = FilteredContentSummaryBuilder.Build(entries, visionDisclosure)
        };
    }

    private GenerationStageOutcome ExecuteAssembleDraft(GenerationStageContext context)
    {
        var item = RequireItem(context);
        var entries = LoadPostVisionEntries(context.WorkingDirectory);

        // Normalize: sort by startMs, guarantee schema-valid spans (0 <=
        // startMs < endMs, entries clamped to the edition runtime) and split
        // any interval above the 600s cap (spec §3.2 — the loader quarantines
        // documents violating it; Community rejects them with 400).
        var normalized = NormalizeForDraft(entries, item.RuntimeMs ?? 0);

        // Coverage gates at draft time (§6.3/§7): 15% warn, 30% hard cap.
        var runtimeMs = item.RuntimeMs ?? 0;
        CoverageGateDecision? decision = null;
        if (runtimeMs > 0)
        {
            decision = DraftCoverageGates.Evaluate(normalized, runtimeMs);
            if (decision.ExceedsHardCap)
            {
                return new GenerationStageOutcome(false,
                    $"Draft rejected: skip coverage {decision.SkipCoverage:P0} exceeds the 30% hard cap. " +
                    string.Join(" ", decision.Messages));
            }
        }

        var config = context.Config;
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
            Coverage = BuildCoverage(context, decision),
            Meta = BuildDraftMeta(
                config, decision, normalized,
                hasTrickplay: _trickplay.Locate(_jellyfinDataPath, context.Job.ItemId) is not null,
                visionDisclosure: DetermineVisionDisclosure(context.WorkingDirectory, normalized))
        };

        var draftPath = Path.Combine(context.WorkingDirectory, DraftFileName);
        File.WriteAllText(draftPath, JsonSerializer.Serialize(doc, ArtifactJson));

        // Reviewer evidence: crop one trickplay frame per surviving vision hit
        // and write evidence/ + evidence.json next to the draft. The runner
        // uploads them to the Community revision after publishing (reviewer-only,
        // deleted when the reviewer approves/corrects/rejects).
        var evidenceFrames = VisionEvidenceBuilder.WriteFrames(
            context.WorkingDirectory, normalized, _trickplay.Locate(_jellyfinDataPath, context.Job.ItemId));
        var evidenceNote = evidenceFrames.Count > 0
            ? $"; {evidenceFrames.Count} evidence frame(s)"
            : string.Empty;

        var detail = decision is null
            ? $"Draft written with {normalized.Count} entry(ies); runtime unknown — coverage gates not evaluated{evidenceNote}."
            : decision.ExceedsWarning
                ? $"Draft written with {normalized.Count} entry(ies); skip coverage {decision.SkipCoverage:P0} (warning threshold){evidenceNote}."
                : $"Draft written with {normalized.Count} entry(ies); skip coverage {decision.SkipCoverage:P0}{evidenceNote}.";

        return new GenerationStageOutcome(true, detail, draftPath);
    }

    // ---- helpers ----------------------------------------------------------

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

    private static CoverageInfo BuildCoverage(GenerationStageContext context, CoverageGateDecision? decision)
    {
        var categories = context.Job.RequestedCategories;

        string CoverageFor(string category)
        {
            if (!categories.Contains(category)) return "notAnalyzed";
            return category == CategoryActions.Language
                ? "complete" // wordlist path is a complete pass over all cues
                : "partial"; // subtitle-based; visual evidence may be missing (§3.4)
        }

        return new CoverageInfo
        {
            Language = CoverageFor(CategoryActions.Language),
            SexNudity = CoverageFor(CategoryActions.SexNudity),
            Violence = CoverageFor(CategoryActions.Violence),
            Substances = CoverageFor(CategoryActions.Substances),
            Misc = CoverageFor(CategoryActions.Misc)
        };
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
}
