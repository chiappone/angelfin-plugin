# AngelFin Filter Synchronization (Waves 1–5 — manual timing, subtitle-anchor analysis, drift/edition detection, timing fingerprints, optional audio, benchmark tooling)

> Scope: Wave 1 (spec Priority 1) manual timing correction, Wave 2 (spec Priority 2)
> subtitle-anchor synchronization analysis, Wave 3 (spec Priority 3) linear drift
> estimation, edition-change detection, the scheduled analysis task and automation
> settings, Wave 4 (spec Priority 4) versioned timing fingerprints + Community
> contract, and Wave 5 (spec Priority 5) optional isolated audio provider,
> audio-landmark fingerprints, subtitle-audio validation, benchmark/diagnostic
> tooling and the final architecture/limitations assessment.
>
> Backward-compatibility assessment: see `docs/BACKWARD-COMPATIBILITY.md`.

## Goals and constraints

Filter synchronization lets a community filter authored against one release of a
movie or TV episode be aligned to a **different local release** of the same work by
transforming the filter timeline deterministically before playback enforcement.

Explicit non-goals / guarantees for every wave:

- **No LLM, no GPU, no external service.** All synchronization work is local and
  deterministic.
- **No media modification.** Only the in-memory filter timeline used to compile the
  playback plan is transformed; the media file is never touched.
- **No upload.** Results, manual offsets, file identities and local media paths stay
  on the server; nothing is sent to the Community registry.
- The original `FilterDocument` loaded from `data/angelfin/filters/` is never
  mutated; transformations produce new objects.

## Architecture

Pure engines live in `src/AngelFin.Plugin/Synchronization/` and carry **no
`MediaBrowser.*` references**:

| File | Responsibility |
|---|---|
| `SynchronizationModels.cs` | `SynchronizationState`, `SynchronizationMethod`, `SynchronizationKey`, `SynchronizationResult`, `ManualTimingAdjustment`, `SynchronizationContext`, `TimelineTransformSummary`, `SynchronizationApplication` |
| `SynchronizationSettings.cs` | `SynchronizationSettings` (defaults + `Clamp()`) and `SynchronizationSettingsStore` (tolerant load, atomic write) |
| `SynchronizationStore.cs` | `ISynchronizationStore` + `JsonSynchronizationStore` (one JSON file per result/manual record; tolerant load; atomic temp+replace writes) |
| `TimelineTransformer.cs` | Deterministic timeline transformation (validation, per-entry clamp/drop rules, cloning) |
| `FilterSynchronizationService.cs` | `IFilterSynchronizationService` + concrete `FilterSynchronizationService` (resolution precedence, manual CRUD) |
| `SynchronizationStatusFormatter.cs` | Pure UI label/format helpers (status, timing/speed adjustment, anchors, residuals, edition differences) |
| `FileIdentity.cs` | Local file identity hash (`path|size|mtime`, SHA-256; empty when unavailable) |
| `TextNormalizer.cs` | Wave 2: canonical normalization + wildcard/elongation/truncation matching |
| `AnchorExtractor.cs` | Wave 2: filter entries -> dialogue anchor candidates (wordlist pad recovery, generic-label rejection) |
| `SubtitleAnchorMatcher.cs` | Wave 2: anchor <-> local cue matching, ambiguity disambiguation, chronology/duplicate rules |
| `OffsetEstimator.cs` | Wave 2: weighted median, MAD, inlier consensus, residual percentiles, holdout validation |
| `ConfidenceModel.cs` | Wave 2: explainable confidence components, hard gates, status mapping, diagnostics JSON |
| `TimingOnlyMatcher.cs` | Wave 2: weaker wordlist timing-pattern matcher (report-only) |
| `SynchronizationAnalyzer.cs` | Wave 2: pure deterministic orchestrator (never throws except cancellation) |
| `SynchronizationAnalysisModels.cs` | Wave 2: request/outcome/anchor/match/estimate/confidence records |
| `ILocalSubtitleSource.cs` | Wave 2: pure local subtitle acquisition contract + `LocalSubtitleSet` |
| `JellyfinLocalSubtitleSource.cs` | Wave 2: embedded tracks + sidecars + optional subtitlecat fallback adapter |
| `DriftEstimator.cs` | Wave 3: constant-vs-linear drift study, robust weighted least-squares fit, known-ratio snapping hints, deterministic holdout model selection |
| `EditionChangeDetector.cs` | Wave 3: piecewise-constant change-point detection, jump location/delta, near-end note, piecewise holdout validation |
| `SynchronizationAnalysisQueue.cs` | Wave 3: persistent resumable cancellable queue (`analysis-queue.json`) + stats store (`analysis-stats.json`); Wave 5 adds optional `benchmarkId` on entries |
| `SynchronizationAnalysisTask.cs` | Wave 3: Jellyfin-agnostic scheduled task `AngelFin — Analyze Filter Timing` (bounded concurrency, progress, stats); Wave 5 drains benchmark entries without touching live stats |
| `Synchronization/Audio/AudioEnvelope.cs` | Wave 5: pure 100 Hz energy/dB envelope + normalised onset strength from mono PCM |
| `Synchronization/Audio/AudioAlignment.cs` | Wave 5: pure normalised cross-correlation, peak-ratio confidence, parabolic sub-frame refinement, fine PCM correlation |
| `Synchronization/Audio/IAudioSampleProvider.cs` | Wave 5: pure windowed PCM read contract + `GetEnvelopeAsync` helper |
| `Synchronization/Audio/AudioSyncProvider.cs` | Wave 5: optional audio fingerprint alignment + subtitle-audio validation (short-circuit when disabled) |
| `Synchronization/Audio/AudioEvidenceCombiner.cs` | Wave 5: pure audio-evidence/validation application to analyzer outcomes |
| `Synchronization/Audio/AudioFingerprintGenerator.cs` | Wave 5: deterministic audio-landmark fingerprint builder (onsets + coarse energy) |
| `Synchronization/Audio/FfmpegAudioSampleProvider.cs` | Wave 5: Jellyfin/FFmpeg window-decode adapter (timeout, bounded buffer, kill on cancel/timeout) |
| `Synchronization/SyncBenchmarkRunner.cs` | Wave 5: pure benchmark aggregation (counts, median/p95 error, false-positive rate, bounded report) |
| `Synchronization/SyncBenchmarkCoordinator.cs` | Wave 5: benchmark job files + final bounded report writer (never touches live results) |

Jellyfin-touching adapters live outside the Synchronization namespace:

- `src/AngelFin.Plugin/Execution/PlaybackEnforcementCoordinator.cs` — the only
  playback hook: builds a `SynchronizationContext` per session, calls
  `ApplyForPlayback` once before `CompilePlan`, logs the decision, and passes the
  transformed document to the plan compiler. Every other use of the timeline
  (bindings, title, audio) keeps the pre-sync timeline.
- `src/AngelFin.Plugin/Api/AngelFinSynchronizationController.cs` — the API surface
  (panel fragment, status, media candidates, manual set/reset, disable toggle,
  preview, settings, queue control/scan endpoints).
- `src/AngelFin.Plugin/Api/SynchronizationMediaCandidates.cs` — shared bounded
  local-media candidate resolver (TMDB movie / v3 episode matching; ≤ 50 rows).
- `src/AngelFin.Plugin/Scheduling/SynchronizationAnalysisJellyfinTask.cs` — concrete
  `ScheduledTaskAdapter` shell registered in `AngelFinServiceRegistrator`
  (`AddAngelFinScheduledTask<SynchronizationAnalysisTask>` + queue/stats singletons).
- `src/AngelFin.Plugin/Api/AngelFinCommunityController.cs` — best-effort
  `autoAnalyzeOnDownload` hook after a successful Community deploy (bounded to 50
  candidates, never blocks or fails the fetch).
- `scripts/sync-benchmark.py` — stdlib-only CLI driver for the benchmark endpoints
  (administrator API key header; never uploads; read-only against playback).

Wave 5 keeps every audio code path out of playback: `ApplyForPlayback` never touches
the audio provider (FFmpeg runs only from explicit analyze/reanalyze, the scheduled
analysis task, or benchmark entries).

### Pipeline placement

```
session event
  → ResolveMatch (EditionMatchService)
  → EffectiveTimeline.ForEpisode (v3 series only)
  → IFilterSynchronizationService.ApplyForPlayback(ctx, timeline)   ← Wave 1 hook
       ├─ settings.enabled gate
       ├─ manual record (precedence; disabled / stale-runtime checks)
       ├─ cached automatic result (opt-in gates) or identity
       └─ TimelineTransformer.Transform(...) → new FilterDocument COPY
  → PlaybackPlanCompiler.Compile(enforceTimeline, ...)
  → mute/skip engines → adapter
```

The transform runs **once per session** (when state is created); progress events
never re-transform the timeline.

## Data model and persistence

Layout under `DataPath/angelfin/synchronization/`:

```
settings.json                       SynchronizationSettings
results/<storageKey>.json           one SynchronizationResult per file
manual/<storageKey>.json            one ManualTimingAdjustment per file
analysis-queue.json                 persistent analysis queue + paused flag (+ benchmarkId entries)
analysis-stats.json                 cumulative + last-run summary statistics
benchmark/jobs/<benchmarkId>.json   Wave 5 benchmark job state (key fields only; no media paths)
benchmark/benchmark-<utc>.json      Wave 5 bounded benchmark report (no media paths) 
```

### Lookup identity

`SynchronizationKey(MediaItemId, MediaSourceId, EpisodeKey, FilterId, RevisionId)`

- `MediaSourceId` is `""` when unknown; `EpisodeKey` is `SxxEyy` for a series
  episode block (`""` for movies or blocks lacking numbers); `RevisionId` comes from
  the loaded document.
- `ToStorageKey()` sanitizes every component to `[A-Za-z0-9_.-]` (other characters
  become `_`), truncates to 96 chars, joins the five components with `|`, and appends
  a 16-char SHA-256 hex of the **raw** joined string. The hash suffix guarantees two
  keys that sanitize identically never alias.

### Invalidation rules

- `AlgorithmVersion` / `SettingsVersion` mismatch between a stored result and the
  current settings ⇒ the result is stale: dashboards still list it, but
  `ApplyForPlayback` refuses it (`note = "stale algorithm version"`).
- `RevisionId` differences are naturally separate keys; records never reuse across
  revisions, episodes, media sources or item ids.
- Local runtime difference > 1500 ms between the stored record (`LocalRuntimeMs`)
  and the playback snapshot ⇒ stale:
  - manual override: not applied, `State = ManualOverride`, `RequiresReview = true`
    (offset needs re-confirmation);
  - automatic result: not applied (`note = "cached result is stale"`).

### JSON contract

- `SynchronizationResult` and `ManualTimingAdjustment` use exact camelCase JSON field
  names (`mediaItemId`, `mediaSourceId`, `episodeKey`, `filterId`, `revisionId`,
  `status`, `method`, `offsetMs`, `scaleFactor`, `confidence`, `matchedAnchors`,
  `totalAnchors`, `medianResidualMs`, `p95ResidualMs`, `temporalCoverage`,
  `requiresReview`, `manualOverrideMs`, `algorithmVersion`, `analyzedAtUtc`,
  `settingsVersion`, `reviewReason`, `diagnosticsJson`, `approvedForEnforcement`,
  and the additive Wave-3 discontinuity fields `discontinuityReferenceMs`,
  `discontinuityLocalMs`, `discontinuityDeltaMs`, `discontinuitySegmentCount`; and
  the manual-record fields). `status`/`method` serialize as the enum **name**
  strings.
- Tolerant loading: corrupt/unreadable files are treated as absent with a warning,
  never an exception. Writes are atomic (`<file>.tmp` then overwrite move) and
  swallow IO errors with a warning.

## Manual timing correction (Wave 1)

Manual offsets are stored locally (never in the filter document). Positive =
move filter events **later**; precision is 1 ms.

- Dashboard controls: `+/- 100 ms`, `+/- 500 ms`, `+/- 1 s` deltas (applied to the
  displayed offset and POSTed as an absolute value), signed numeric entry,
  `Apply correction`, `Reset correction`, `Disable/Enable synchronization` toggle,
  and `Preview correction` showing original vs adjusted timestamps (up to 12
  entries). `Analyze timing` / `Reanalyze` buttons render disabled with a tooltip
  until W2 ships the analysis endpoint.
- Server-side bounds: `|offsetMs| <= settings.manualOffsetLimitMs` (default
  300,000 ms); out-of-range input returns 400 with a clear message.
- Precedence: a manual record always wins over a cached automatic result.

## Resolution precedence (`ApplyForPlayback`)

1. `Settings.Enabled == false` ⇒ identity (`"synchronization disabled"`).
2. Manual record for the key:
   - `Disabled` ⇒ identity (`"synchronization disabled for this record"`);
   - stale runtime (> 1500 ms) ⇒ identity with `State = ManualOverride`,
     `RequiresReview = true`;
   - otherwise transform with `scale = 1.0`, `offset = manual.OffsetMs`; state
     `ManualOverride`, method `Manual`; `RequiresReview = summary.ExcessiveClipping`.
3. Else cached automatic `SynchronizationResult`:
   - version mismatch ⇒ not applied (`"stale algorithm version"`);
   - automatic application requires `ReportOnly == false && AutoApplyHighConfidence
     == true`; otherwise identity with note
     `report-only: automatic correction <offset> ms not applied`;
   - gates: status ∈ {AlreadyAligned, ConstantOffset, LinearDrift}, not
     `RequiresReview`, confidence ≥ `MinConfidence`, |offset| ≤
     `MaxAutomaticOffsetMs`, |scale − 1| ≤ `MaxAutomaticScaleDelta` (automatic
     application limit only — never an analysis-validity gate), scaled result
     requires `EnableDriftCorrection`, runtime freshness ≤ 1500 ms;
   - `AlreadyAligned` ⇒ `Applied = false` but `State = AlreadyAligned` (no copy).
4. Else identity (`State = NotAnalyzed`).

The service never logs; decisions surface via `SynchronizationApplication.Note` and
the coordinator logs them once per session. All exceptions at the boundary degrade
to identity.

## Transformation math

Both start and end of every entry:

```
localMs = round(referenceMs * scaleFactor + offsetMs)   // double arithmetic, rounded once, AwayFromZero
```

Validation (reject ⇒ original document, `Rejected = true`, `Summary.AnyChange =
false`): finite `scaleFactor` with `0.9 ≤ scaleFactor ≤ 1.1` and `> 0`; `|offsetMs| ≤
1,000,000`. Effective runtime = `runtimeMs ?? timeline.Edition.RuntimeMs`; a
non-positive runtime disables the upper clamp (negatives still clamp to 0).

Per-entry rules in order (counts recorded in `TimelineTransformSummary`):

1. `newEnd <= 0` ⇒ drop (`DroppedBeforeStart`).
2. `newStart < 0` ⇒ clamp to 0 (`ClampedStarts`).
3. `newStart >= runtime` (runtime > 0) ⇒ drop (`DroppedAfterEnd`).
4. `newEnd > runtime` (runtime > 0) ⇒ clamp to runtime (`ClampedEnds`).
5. `newEnd <= newStart` ⇒ drop (`DroppedDegenerate`).
6. Else keep a fresh `FilterEntry` clone with copied provenance.

Metrics: `ClippedEntryRatio = clipped / max(TotalEntries, 1)`;
`ExcessiveClipping = ratio > excessiveClippingEntryRatio`; `AnyChange = (scale != 1
|| offset != 0) && TransformedEntries > 0`. When `AnyChange == false` the ORIGINAL
document instance is returned. The transformed document is a new `FilterDocument`
copying metadata by reference with a new `Entries` list; `Episodes = null`.

## Settings

| Property | Default | Meaning |
|---|---|---|
| `enabled` | true | master switch; false = no correction ever applied |
| `reportOnly` | true | automatic corrections analyzed/stored but not applied until opted in |
| `autoAnalyzeOnDownload` | false | analyze downloaded filters automatically (W2/W3) |
| `autoApplyHighConfidence` | false | apply high-confidence automatic results when reportOnly=false (W3) |
| `enableDriftCorrection` | false | allow linear scale corrections (W3) |
| `enableAudioAnalysis` | false | optional audio provider (W5) |
| `maxAutomaticOffsetMs` | 30000 | reject automatic offsets beyond this |
| `maxAutomaticScaleDelta` | 0.06 | automatic-application limit only: reject applying \|scaleFactor−1\| beyond this (not an analysis-validity gate) |
| `minConfidence` | 0.80 | minimum automatic confidence to apply |
| `backgroundAnalysisConcurrency` | 1 | scheduled analysis worker concurrency (W3) |
| `manualOffsetLimitMs` | 300000 | sanity bound for manual numeric entry |
| `excessiveClippingEntryRatio` | 0.10 | fraction of clipped/dropped entries that flags review |
| `algorithmVersion` | 1 | written into results |
| `settingsVersion` | 1 | bump invalidates cached results |
| `minMatchedAnchors` | 10 | W2: matched anchors gate |
| `minTemporalCoverage` | 0.60 | W2: inlier local span / runtime gate |
| `minInlierRatio` | 0.80 | W2: inlier ratio gate (also linear training inlier ratio gate) |
| `maxMedianResidualMs` | 200 | W2: median residual gate |
| `maxP95ResidualMs` | 500 | W2: p95 residual gate |
| `minHoldoutCoverage` | 0.60 | W2/W3: held-out coverage gate |
| `alreadyAlignedToleranceMs` | 50 | W2: `|offset| ≤` ⇒ AlreadyAligned |
| `minInlierToleranceMs` / `maxInlierToleranceMs` | 150 / 400 | W2: consensus tolerance clamp |
| `enableTimingOnlyMatching` | false | W2: allow timing-only fallback |
| `enableSubtitlecatFallbackForSync` | false | W2: allow network subtitle fallback |
| `fingerprintMinMatchedAnchors` | 6 | W4: matched-window gate for fingerprint evidence (clamp 1..32) |
| `ffmpegPath` | `""` | W5: optional FFmpeg executable path fallback when the server media encoder path is unavailable |
| `audioMinConfidence` | 0.5 | W5: minimum composite audio alignment confidence (clamp 0..1); below = no result |
| `audioWindowCount` | 8 | W5: distributed audio windows per alignment/validation pass (clamp 1..16) |
| `audioWindowSeconds` | 30 | W5: requested audio window length seconds (clamp 5..120; decode capped at 30 s per call) |
| `audioValidationToleranceMs` | 250 | W5: tolerance between audio/subtitle offsets for agreement/validation (clamp 50..2000) |
| `driftMinAnchorsPerThird` | 2 | W3: minimum anchors in each runtime third for linear selection (clamp 0..100) |
| `editionChangeMinJumpMs` | 1500 | W3: minimum segment-median jump / complexity penalty basis (clamp 100..60000) |
| `editionChangeMinAnchorsPerSegment` | 4 | W3: minimum anchors per piecewise segment (clamp 2..100) |
| `editionChangeMinSegments` | 2 | W3: minimum accepted segments + recursion bound (`+4`, max 10; clamp 2..10) |
| `driftSnapTolerance` | 0.0008 | W3: ± scale tolerance for known frame-rate ratio snapping hints (clamp 0..0.01) |
| `timingOnlyMaxConfidence` | 0.60 | W3: timing-only confidence cap (clamp 0..1) |

`Clamp()` sanitizes: offsets ≥ 0, scale delta 0..0.5, confidence 0..1, concurrency
1..4, manual limit 0..3,600,000, clipping ratio 0..1, versions ≥ 1, analysis gates
(MinMatchedAnchors 1..1000, coverage/ratios 0..1, residuals ≥ 0, tolerances ≥ 0 with
max ≥ min), Wave-3 fields per the table above.

## API surface (`AngelFin/synchronization`, administrator-only)

| Method | Route | Purpose |
|---|---|---|
| GET | `/AngelFin/synchronization?filterId=…` | HTML fragment panel for the dashboard (no `<form>`, safe empty state) |
| GET | `/AngelFin/synchronization/status?filterId=…` | JSON `{ ok, filterId, results, manual }` |
| GET | `/AngelFin/synchronization/media?filterId=…` | JSON local media candidates (≤ 50 rows; paths local-only) |
| POST | `/AngelFin/synchronization/manual` | create/update absolute manual offset (`{ ok, manual }`) |
| POST | `/AngelFin/synchronization/manual/reset` | remove manual record (`{ ok, removed }`) |
| POST | `/AngelFin/synchronization/disable` | toggle per-record disable flag (`{ ok, manual }`) |
| GET | `/AngelFin/synchronization/preview` | summary + ≤ 12 original/adjusted sample entries |
| GET/POST | `/AngelFin/synchronization/settings` | read / partial update + `Clamp()` |
| GET | `/AngelFin/synchronization/queue` | JSON `{ ok, paused, autoAnalyzeOnDownload, counts {queued,running,done,failed,canceled,total}, stats }` |
| POST | `/AngelFin/synchronization/queue/pause` | persist `paused = true` (`{ ok, paused }`) |
| POST | `/AngelFin/synchronization/queue/resume` | persist `paused = false` (`{ ok, paused }`) |
| POST | `/AngelFin/synchronization/queue/cancel` | clear pending Queued entries only (`{ ok, canceled }`) |
| POST | `/AngelFin/synchronization/queue/scan` | enqueue up to `limit` (default 25, max 200) unprocessed loaded filter × local media candidates (`{ ok, enqueued }`); kicks the task when > 0 |
| POST | `/AngelFin/synchronization/benchmark` | Wave 5: enqueue a dry-run benchmark over loaded filters × local media candidates; JSON/form `{ limit? (default 50, max 200), filterIds?, scope?, groundTruths? }`; responds `{ ok, benchmarkId, total, enqueued, dryRun: true, status, note }` |
| GET | `/AngelFin/synchronization/benchmark/{id}` | Wave 5: benchmark job status `{ ok, benchmarkId, status, totalItems, completedItems, reportFile, summary, summaryText, dryRun: true, playbackChanged: false, note }` |

All handlers accept form or JSON bodies where applicable, resolve services null-safely,
swallow failures as empty/error JSON, and require `Policies.RequiresElevation` (the
plugin's global authorization convention applies too).

## Dashboard UI

- The Filters table keeps its six columns; each row's Actions cell gains a `Timing`
  button (`class='btn btn-s af-sync-open'`, `data-filter-id`).
- Below the table, inside the same card body, an empty
  `<div id='afSyncPanel' class='af-sync-panel'></div>` receives the fetched panel
  fragment.
- `AngelFinSettingsPage.js` delegates `.af-sync-open` and `data-af-sync-action`
  clicks on the embedded filters scope (with a `data-sync-bound` idempotence guard),
  posts JSON with the web client's Authorization header, and re-renders from the
  server. Buttons are `type='button'`; the panel never contains `<form>` tags
  (nested forms inside `<form id="AfCfgForm">` are dropped by the HTML parser).
- Panel content: `Automatic Synchronization` heading, summary rows (Status, Method,
  Timing adjustment, Speed adjustment, Matched anchors, Median error, Edition
  differences), `Not analyzed yet` when no analysis exists, manual controls, and an
  expandable `Diagnostic details` block. For `PossibleDifferentEdition` a warning
  line renders (`warning: possible different edition — automatic correction withheld;
  detected a 45.4 s timing change near 01:04:00`) and Edition differences reads
  `Possible different edition (Δ 45.4 s near 01:04:00)`.
- Panel queue block (`Background analysis`): queue counts + last-run summary line,
  plus `Pause analysis`, `Resume analysis`, `Cancel pending` and `Analyze unprocessed
  filters` buttons (`data-af-queue-action`, delegated in `bindSync`).
- Timing settings section hosts the admin `Filter synchronization` block with an input
  for every synchronization setting (`afSyncCfg-<camelCaseKey>` ids), its OWN
  `Save synchronization settings` button posting JSON to
  `POST /AngelFin/synchronization/settings` (no PluginConfiguration/footer involvement),
  and a report-only helper line. No new nav section: nav order stays connection →
  dashboard → enforcement → timing → categories → generation → users → advanced.
- CSS lives in `AngelFinDashboard.css` and is mirrored inside the settings page's
  embedded `<style>` block scoped under `#AngelFinSettingsPage .af-embed`.

## Wave 2 — subtitle-anchor analysis (spec Priority 2)

Wave 2 calibrates an existing filter document against the LOCAL media copy using a
locally acquired subtitle track. No LLM, no GPU, no external synchronization service,
no media modification, no upload; analysis runs on the Jellyfin server and the
analyzer is pure/deterministic (no `MediaBrowser.*` references).

### Anchor extraction (`AnchorExtractor`)

- Candidate entries: any entry whose `label` normalizes to a distinctive dialogue
  string — normalized length ≥ 8 characters, ≥ 2 alphanumeric tokens, and not a
  generic label (`profanity`, `language`, `strong language`, `dialogue`, `mute`,
  `swearing`, `language - profanity`, `sexual references`).
- `provenance.source == "wordlist"`: the label IS the exact cue text and the entry was
  built as `cue.StartMs - 120 .. cue.EndMs + 120`; `WordlistClassifier.CuePadMs` (120)
  is public and the reference cue start is `entry.StartMs + CuePadMs`. Weight =
  `min(1.0, tokens / 6.0)` plus a small uniqueness bonus (never above 1.0).
- Other provenance (llm, vision-sweep, imported, review, null): the label may be a
  summary, not cue text — flagged `LowerConfidence`, weight 0.5, reference start is
  the entry's own start (no pad assumed).
- Anchors are ordered by reference time (deterministic tie-breaks); fewer than the
  configured minimum still runs and records `TotalAnchors`.

### Normalization (`TextNormalizer`)

Canonical form: lowercase; typographic quotes/apostrophes to ASCII; strip HTML tags;
strip fully enclosed hearing-impaired annotations `[...]` / `(...)`; strip `>>`/`<<`,
music glyphs and leading speaker dashes; replace every non `[a-z0-9]` character with
a space; collapse spaces; trim (empty → null / unusable). A second "match form"
preserves `* # @ $ %` so masked profanity (`f*ck`, `sh*t`, `f**k`) matches via
`[*#@$%]+ -> [a-z0-9]{0,3}` (symmetric; masked-vs-masked spellings compare against the
mask-less form). Matching order: exact canonical → wildcard → elongation collapse
(runs of ≥ 3 identical letters collapse to 1) → ellipsis truncation prefix on ≥ 2
tokens. Wildcard/prefix matching requires ≥ 2 tokens; a single word never matches by
loose containment. Anchor matching runs in memory — no raw cue text is persisted in
results or diagnostics.

### Matching (`SubtitleAnchorMatcher`)

Exact canonical index plus a first-token prefix bucket for wildcard/elongated/ellipsis
anchors. 0 candidates → unmatched; 1 → accepted with `offset = cue.StartMs - reference`;
> 1 → ambiguous. Ambiguity disambiguation: preliminary weighted-median offset over the
unambiguous matches (≥ 3 required, else ambiguous anchors are dropped); a candidate
survives when its offset is within `min(toleranceMs, max(150 ms, 2 × preliminary MAD))`
of that median — exactly one survivor resolves the anchor (weight × 0.6), several or
none drop it. A cue index is used by at most one anchor (highest weight wins, tie →
earlier reference anchor). Accepted matches must have strictly increasing local times
in reference order; contradictions drop the later match.

### Offset estimation (`OffsetEstimator`)

Weighted median (sorted offsets, first where cumulative weight ≥ half), MAD (weighted
median of absolute deviations), scaled MAD = 1.4826 × MAD. Consensus loop (≤ 5
iterations): tolerance = `clamp(max(minInlierToleranceMs, 3 × scaledMAD),
minInlierToleranceMs, maxInlierToleranceMs)` (defaults 150..400 ms); inliers = offsets
within tolerance of the current weighted median; recompute median until the set
stabilizes. Final offset = median of the final inlier set (rounded once). Residuals
over final inliers: median and p95 (nearest-rank). `inlierRatio = inliers / all`.
Holdout validation: deterministic every-5th split in reference order (indices 4, 9,
14, …); fit the remaining 80 % and compute `holdoutCoverage` over held-out anchors
within `max(300 ms, 2 × fitTolerance)`; the gate applies only when the holdout set has
≥ 3 anchors (else vacuous with `HoldoutInsufficient`). `Estimate` never throws; empty
input returns `EstimateResult.Insufficient`.

### Confidence + gates (`ConfidenceModel`)

Components (each clamped 0..1): `anchorScore = matched / max(minMatchedAnchors, 10)`,
`inlierScore = inlierRatio`, `coverageScore = temporalCoverage / max(minTemporalCoverage, 0.01)`,
`residualScore = 1 - medianResidual / max(maxMedianResidualMs, 1)`,
`p95Score = 1 - p95 / max(maxP95ResidualMs, 1)`,
`uniquenessScore = matched / max(matched + ambiguousDropped + duplicateCueDropped, 1)`,
`holdoutScore = holdoutCoverage ?? 1.0`.

`confidence = 0.20*anchorScore + 0.20*inlierScore + 0.15*coverageScore +
0.15*residualScore + 0.10*p95Score + 0.10*uniquenessScore + 0.10*holdoutScore`
(rounded to 4 decimals). Runtime unknown caps at 0.75; any matched anchor with
lower-confidence provenance multiplies by 0.85.

| setting | default | gate |
|---|---|---|
| `minMatchedAnchors` | 10 | matched anchors ≥ min |
| `minTemporalCoverage` | 0.60 | inlier local span / runtime ≥ min |
| `minInlierRatio` | 0.80 | inlier ratio ≥ min |
| `maxMedianResidualMs` | 200 | median residual ≤ max |
| `maxP95ResidualMs` | 500 | p95 residual ≤ max |
| `minHoldoutCoverage` | 0.60 | holdout coverage ≥ min (only with ≥ 3 holdout anchors) |
| `alreadyAlignedToleranceMs` | 50 | `|offset| ≤` ⇒ AlreadyAligned |
| `minInlierToleranceMs` / `maxInlierToleranceMs` | 150 / 400 | consensus tolerance clamp |
| `enableTimingOnlyMatching` | false | allow timing-only fallback |
| `enableSubtitlecatFallbackForSync` | false | allow network fallback |

Hard-gate failure halves the confidence and clamps it below 0.5; status becomes
`InsufficientEvidence` when matched < 3, total anchors < `minMatchedAnchors`, or there
are no local cues, otherwise `LowConfidence`. When all gates pass: `AlreadyAligned`
when `|offset| ≤ alreadyAlignedToleranceMs`, else `ConstantOffset` (LinearDrift /
PossibleDifferentEdition are W3). `DiagnosticsJson` is camelCase
`{"components":{...},"gates":{...}}` containing numeric metrics + failed gate names
only (≤ 4 KB, no cue text, no paths). Explaining rule: a high numeric score with a
failed gate is still LowConfidence.

### Analyzer orchestration (`SynchronizationAnalyzer`)

Pure and deterministic; accepts an injected clock (`Func<DateTimeOffset>?`, default
UtcNow). Pipeline: cancellation check → no cues ⇒ `InsufficientEvidence` → **Wave 4
evidence order: (1) valid `meta.synchronization` / `episodes[i].synchronization`
fingerprint → `FingerprintMatcher` → shared `OffsetEstimator` / drift / edition path
(method `SubtitleTimingFingerprint`) when the gates pass; (2) otherwise label
anchors** (`AnchorExtractor` → `SubtitleAnchorMatcher`; 0 matches and
`enableTimingOnlyMatching` ⇒ `TimingOnlyMatcher`) → `OffsetEstimator` →
`ConfidenceModel` → `SynchronizationResult` with `Method = SubtitleAnchors`,
`ScaleFactor = 1.0`, analyzer settings versions and `AnalyzedAtUtc`. Never writes to
the store (the service persists via `SaveResult`), never mutates the filter document,
never throws except caller cancellation. `RequiresReview` is true for LowConfidence /
InsufficientEvidence / PossibleDifferentEdition, a failed holdout gate, or when no
wordlist anchors exist (lower-confidence provenance only); `ReviewReason` names why.

### Timing-only mode (`TimingOnlyMatcher`)

For wordlist-only timelines with generic labels (no usable text anchors): reference
events are `language` entry start times; local events are the cue start times where
`WordlistClassifier.ClassifyWithMatches` fires. Pairwise differences (local −
reference) are histogrammed over ±600,000 ms in 100 ms bins; the peak bin is refined
with the median of differences within ±200 ms. Accepted only with ≥ 10 aligned events,
≥ 3 aligned reference events in each third of the runtime, and temporal coverage
≥ 0.5; confidence is capped at 0.6 and `RequiresReview = true`. `Method =
SubtitleTimingOnly` only applies to playback when `enableTimingOnlyMatching` is true
AND the result is approved.

### Local subtitle acquisition (`ILocalSubtitleSource` / `JellyfinLocalSubtitleSource`)

Order: embedded text tracks (via `IMultiTrackEmbeddedSubtitleProvider` in its
preference order, quality gate `SubtitleQualityGate.Evaluate(..., englishPreferred:
true)` must report `Usable`), then external sidecars beside the media file
(`Movie.srt`, `Movie.en.srt`, `.vtt`; deterministic order exact stem first, 4 MB
size cap), then — only when `enableSubtitlecatFallbackForSync` is true and
`ISubtitleAcquisitionService` is available — the subtitlecat fallback. Keys:
`embedded:<trackIndex>:<sha256(text)[..12]>`, `sidecar:<sha256(name|mtimeTicks|length)[..12]>`,
`subtitlecat:<sha256(text)[..12]>`. Never throws; failures log a warning and return
null. Raw subtitle text is never logged or persisted.

### Service + API wiring

`FilterSynchronizationService.AnalyzeAsync(key, itemId, runtimeMs, ct)` invalidates
the cached result, resolves the local subtitle set through `ILocalSubtitleSource`
(media path via an injected `Func<Guid,string?>`, null safe), resolves the filter
timeline via `AngelFinRuntime.Filters` + `EffectiveTimeline.ForEpisode`, runs the
analyzer and persists the result. Bounded by a static semaphore gate of
`backgroundAnalysisConcurrency` (default 1); cancellation throws
`OperationCanceledException` without storing. `ApproveAsync(key)` sets
`approvedForEnforcement` and persists; `Invalidate(key)` deletes only the cached
result (manual records untouched). `ApplyForPlayback` now also applies an approved
automatic result (bypassing the report-only opt-in gate and the review requirement,
but not the numeric gates: status, confidence, offset, scale, drift, freshness);
`SubtitleTimingOnly` results additionally require `enableTimingOnlyMatching`.

- `POST /AngelFin/synchronization/analyze` / `reanalyze` — run analysis (400 bad
  input, 503 service not wired / canceled, 404 unknown filter); `{ ok, result }`.
- `POST /AngelFin/synchronization/approve` — approve the stored result (404 when none).
- `GET /AngelFin/synchronization/settings` and the settings patch accept the new
  analyzer/threshold settings (clamped).
- Panel: `Analyze timing` / `Reanalyze` wired to the endpoints, `Apply correction`
  approves an automatic result (or posts the manual offset when a manual record is
  the active record), summary shows status (friendly labels incl. `High confidence`,
  `Already aligned`, `Low confidence — review`, `Insufficient evidence`,
  `Possible different edition`), method, matched anchors, median error, temporal
  coverage, review reason and approved-for-enforcement state.

### Wave 2 limitations (documented honestly)

- Linear drift and edition differences were not modeled in W2; Wave 3 below models
  both (drift model selection under the scale-delta gate; edition changes detected
  review-only).
- Subtitle-vs-audio alignment precision is ~±150 ms (mkv-offset's documented limit);
  the 150 ms minimum consensus tolerance accounts for it.
- A cut in the last ~12 % of a film can be missed by a single offset; Wave 3 detects
  it explicitly when enough anchors fall in the final 12 % (see below).
- Analysis is synchronous per request in W2 (bounded by a 120 s endpoint timeout);
  Wave 3 adds the scheduled queue.
- Timing-only matches are capped by `timingOnlyMaxConfidence` (default 0.6) and
  report-only until approved.

## Wave 3 — drift, edition detection, scheduled task and automation settings

### Drift model and estimation (`DriftEstimator`)

Model: `localMs = referenceMs * scaleFactor + offsetMs` applied to both start and end
of every entry by `TimelineTransformer` (double arithmetic, `AwayFromZero` rounded once
at the end). Input: ordered matched anchor pairs
`(ReferenceAnchorMs, LocalMs, Weight)` plus runtime and settings.

- **Constant hypothesis:** weighted median of `LocalMs - ReferenceAnchorMs` (the W2
  `OffsetEstimator` path).
- **Linear hypothesis:** weighted least-squares line through `x = ReferenceAnchorMs`,
  `y = LocalMs - ReferenceAnchorMs = (scale - 1) * x + offset`; slope
  `s = cov_w(x,y) / var_w(x)`, intercept `o = wmean(y) - s * wmean(x)`,
  `scale = 1 + s`. Rejected when weighted variance `var_w(x) < 1.0`, the fitted scale
  is outside `[TimelineTransformer.MinScaleFactor, MaxScaleFactor]`, the fit is
  ill-conditioned (`|scale - 1| < 1e-9`), or after up-to-3 residual-trim iterations
  fewer than 3 inliers remain (decoy anchors are trimmed using the W2 consensus
  tolerance formula).
- **Known frame-rate ratio hints (never evidence override):** when the fitted scale is
  within `driftSnapTolerance` (default ±0.0008) of a rational ratio, the exact ratio
  replaces `scale` and `offset` is recomputed as the weighted median of
  `LocalMs - round(ReferenceAnchorMs * scale)`. The ratio name is recorded in
  diagnostics (`drift.snappedRatio`). `timeline.Edition.FrameRate` (and runtime
  differences) are diagnostics only.

| ratio name | exact value |
|---|---|
| `(24000/1001) / 24` | 23.976/24 |
| `24 / (24000/1001)` | 24/23.976 |
| `25 / (24000/1001)` | PAL 25/23.976 |
| `(24000/1001) / 25` | inverse PAL |
| `25 / 24` | 25/24 |
| `24 / 25` | 24/25 |
| `30 / (24000/1001)` | 30/23.976 |
| `(24000/1001) / 30` | inverse |
| `30 / (30000/1001)` | 30/29.97 |
| `(30000/1001) / 30` | inverse |
| `25 / (30000/1001)` | 25/29.97 |
| `(30000/1001) / 25` | inverse |

**Model-selection decision order and gates** (fair comparison on the same deterministic
every-5th-anchor holdout split used by W2):

1. Fit constant and linear models on the training 80 %; measure the holdout median
   residual on held-out anchors (standard median, average of middle values).
2. Linear wins only when: training inlier ratio ≥ `minInlierRatio`; linear holdout
   median residual ≤ 0.7 × constant holdout median residual **and** at least 40 ms
   smaller; anchors cover all three runtime thirds with ≥ `driftMinAnchorsPerThird`
   each; holdout coverage gate passes when ≥ 3 holdout anchors. Snapped models must
   pass the same gates against constant. `maxAutomaticScaleDelta` (default 0.06) is
   NOT an analysis-validity gate: it only limits automatic playback application, so
   PAL 25/23.976 and 25↔24 speed differences remain valid `LinearDrift` models.
3. Otherwise constant is selected — and if the W2 confidence gates fail, status falls
   back to `LowConfidence` / `InsufficientEvidence` with failed reasons recorded.
4. A linear win yields `SynchronizationState.LinearDrift` with `ScaleFactor`/`OffsetMs`
   from the linear fit and confidence recomputed from linear residuals/coverage;
   `enableDriftCorrection` gates playback application (see precedence), not analysis.

### Edition-change detection (`EditionChangeDetector`)

Run after constant/linear fitting on the ordered matched anchors with per-anchor
offsets `d_i = LocalMs - ReferenceAnchorMs`:

- **Piecewise-constant change points:** for every split with ≥
  `editionChangeMinAnchorsPerSegment` anchors on each side, fit each segment's weighted
  median offset and score the within-segment weighted median-absolute-residual sum plus
  a complexity penalty of `0.5 × editionChangeMinJumpMs` per extra segment. Accept the
  best split while improvement > penalty AND the two medians differ by ≥
  `editionChangeMinJumpMs` (abrupt jumps: deleted/extended scenes, alternate cuts,
  inserted content). Recurse greedily while more segments are accepted, bounded by
  `editionChangeMinSegments + 4` (max 10).
- **Classification order (documented in code):** linear drift first; a smooth drift's
  piecewise approximation cannot materially beat the linear holdout residual, so
  `LinearDrift` is preferred. A discontinuity is classified
  `SynchronizationState.PossibleDifferentEdition` only when a piecewise model fitted on
  the training split materially beats **both** constant and linear on the shared
  holdout split (median residual ≤ 0.7× and ≥ 40 ms better) and at least one segment's
  global-model median residual exceeds `maxMedianResidualMs`.
- **Result:** `RequiresReview = true`, never auto-applied (`PossibleDifferentEdition` is
  not in the apply status set); `ReviewReason =
  "abrupt timing change near HH:MM:SS (Δ x.y s) — possible different edition"` (plus a
  near-end note). Approximate location/delta are stored on the additive model fields
  `DiscontinuityReferenceMs`, `DiscontinuityLocalMs`, `DiscontinuityDeltaMs`,
  `DiscontinuitySegmentCount` (camelCase JSON) and in `DiagnosticsJson` as
  `editionChange: { referenceMs, localMs, deltaMs, segmentOffsetsMs,
  segmentAnchorCounts }` (numeric only, no text). The boundary is the midpoint between
  the last reference anchor of the left segment and the first of the right segment.
- **Near-end case:** splits whose second segment lies wholly after 88 % of the runtime
  are considered (still meeting the per-segment anchor minimum) and flagged with
  `NearEnd` + a note in `ReviewReason` ("timing change in the final 12% of the
  runtime").
- **Limitations:** piecewise enforcement is NOT implemented yet — the data model stores
  the detection for future piecewise sync; a single offset cannot sync different cuts.
  Subtitle-vs-audio precision remains ~±150 ms; cuts with fewer than
  `editionChangeMinAnchorsPerSegment` anchors on one side are not flagged.

### Scheduled task and queue (`SynchronizationAnalysisQueue`, `SynchronizationAnalysisTask`)

- **Queue file:** `DataPath/angelfin/synchronization/analysis-queue.json` (atomic
  write, tolerant load, `paused` flag). Entry fields: key fields (`mediaItemId`,
  `mediaSourceId`, `episodeKey`, `filterId`, `revisionId`), `state` (`Queued`,
  `Running`, `Done`, `Failed`, `Canceled`), `enqueuedAtUtc`, `startedAtUtc`,
  `finishedAtUtc`, `attempts`, `lastError`, `reason`. No media paths or subtitle text
  are stored.
- **Operations:** `Enqueue(key, reason, explicitReanalyze)` dedupes by key; Failed
  entries may be re-queued until 3 attempts, then only an explicit reanalyze re-queues
  them; Done entries re-enqueue only on explicit reanalyze; Canceled re-enqueues;
  `DequeueNext` claims atomically; `Complete`/`Fail`/`Requeue`; `CancelAll` cancels
  pending Queued only; `RequireResumeAfterRestart` turns crash-left Running entries
  back to Queued without incrementing attempts.
- **Task:** `AngelFin — Analyze Filter Timing` (key `angelfin-sync-analyze`, category
  `AngelFin`), interval trigger every 30 minutes (no startup enqueue; startup/resume
  only reclaims crash-left Running entries). No-op when `enabled == false` or paused.
  Drains with concurrency `backgroundAnalysisConcurrency` via `SemaphoreSlim`; each
  item calls `AnalyzeAsync(key, itemId, runtimeMs: null, ct)` (the service resolves the
  local subtitle via `ILocalSubtitleSource` and the local runtime from the library);
  cancellation re-queues the claimed entry and stops cleanly; coarse `0..100` progress
  is reported to Jellyfin and `PluginTaskProgressRegistry` via the adapter.
- **Stats:** `analysis-stats.json` with `lastRunAtUtc`, cumulative `analyzedTotal`,
  `aligned`, `constantOffset`, `linearDrift`, `needsReview`, `insufficientEvidence`,
  `failed`, `medianResidualMs`, `p95ResidualMs`, `averageProcessingMs`,
  `peakWorkingSetMb` (best effort, null when unavailable), and a `lastRun` per-run
  counter block.
- **Auto-analyze on download:** opt-in setting; after a successful Community fetch
  deploy the affected filter's local media candidates (bounded ≤ 50, resolver shared
  with the controller) are enqueued best-effort; never blocks or fails the fetch.
  Generation-runner draft deploy hook is not wired in W3 (follow-up).
- **On-demand backlog:** `POST /AngelFin/synchronization/queue/scan` enqueues up to
  `limit` (default 25, max 200) loaded filters × local candidates lacking a current
  result for the current algorithm/settings version and lacking a queue entry, then
  kicks the task. Nothing is auto-enqueued at install/upgrade.
- **Performance constraints:** no audio/video decoding; subtitles parsed once per item
  by the analyzer; cue lists released after each item; default concurrency 1; idle
  priority and serialization come from `ScheduledTaskAdapter`.

### Wave 3 settings UI

The admin `Filter synchronization` block lives inside the Timing settings section with
its own Save button posting JSON to `POST /AngelFin/synchronization/settings`
(fields listed in the Settings table; ids `afSyncCfg-<camelCaseKey>`). Defaults read as
report-only; the helper line states automatic corrections are analyzed but not applied
until report-only is disabled and high-confidence auto-apply is enabled. All values are
clamped server-side; the dashboard panel shows the edition warning and queue controls.

## Wave 4 — timing fingerprints and Community contract (spec Priority 4)

### Fingerprint document model

Optional additive blocks on the filter document (no raw text, audio samples, video
frames, paths, media ids or reversible media representation):

- movie / v1-v2 documents: `meta.synchronization`
- schema-v3 series documents: `episodes[i].synchronization` (per episode block)

Field names are the cross-repo contract and must not be renamed:

```jsonc
"synchronization": {
  "version": 1,
  "method": "subtitle-timing",
  "sourceRuntimeMs": 7200000,
  "sourceFrameRate": 23.976,           // optional/nullable
  "windows": [
    {
      "referenceTimeMs": 288000,
      "cueDeltasMs": [0, 10420, 21930, 30001],  // sorted, strictly ascending, ≤ 120000
      "cueDurationsMs": [1500, 1800, 1200, 900] // 100..30000, delta+duration ≤ 120000
    }
  ]
}
```

`FilterSynchronizationFingerprint` / `SynchronizationFingerprintWindow` are optional
on `FilterMeta` and `FilterEpisode` (omitted when null). Older plugin versions ignore
the block; documents without it load and enforce exactly as before. A v3 episode
fingerprint is projected onto the effective movie-shaped timeline
(`EffectiveTimeline.ForEpisode`) without mutating the series document.

`SynchronizationFingerprintValidator.Validate(fp, runtimeMs)` is pure and never
throws: `version == 1`, `method == "subtitle-timing"` (unknown version/method = treat
as absent, never guess), 4..32 windows sorted and distinct by `referenceTimeMs`,
4..32 cues per window, strictly ascending deltas 0..120000, duration 100..30000,
`delta + duration ≤ 120000`, `sourceRuntimeMs` within ±1% of the document edition
runtime when both known, serialized size ≤ 16 KB
(`EstimatedSizeBytes`, `FingerprintValidationResult(Ok, Reason)`). The loader needs
no changes: documents carrying the block are not quarantined and validate identically
(the directory cache fingerprint is unchanged).

### Fingerprint generation (`TimingFingerprintGenerator`)

Pure static `Generate(referenceCues, runtimeMs, sourceFrameRate, subtitleRuntimeRatio,
options)` returns null on any gate failure (document stays valid/unchanged). Gates:
non-empty cues, `runtimeMs > 0`, runtime ratio within 0.97..1.03 (stricter than the
0.85–1.15 usability band), ≥ 200 cues and ≥ 8 cues per runtime minute overall.
Window selection is deterministic (no RNG/dictionary order): 12 anchor positions
spread over 4%..92% of the runtime, each picking the nearest good window start within
±60 s with ≥ 6 cues in a 90 s span, non-overlapping with the previous chosen window,
text-diversity (≥ 60% distinct normalized cue texts and ≥ 50% distinct tokens —
avoids silence and repetitive dialogue), and no credit-band starts (last 6% of the
runtime excluded as a start position; the near-end window is placed up to 92%). Fewer
than 6 qualifying windows ⇒ null. Each window emits `referenceTimeMs` plus sorted
relative `cueDeltasMs` and matching `cueDurationsMs` (at most 16 evenly taken cues).
Generated output always passes the validator and JSON round-trips through
`FilterDocument` unchanged.

### Fingerprint matching (`FingerprintMatcher`)

Text-free matching of a fingerprint against local subtitle cues: per window, local
cues whose start lies in `[referenceTimeMs − searchRange, referenceTimeMs + searchRange
+ 90 s]` (`searchRange = min(maxAutomaticOffsetMs, 120 s)`; default 30 s). Pairwise
differences `localCueStart − (referenceTimeMs + delta)` are histogrammed in 100 ms
bins; the peak bin is refined with the median of aligned differences (±150 ms) and
accepted only when ≥ 50% of the window's cue deltas align within ±150 ms. Accepted
windows become weighted anchors (weight = aligned cue count; `MatchedAnchors` =
accepted windows, `TotalAnchors` = fingerprint windows) fed through the SAME
`OffsetEstimator` consensus/holdout path and W3 `DriftEstimator` /
`EditionChangeDetector` model-selection path as label anchors (no duplicated math).
The fingerprint gate uses `fingerprintMinMatchedAnchors` (default 6, clamp 1..32)
and the confidence anchor score normalizes against that gate; diagnostics carry
`"source":"fingerprint"`.

### Analyzer evidence order and playback

1. Valid fingerprint present (validator + runtime): try fingerprint first; if gates
   pass → `Method = SubtitleTimingFingerprint` (result still report-only by default;
   approved/explicit opt-in rules are identical to `SubtitleAnchors` — no special
   case).
2. Otherwise fall back to label anchors unchanged (`SubtitleAnchors`).
3. If both exist and fingerprint matching fails gates, label anchors still run.
4. Timing-only remains the last report-only fallback.
Cache key/invalidation are unchanged (fingerprint changes arrive with a new filter
revision → new key). `maxAutomaticScaleDelta` is an automatic-application limit only
(default 0.06, clamp 0..0.5), not an analysis-validity gate.

### Generation pipeline attachment and Community contract

- At assemble-draft the generator is called with the acquired reference cues,
  runtime, `sourceFrameRate` and `subtitleAnalysis.RuntimeRatio`; the fingerprint is
  attached to `meta.synchronization` (movie/v1-v2) or copied into
  `episodes[i].synchronization` by `SeriesDraftAssembler` only when
  `meta.analysis.subtitles.checksPassed` is true AND the 0.97–1.03 ratio gate passes.
  Failing gates omit it silently. `CommunityIngestMapper` passes the block through
  unchanged to the registry payload; locally deployed drafts carry it in the document
  JSON. No backfill at install.
- Community `src/lib/schema-v1.ts` adds optional `synchronization` to `metaSchema` and
  `episodeSchema` with strict bounds (`version: 1`, `method: "subtitle-timing"`,
  windows 4..32, cues 4..32, deltas 0..120000, durations 100..30000, equal lengths,
  strictly ascending deltas, `delta+duration ≤ 120000`, windows ascending/distinct,
  serialized size ≤ 16 KB, `sourceRuntimeMs` within ±1% of the effective edition
  runtime when known). Without the schema addition zod would silently strip the
  block. Revision documents are JSONB → no DB migration; no publish/review workflow
  changes. List/search/homepage queries select metadata/`WorkSummary`, never
  `Revision.document`, so fingerprint metadata stays out of list payloads and rides
  only with a specific revision document fetch/download.

## Wave 5 — optional audio, audio-landmark fingerprints and benchmark tooling (spec Priority 5)

Everything in Wave 5 is OPTIONAL, DISABLED BY DEFAULT
(`settings.EnableAudioAnalysis == false`), and ISOLATED from the core subtitle-anchor
implementation. No audio samples, frames, subtitle text or media paths are persisted
in fingerprints, results or benchmark reports (benchmark reports may carry only a
local-only path/file-identity hash).

### Audio provider (`Synchronization/Audio/`)

- **Pure PCM descriptors (`AudioEnvelope`)**: from a mono `short[]` window compute a
  100 Hz energy/dB envelope (20 ms frame window, 10 ms hop) and a normalised
  spectral-flux-style onset strength (positive dB difference of consecutive frames
  divided by 24 dB, clamped 0..1). No FFT dependency, deterministic, dB clamped
  [-80, 0], 3-decimal rounding.
- **Pure alignment (`AudioAlignment`)**:
  - zero-mean normalised cross-correlation over an explicit lag range with an
    overlap floor; lag L pairs `reference[i]` with `local[i + L]` so a positive
    offset means local audio is LATER (same convention as `TimelineTransformer`);
  - composite confidence = `max(0, peakCorrelation) × (0.5 + 0.5 × peakRatio)` where
    `peakRatio = clamp((peak − secondPeak) / peak, 0..1)` measured at least 300 ms
    away from the peak; below the configured threshold (`audioMinConfidence`,
    default 0.5) callers return no result — never a guess;
  - parabolic interpolation on the three scores around the peak for sub-frame
    refinement; `FineAlign` performs sample-level correlation on box-decimated
    (~2 kHz) raw PCM within ±20 ms of a coarse lag (mkv-offset's coarse/fine shape);
  - all methods never throw and return null on unusable input.
- **Sample provider contract (`IAudioSampleProvider`)**: `ReadMonoAsync(mediaPath,
  startMs, durationMs, fine, ct)` returns 8 kHz mono samples (48 kHz for `fine`),
    null on failure. Cheap window reads only: `-ss`, `-t`, `-ac 1`, `-ar 8000|48000`,
    `-vn`, `-f s16le pipe:1`; hard 10 s timeout per window; bounded output buffer
    (30 s of audio maximum per call, decoded bytes capped accordingly); process tree
    killed on cancellation/timeout; bounded stderr tail (2 KB) for diagnostics only.
- **Jellyfin adapter (`FfmpegAudioSampleProvider`)**: FFmpeg path resolution inspects
  Jellyfin 12.4's `IMediaEncoder.EncoderPath` first (injected provider from the
  plugin constructor), then the configurable `ffmpegPath` setting; if neither
  resolves it logs a warning once and returns null — never crashes. Runs
  `ProcessStartInfo` with `ArgumentList` (no shell). Captures no media output beyond
  the decoded samples.
- **Optional provider (`AudioSyncProvider`)**:
  - `TryAlignToReferenceAudio(mediaPath, referenceAudioFingerprint, settings, ct)`
    → `AudioAlignmentResult?`: aligns the local audio to a filter's
    `audio-landmarks` fingerprint over distributed short windows (up to
    `audioWindowCount`), per-window threshold, weighted-median consensus with
    ±`audioValidationToleranceMs` inliers, at least 2 accepted windows (when ≥ 2
    evaluated), confidence = weighted mean × inlier ratio, below threshold ⇒ null.
    Window search range is bounded by the 30 s per-call decode cap (search =
    min(`maxAutomaticOffsetMs`, (30000 − windowSpan)/2)).
  - `TryValidateSubtitleAlignment(mediaPath, localCues, runtimeMs, settings, ct)`
    → `SubtitleAudioValidationResult`: correlates the local subtitle cue activity
    envelope (100 ms occupancy bins) with the local audio energy envelope over
    distributed windows. High correlation within `audioValidationToleranceMs` of
    the subtitle-derived offset ⇒ `Consistent`; a clear audio peak elsewhere ⇒
    `Conflicting` with `AudioPeakOffsetMs`; no clear peak ⇒ `Unknown`. It may only
    validate local subtitle alignment — it never claims to establish the reference
    alignment independently. Validation windows are capped at 20 s so the ±search
    range fits inside the 30 s read cap (`search = min(maxAutomaticOffsetMs,
    (30000 − windowLen)/2)`, default ±5 s).
  - All entry points short-circuit when `EnableAudioAnalysis == false`; failures
    return null/`Unknown` and never throw except caller cancellation.

### Analyzer integration (`AudioEvidenceCombiner` + service analysis path)

The audio provider runs ONLY on the analysis path (explicit `POST
/AngelFin/synchronization/analyze|reanalyze`, the scheduled analysis task, and the
benchmark runner) — NEVER in playback (`ApplyForPlayback` never touches audio).

- **Audio fingerprint evidence**: when audio analysis is enabled and the filter
  timeline carries a validated `audio-landmarks` fingerprint, the service calls
  `TryAlignToReferenceAudio` and passes the numeric observation into the analyzer.
  A passing observation (confidence ≥ `audioMinConfidence`) is an INDEPENDENT
  evidence method:
  - if subtitle-anchor/fingerprint analysis also produced a passing result and
    `|audioOffset − subtitleOffset| ≤ audioValidationToleranceMs`: method becomes
    `AudioFingerprint`, diagnostics record
    `agreementAcrossIndependentMethods: true`, offset/status/confidence from the
    full consensus result are kept;
  - if they disagree beyond tolerance: the subtitle result is kept, confidence is
    halved, `RequiresReview = true`, and the review reason records the
    disagreement (never silently picks one);
  - if no subtitle evidence passed: an audio-only `AudioFingerprint` result is
    produced (`OffsetMs = audio offset`, status `AlreadyAligned`/`ConstantOffset`
    by `alreadyAlignedToleranceMs`, confidence = audio confidence,
    matched/total anchors = windows used/total, `source: "audio"` diagnostics;
    `RequiresReview` when confidence is below `minConfidence`).
- **Subtitle-audio validation**: runs only after subtitle analysis produced a
  result (`SubtitleAnchors`/`SubtitleTimingFingerprint`) and audio analysis is
  enabled. The verdict is attached to `DiagnosticsJson` as `audioValidation`:
  `Consistent` only adds diagnostics (`audioValidationSupportsApproval: true`) and
  never changes or raises confidence; `Conflicting` sets `RequiresReview = true`,
  halves confidence, records `audioPeakOffsetMs` and appends a review reason;
  `Unknown` only annotates.
- Playback gating is unchanged: audio results are report-only by default and apply
  only through the same status/confidence/offset/scale/review gates as subtitle
  results.

### Audio-landmark fingerprints (optional variant)

- Additive fingerprint shape: `method: "audio-landmarks"` with windows carrying
  `referenceTimeMs`, `onsetMs` (int[], relative to `referenceTimeMs`, 10 ms
  quantisation, 1..64 entries, strictly ascending, 0..30 000 ms) and optional
  `windowEnergyDb` (sbyte[] coarse envelope, ≤ 100 points). No audio samples.
- Plugin validator (`SynchronizationFingerprintValidator`): accepts either
  `"subtitle-timing"` or `"audio-landmarks"`; unknown version/method rejected;
  version 1, 4..32 windows sorted/distinct by `referenceTimeMs`, runtime ±1 % when
  known, serialized size ≤ 16 KB. The W4 `subtitle-timing` validation/tests are
  unchanged.
- Generator (`AudioFingerprintGenerator`): pure `Generate(windows, runtimeMs,
  frameRate?, options)` over already-decoded envelope windows (local maxima of
  onset strength above threshold, ≤ 64 strongest quantised to 10 ms; coarse energy
  evenly sampled to ≤ 100 sbytes), and `GenerateAsync(mediaPath, runtimeMs,
  provider, settings, ...)` which reads short 8 kHz windows only when
  `EnableAudioAnalysis` is true. Generation stays opt-in: no automatic pipeline
  attachment is wired yet (the generation pipeline has no media audio path wired
  cheaply; the API + tests are provided and documented as opt-in).
- Community zod schema (`src/lib/schema-v1.ts`): additive union variant for
  `method: "audio-landmarks"` with the same strict bounds (windows 4..32, onsets
  1..64, multiples of 10 ms, 0..30 000 ms, strictly ascending, energy ≤ 100 points
  and -128..127, runtime ±1 %, 16 KB raw cap). The existing `subtitle-timing`
  schema and tests are unchanged; documents without the block validate as before.

### Benchmark / diagnostic tooling (spec §19)

- `SyncBenchmarkRunner` (pure): aggregates synthetic or real analyzer outcomes
  without touching playback, manual records or live cached results. Counts: total,
  analyzed, already-aligned, constant-offset, linear-drift, needs-review,
  insufficient-evidence, failed, suspected-edition-mismatch. Metrics: median and
  p95 prediction error (only when ground truth offset/scale is supplied; error is
  evaluated at the runtime midpoint), average processing time, peak working-set
  delta (best effort), corrections applied, ground-truth evaluated count, and
  false-positive correction count/rate (corrections applied that are wrong vs
  ground truth beyond a 250 ms tolerance; null when no ground truth — never
  fabricated).
- `SyncBenchmarkCoordinator`: job files under
  `DataPath/angelfin/synchronization/benchmark/jobs/<id>.json` (key fields only, no
  media paths) and final report
  `benchmark-<utc-timestamp>.json` (bounded ≤ 512 KB, ≤ 200 rows, no media paths
  beyond optional local path/file-identity hash, note stating dry-run and that
  real-world numbers require local media). It never writes manual records and never
  invalidates/writes live cached analysis results.
- Queue integration: `POST /AngelFin/synchronization/benchmark` enumerates loaded
  filters × local media candidates (bounded `limit`, default 50 max 200, optional
  `filterIds`, optional `groundTruths`), creates a job, enqueues benchmark entries
  (`SynchronizationQueueEntry.benchmarkId`, distinct from normal entries), and
  kicks the scheduled analysis task. The task calls
  `IFilterSynchronizationService.AnalyzeBenchmarkAsync` (skips cache invalidation
  and `SaveResult`), reports each row to the coordinator, and finalizes the report
  when all rows complete. Benchmark entries do not touch `analysis-stats.json`.
  `GET /AngelFin/synchronization/benchmark/{id}` returns status/counts/report file
  name/summary; unknown ids 404, invalid ids 400.
- CLI: `scripts/sync-benchmark.py` (stdlib only) starts a benchmark with an
  administrator Jellyfin API key (`ANGELFIN_JELLYFIN_API_KEY` or
  `~/.config/angelfin/jellyfin-api-key`; header `Authorization: MediaBrowser
  Token="…"`; key never printed), polls until completion, and prints the summary
  (`--limit`, `--filter-id`, `--scope`, `--timeout`, `--interval`, `--json`). It is
  read-only against playback and never uploads anything.

#### How to run the benchmark

1. Ensure the plugin is loaded and the desired filters are present under
   `data/angelfin/filters/` with matching local media items (compatibility column).
2. Start the benchmark:

   ```bash
   export ANGELFIN_JELLYFIN_API_KEY=...   # or use --api-key-file (0600)
   python3 scripts/sync-benchmark.py --base-url http://<jellyfin>:8096 --limit 25
   ```

   or call the admin API directly:

   ```bash
   curl -s -X POST http://<jellyfin>:8096/AngelFin/synchronization/benchmark \
     -H 'Authorization: MediaBrowser Token="<key>"' \
     -H 'Content-Type: application/json' \
     -d '{"limit":25,"dryRun":true}'
   curl -s http://<jellyfin>:8096/AngelFin/synchronization/benchmark/<benchmarkId> \
     -H 'Authorization: MediaBrowser Token="<key>"'
   ```

3. Read `reportFile` under `.../angelfin/synchronization/benchmark/` or the `summary`
   block in the status response. Ground truth (optional) can be supplied as
   `groundTruths: [{ filterId, itemId, mediaSourceId?, episodeKey?, offsetMs, scale? }]`
   to obtain prediction error and false-positive metrics.
4. Real-world numbers only exist after running this against real local media —
   the tool reports what actually happened (null/`n/a` when a metric cannot be
   measured; nothing is fabricated).

### Performance notes

- Every FFmpeg call decodes only a short window (≤ 30 s of audio at 8 kHz mono,
  or 48 kHz for fine PCM), with a 10 s hard timeout and bounded buffers; windows
  are distributed across the runtime (max `audioWindowCount` = 16).
- No full-movie decoding, no GPU, no FFT, no external service. Envelope extraction
  is O(samples); cross-correlation is O(windowFrames × lags) over 100 Hz envelopes
  (≤ a few thousand frames per window), cached nowhere and discarded after each
  window.
- Benchmark concurrency inherits the scheduled task's
  `backgroundAnalysisConcurrency` (default 1) and writes only the final bounded
  report (≤ 512 KB) plus small per-job key files.

### Remaining limitations (honest assessment)

- **Subtitle-vs-audio precision is ~±150 ms.** Subtitle cue timing approximates
  speech and audio envelopes are coarse; the 150 ms minimum consensus tolerance and
  250 ms audio validation/agreement tolerance account for this. Audio offsets are
  quantised to 10 ms envelope frames with parabolic sub-frame refinement.
- **A cut in the last ~12 % of a runtime can go unnoticed** by a single global
  offset (Wave 3 flags explicit near-end discontinuities when enough anchors fall
  there; piecewise enforcement is still not implemented — only detection and
  review).
- **Timing-only matching remains report-only** (`timingOnlyMaxConfidence` default
  0.6, `RequiresReview = true`, requires enablement + explicit approval).
- **Piecewise synchronization is not enforced**; `PossibleDifferentEdition`
  withholds automatic application.
- **Audio is optional and disabled by default.** It requires an FFmpeg executable
  (server media encoder path or `ffmpegPath`) and matching local media with an
  audio track; without it, audio fingerprint/validation degrade to skipped/Unknown.
  Audio fingerprint alignment search is bounded by the 30 s per-call decode cap
  (default ~±8–10 s around the fingerprint window; validation ~±5 s).
- **Audio-landmark fingerprint generation is opt-in and not automatically attached
  in the generation pipeline yet** (API + tests provided; generation pipeline lacks
  a cheap media audio path); existing filters carry only subtitle-timing
  fingerprints unless an audio fingerprint is generated/attached explicitly.
- **No live-validated real-world benchmark numbers yet.** All Wave 5 verification
  is deterministic synthetic fixtures and unit/integration tests; real-media
  benchmark results require running `scripts/sync-benchmark.py` against local media.
- **No live Jellyfin deployment/restart was performed for Wave 5**; the FFmpeg
  adapter was verified with process-level fake scripts, not a live media file.
- Audio-to-audio fine PCM alignment API is implemented and tested but the provider
  uses coarse envelope + parabolic refinement (fingerprint carries no raw PCM to
  refine against).

## Wave 1 scope vs remaining phases

- **W1:** data model, persistence/caching-invalidation rules, immutable
  timeline transformer, playback integration, manual timing correction API + dashboard
  controls, tests, docs.
- **W2 (done):** subtitle-anchor analysis (`TextNormalizer`, `AnchorExtractor`,
  `SubtitleAnchorMatcher`, `OffsetEstimator`, `ConfidenceModel`, `SynchronizationAnalyzer`),
  local subtitle source adapter, robust constant-offset estimation, confidence
  scoring, cache persistence/invalidation, report-only diagnostics, analyze/approve/
  reanalyze endpoints, wired dashboard buttons, adversarial synthetic fixtures.
- **W3 (done):** linear drift estimation + model selection, known-ratio snapping
  hints, edition-change detection (review-only, discontinuity fields), scheduled
  analysis task `AngelFin — Analyze Filter Timing` with persistent resumable
  cancellable queue + stats, auto-analyze-on-download hook, bounded queue scan action,
  pause/resume/cancel endpoints, Wave-3 settings + admin settings UI block.
- **W4 (done):** versioned timing fingerprints (`meta.synchronization` /
  `episodes[i].synchronization`), strict validator, deterministic generator with
  alignment-quality gates and distributed diverse window selection, text-free
  `FingerprintMatcher` creating the analyzer's first evidence source on the shared
  estimator/drift/edition path, assemble-draft attachment + `SeriesDraftAssembler`
  per-episode carry-through + `CommunityIngestMapper` passthrough, Community zod
  schema acceptance (optional, strict bounds, no migration) and tests/docs.
- **W5 (done):** optional isolated audio provider (`Synchronization/Audio/`: pure
  100 Hz envelope + onset strength, normalised cross-correlation with peak-ratio
  confidence and parabolic refinement, fine PCM correlation, windowed PCM provider
  contract, FFmpeg adapter with timeout/bounded buffers/kill-on-cancel, optional
  `AudioSyncProvider` alignment + subtitle-audio validation, disabled by default,
  never in playback), audio-landmark fingerprint variant (`method:
  "audio-landmarks"` onsets + coarse energy, validator/generator, Community zod
  additive variant with tests), analyzer evidence integration
  (`AudioFingerprint` agreement/disagreement, validation Consistent/Conflicting/
  Unknown rules), benchmark/diagnostic runner + persisted jobs/bounded reports +
  queue/task benchmark mode + admin endpoints + stdlib `scripts/sync-benchmark.py`,
  and final docs/backward-compatibility/limitations assessment.

## Security

Every `/AngelFin/*` route requires the Jellyfin administrator policy. The dashboard
fetches the panel through `afAngelFinFetch` (Authorization header from
`window.ApiClient` at request time; no tokens in markup/URLs/storage). Media
candidate paths are returned only to the administrator's browser and never uploaded.
