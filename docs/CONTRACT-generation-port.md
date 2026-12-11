# Generation Port Contract (PLG-100 / #34 — Workstream B)

Batch contract for the TS→C# generation pipeline port. Each module has exactly
one owner; everything not listed is lead-owned. Reference spec:
`docs/ARCHITECTURE-v2.md` §6 (v0.2.4), normative porting rules §6.3.

## Shared types (LEAD-OWNED — code against, never edit)

`src/AngelFin.Plugin/Generation/Pipeline/GenerationModels.cs`:
- `SubtitleCue(int Index, long StartMs, long EndMs, string Text)`
- `LlmEntryCandidate(long StartMs, long EndMs, string Category, int Severity, string? Subcategory, string? Label, string? Action)`
- `CategoryActions` — categories `language, sexNudity, violence, substances, misc`;
  `DefaultActionFor` (language→mute, else skip); `ResolveAction(category, explicitAction)`
  (explicit mute/skip overrides, unknown/null → default); `PromptCategoryList()`.
- `TrickplayFrame(long TimestampMs, string SheetPath, int TileIndex, int TileRow, int TileColumn)`
- `CoverageGateDecision(double SkipCoverage, bool ExceedsWarning, bool ExceedsHardCap, IReadOnlyList<string> Messages)`
  — warning 0.15, hard cap 0.30.

Schema-v1 entries use the existing `Filters.FilterEntry` (`startMs`, `endMs`,
`recommendedAction`, `category`, `subcategory`, `severity` 1–5, `label`,
`provenance`). Drafts are filter documents: `schemaVersion: "1.0"`, `title`,
`mediaType`, `source`, `filters[]`, optional `year`.

## Pipeline stages (lead-owned core)

`Generation/Pipeline/GenerationPipeline.cs` implements `IGenerationPipeline`
(replaces `NotConfiguredGenerationPipeline`). Stages, each checkpointed by the
runner; artifacts persisted as JSON in the job `WorkingDirectory` so resume
rebuilds state from completed stages:

1. `acquire-subtitles` — existing `Generation/Subtitles/SubtitleAcquisitionService`
   → cues via ported subtitle parser → `cues.json`
2. `wordlist-classify` — wordlist classifier → language mute entries → `wordlist.json`
3. `llm-classify` — only if LLM configured and LLM categories requested
   (lenient parse + action resolve) → `llm.json`
4. `vision-confirm` — only if trickplay sheets exist (§6.2) → `vision-confirm.json`
5. `vision-sweep` — only if enabled and LLM configured → `vision-sweep.json`
6. `merge-scenes` — same-category skip merge ≤ 60s gap; language/mute never merge
7. `assemble-draft` — sort by startMs, enforce ≤600s intervals (split larger),
   apply coverage gates, write schema-v1 draft; final stage returns `DraftPath`.

## Module ownership

| Owner | Paths (exclusive) |
|---|---|
| Agent L | `src/.../Generation/Analysis/Llm/**`, its tests |
| Agent T | `src/.../Generation/Analysis/Trickplay/**`, its tests |
| Agent W | `src/.../Generation/Analysis/{SubtitleParser,WordlistClassifier,SceneMergeService,DraftCoverageGates}.cs`, its tests |
| Agent V (wave 2) | `src/.../Generation/Analysis/Vision/**`, its tests |
| Agent F (wave 2) | `tests/Fixtures/Generation/**`, cross-language harness scripts |
| Agent G (wave 3) | gate-matrix tests, `docs/GATE-REVIEW-GENERATION.md` |
| Lead | `Generation/Pipeline/**`, DI/registration, `Directory.Build.props`, docs/backlog |

## Signatures the lead codes against

```csharp
// SubtitleParser (port of AngelFinApp/src/lib/subtitle-parser.ts — EXACT behavior)
public static class SubtitleParser {
    public static IReadOnlyList<SubtitleCue> Parse(string srtText);          // SRT + VTT
}

// WordlistClassifier (port of classifiers/wordlist.ts — CPU-only, no LLM, §6.1)
public static class WordlistClassifier {
    public static IReadOnlyList<Filters.FilterEntry> Classify(
        IReadOnlyList<SubtitleCue> cues);
}

// SceneMergeService (§6.3: same-category skips merge over gaps ≤ 60s; never language/mute)
public sealed class SceneMergeService {
    public SceneMergeResult Merge(IReadOnlyList<Filters.FilterEntry> entries, int mergeGapMs = 60000);
}
public sealed record SceneMergeResult(IReadOnlyList<Filters.FilterEntry> Entries, int MergedCount);

// DraftCoverageGates (§6.3/§7: 15% warn / 30% hard cap at draft time)
public static class DraftCoverageGates {
    public static CoverageGateDecision Evaluate(
        IReadOnlyList<Filters.FilterEntry> entries, long runtimeMs);
}

// LlmResponseParser (§6.3: NEVER JsonSerializer.Deserialize on a raw reply)
public static class LlmResponseParser {
    public static string StripThinkBlocks(string reply);
    public static IReadOnlyList<LlmEntryCandidate> ExtractEntryCandidates(string reply);
}

// LlmChatClient (OpenAI-compatible chat completions; model auto-detect exists in Config/LlmModelProbe)
public sealed class LlmChatClient {
    public Task<string> CompleteAsync(string endpointUrl, string model, string apiKey,
        string systemPrompt, string userPrompt, CancellationToken ct);   // returns message content
}

// TrickplaySheetReader (§6.2: read Jellyfin trickplay sheets from the data dir, NO HTTP,
// use ACTUAL tile dimensions/interval/thumbnail count from the trickplay metadata — never defaults)
public sealed class TrickplaySheetReader {
    public TrickplaySheetSet? Locate(string jellyfinDataPath, string itemId);
    public IReadOnlyList<TrickplayFrame> FramesBetween(TrickplaySheetSet set, long startMs, long endMs);
    public string SheetBase64(TrickplaySheetSet set, int sheetIndex);    // data: URL payload for the vision model
}
public sealed record TrickplaySheetSet(string ItemId, string Directory, int TileWidth, int TileHeight,
    int IntervalMs, int ThumbnailCount, IReadOnlyList<string> SheetPaths);
```

## Normative porting rules (§6.3)

- Subtitle acquisition already ported (PLG-107). Parser must reproduce the TS
  parser's cue-index/timestamp behavior exactly.
- Lenient LLM parsing: strip `<think>` blocks, extract objects/arrays with
  per-object regex; tolerate unescaped quotes and trailing prose. Never parse
  the raw reply as JSON.
- Classification contract: prompt category strings come from
  `CategoryActions.PromptCategoryList()`; a test must keep both sides in sync.
- Scene merging: same-category skips merge across gaps ≤ 60s (gap preference
  lives in the plugin, NOT published data); language/mute entries never merge.
- Coverage gates: skip coverage 15% warning / 30% hard cap applied when the
  draft is assembled (at draft time, not playback time).
- Trickplay: read sheets directly from Jellyfin's data directory (no HTTP);
  honor actual tile geometry from trickplay metadata, never assumed defaults.

## Repo discipline (all agents)

- Work in `~/Projects/AngelFin/angelfin-plugin` on `main`. Baseline: build clean,
  456/456 tests green, zero warnings (`TreatWarningsAsErrors` on).
- Build/test: `~/.dotnet/dotnet build && ~/.dotnet/dotnet test` (SDK is NOT on PATH).
- Commit ONLY your owned paths (list them explicitly in `git add`); NEVER
  `git add -A`/`add .`. `Directory.Build.props`, `docs/ARCHITECTURE-v2.md`,
  `docs/BACKLOG-plugin.md`, `Generation/Pipeline/**`, DI registration files,
  and all other agents' paths are FORBIDDEN.
- `git pull --rebase` immediately before every push. NEVER `git stash`,
  `git clean`, `git checkout <path>`, or `git restore` — siblings have live
  work in this tree.
- If the tree doesn't compile from sibling WIP, verify your own code in a
  scratch project under `/home/edb_spark/.hermes/cache/scratch/` — never
  delete or "fix" another agent's files.
- Reference repo `~/Projects/AngelFin/AngelFinApp` is READ-ONLY (legacy TS:
  `src/lib/generate-pipeline.ts`, `src/lib/vision-classifier.ts`,
  `src/lib/classifiers/{llm,wordlist}.ts`, `src/lib/subtitle-parser.ts`).
  Do not modify anything in it.
- Layering rule: analysis engines stay Jellyfin-agnostic — no Jellyfin SDK
  namespaces in `Generation/Analysis/**`.
- Commit message style: `feat(generation): ...` / `test(generation): ...`,
  reference the PLG id.
