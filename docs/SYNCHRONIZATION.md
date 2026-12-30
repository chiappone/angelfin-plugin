# AngelFin Filter Synchronization (Wave 1 — manual timing correction)

> Scope: Wave 1 (spec Priority 1) of automatic filter synchronization. Later waves
> (W2–W5) add subtitle-anchor analysis, linear drift estimation, edition-change
> detection, the scheduled analysis task, timing fingerprints and optional audio
> analysis on top of the interfaces landed here.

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

## Wave 1 scope vs remaining phases

- **W1 (this wave):** data model, persistence/caching-invalidation rules, immutable
  timeline transformer, playback integration, manual timing correction API + dashboard
  controls, tests, docs.
- **W2:** subtitle-anchor analysis, robust constant-offset estimation, confidence
  scoring, cache persistence, report-only diagnostics endpoint (wires `Analyze timing`).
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
