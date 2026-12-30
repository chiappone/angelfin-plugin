# AngelFin Filter Synchronization (Waves 1–2 — manual timing + subtitle-anchor analysis)

> Scope: Wave 1 (spec Priority 1) manual timing correction plus Wave 2 (spec Priority 2)
> subtitle-anchor synchronization analysis. Later waves (W3–W5) add linear drift
> estimation, edition-change detection, the scheduled analysis task, timing fingerprints
> and optional audio analysis on top of these interfaces.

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

Jellyfin-touching adapters live outside the Synchronization namespace:

- `src/AngelFin.Plugin/Execution/PlaybackEnforcementCoordinator.cs` — the only
  playback hook: builds a `SynchronizationContext` per session, calls
  `ApplyForPlayback` once before `CompilePlan`, logs the decision, and passes the
  transformed document to the plan compiler. Every other use of the timeline
  (bindings, title, audio) keeps the pre-sync timeline.
- `src/AngelFin.Plugin/Api/AngelFinSynchronizationController.cs` — the API surface
  (panel fragment, status, media candidates, manual set/reset, disable toggle,
  preview, settings).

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
  `settingsVersion`, `reviewReason`, `diagnosticsJson`; and the manual-record
  fields). `status`/`method` serialize as the enum **name** strings.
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
     `MaxAutomaticOffsetMs`, |scale − 1| ≤ `MaxAutomaticScaleDelta`, scaled result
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
| `maxAutomaticScaleDelta` | 0.01 | reject automatic \|scaleFactor−1\| beyond this |
| `minConfidence` | 0.80 | minimum automatic confidence to apply |
| `backgroundAnalysisConcurrency` | 1 | scheduled analysis worker concurrency (W3) |
| `manualOffsetLimitMs` | 300000 | sanity bound for manual numeric entry |
| `excessiveClippingEntryRatio` | 0.10 | fraction of clipped/dropped entries that flags review |
| `algorithmVersion` | 1 | written into results |
| `settingsVersion` | 1 | bump invalidates cached results |

`Clamp()` sanitizes: offsets ≥ 0, scale delta 0..0.5, confidence 0..1, concurrency
1..4, manual limit 0..3,600,000, clipping ratio 0..1, versions ≥ 1.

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
  expandable `Diagnostic details` block.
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
UtcNow). Pipeline: cancellation check → no cues ⇒ `InsufficientEvidence` →
`AnchorExtractor` → `SubtitleAnchorMatcher` (0 matches and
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

- Linear drift (23.976 ↔ 24 fps, PAL speedup) is NOT modeled yet: a pure linear drift
  is intentionally NOT reported as a high-confidence ConstantOffset (gates fail ⇒
  LowConfidence/InsufficientEvidence) and is never auto-applied. Drift/edition-change
  detection is W3.
- A single constant offset cannot sync different cuts: edition differences and
  discontinuities are reported as not modeled in W2.
- Subtitle-vs-audio alignment precision is ~±150 ms (mkv-offset's documented limit);
  the 150 ms minimum consensus tolerance accounts for it.
- A cut in the last ~12 % of a film can go unnoticed with a single offset (mkv-offset
  limitation); anchors are held out for validation but no discontinuity detection runs.
- Analysis is synchronous per request in W2 (bounded by a 120 s endpoint timeout);
  the scheduled task arrives in W3.
- Timing-only matches are capped at 0.6 confidence and report-only until approved.

## Wave 1 scope vs remaining phases

- **W1:** data model, persistence/caching-invalidation rules, immutable
  timeline transformer, playback integration, manual timing correction API + dashboard
  controls, tests, docs.
- **W2 (done):** subtitle-anchor analysis (`TextNormalizer`, `AnchorExtractor`,
  `SubtitleAnchorMatcher`, `OffsetEstimator`, `ConfidenceModel`, `SynchronizationAnalyzer`),
  local subtitle source adapter, robust constant-offset estimation, confidence
  scoring, cache persistence/invalidation, report-only diagnostics, analyze/approve/
  reanalyze endpoints, wired dashboard buttons, adversarial synthetic fixtures.
- **W3:** linear drift estimation/model selection, edition-change detection, scheduled
  analysis task, automation settings UI, `EnableDriftCorrection` behavior.
- **W4:** timing fingerprints in filter documents + generation pipeline + Community
  contract.
- **W5:** optional audio provider, audio-based subtitle validation, benchmark tooling,
  validation report.

## Security

Every `/AngelFin/*` route requires the Jellyfin administrator policy. The dashboard
fetches the panel through `afAngelFinFetch` (Authorization header from
`window.ApiClient` at request time; no tokens in markup/URLs/storage). Media
candidate paths are returned only to the administrator's browser and never uploaded.
