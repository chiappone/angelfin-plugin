# AngelFin Filter Synchronization — Backward-Compatibility Assessment

Scope: Waves 1–7 of filter synchronization (plugin `angelfin-plugin` and the
Community registry `angelfin-community`). This document records what stays
compatible, what degrades when the feature is disabled, and how rollback behaves.
All statements are backed by the deterministic test suite; no live-service
migration is required.

## Wave 7 automatic mode — compatibility

- **Existing installations flip to automatic on first load:** a `settings.json`
  without a `mode` property (all pre-W7 files, including the live host file) is
  migrated by `SynchronizationSettingsStore.Load` to `mode = "automatic"` and its
  preset (`Enabled=true`, `ReportOnly=false`, `AutoApplyHighConfidence=true`,
  `AutoAnalyzeOnDownload=true`, `AutoAnalyzeOnMatch=true`,
  `AutoAcceptBinding=true`, `EnableDriftCorrection=true`). Files that already set
  `mode` explicitly are not overridden.
- **Versions unchanged:** `settingsVersion` and `algorithmVersion` stay `1`, so
  existing cached results and manual records remain valid; no recalculation is
  forced on upgrade.
- **Additive fields:** `mode`, `autoAnalyzeOnMatch`, `autoAcceptBinding` are
  camelCase JSON keys in the separate synchronization settings store; old readers
  ignore unknown keys and missing keys default per the automatic preset.
- **`RequiresReview` is now advisory** for automatic application: results that
  previously stayed report-only because of the flag (e.g. lower-confidence term
  anchors above `minConfidence`) now apply when status and numeric gates pass.
  `minConfidence` default drops from 0.80 to 0.75, so a 0.7778 term-anchor result
  is auto-applicable under default settings.
- **Auto-binding:** bindings are written only when the item tmdb id is known and
  matches the filter work tmdb id and the runtime gap exceeds 60 s; existing valid
  bindings are idempotent no-ops and bindings for a different filter are never
  overwritten. `EditionDetails.TmdbId` is always populated so revalidation passes.
- **Rollback:** restoring the pre-W7 DLL is a file swap; the extra JSON keys are
  ignored, manual records/results remain readable, and the old build reverts to
  report-only automatic application (still honoring `reportOnly` /
  `autoApplyHighConfidence` from the migrated settings file).

## Plugin — documents and playback

- **Documents without synchronization blocks** (`meta.synchronization` /
  `episodes[i].synchronization` absent): the loader, timeline projection, edition
  matching, plan compiler and engines behave byte-identically to pre-W1. The block
  is optional and ignored when unknown; the filter loader's cache fingerprint is
  unchanged.
- **Documents carrying a W4 `subtitle-timing` fingerprint**: unchanged shape and
  validation; older plugin builds that predate W4 ignore the block.
- **Documents carrying a W5 `audio-landmarks` fingerprint**: additive optional
  variant (`version: 1`, `method: "audio-landmarks"`, `windows[].referenceTimeMs`,
  `windows[].onsetMs`, optional `windows[].windowEnergyDb`). Validator accepts
  either method; unknown version/method is treated as absent (never guessed).
  Older plugin builds ignore the block; documents without it are unaffected.
  `subtitle-timing` validation and tests are untouched.
- **Playback**: `ApplyForPlayback` resolution precedence is unchanged (enabled gate →
  manual override → cached automatic result → identity). Wave 5 adds no playback
  code path; audio never runs during playback (`ApplyForPlayback` never touches
  `IAudioSampleProvider`, verified by test). Manual records always win over
  automatic results; stale runtime (> 1500 ms) still holds records back for
  re-confirmation.
- **Feature disabled**: `SynchronizationSettings.Enabled` defaults true (Wave 7
  `automatic` mode; `ReportOnly` default false as part of that preset); setting the
  mode to `off` disables everything, and an explicit `reportOnly=true` still keeps
  corrections report-only. Wave 5 audio is disabled by default
  (`EnableAudioAnalysis = false`) and every audio entry point short-circuits without
  calling FFmpeg or a provider. An installation that never enables audio behaves
  exactly as pre-W5 for analysis, queue, playback and dashboard.
- **Settings additions**: new W5 fields (`ffmpegPath`, `audioMinConfidence`,
  `audioWindowCount`, `audioWindowSeconds`, `audioValidationToleranceMs`) are
  additive camelCase JSON keys in the separate synchronization settings store
  (`settings.json`), never `PluginConfiguration`. Legacy settings files lacking
  them deserialize with defaults (clamped). No database/config migration is
  required.
- **Stores**: result/manual files and the analysis queue remain per-key JSON under
  `DataPath/angelfin/synchronization/`; all writes are atomic temp+replace and all
  loads tolerant (corrupt/unreadable = absent + warning). `SynchronizationQueueEntry`
  gains optional `benchmarkId` (omitted when null) — legacy queue files load
  unchanged; benchmark entries are matched separately from normal entries and
  never collide with them. Benchmark data lives in its own
  `benchmark/` subdirectory (`jobs/<id>.json` + `benchmark-<utc>.json`); it never
  writes `results/` or `manual/`.
- **Result JSON**: `SynchronizationResult` gains no required fields in W5; audio
  evidence is recorded in the existing nullable `diagnosticsJson` (bounded ≤ 4 KB,
  numeric/strings only, no cue text, audio samples, frames or media paths). Old
  readers ignore unknown diagnostics keys.
- **Cache invalidation**: cache identity remains `(mediaItemId, mediaSourceId,
  episodeKey, filterId, revisionId)` and staleness stays `algorithmVersion` /
  `settingsVersion` mismatch or local runtime drift > 1500 ms. Wave 5 did not
  change the algorithm version or default gates, so existing cached results stay
  valid; enabling audio may add evidence on the next explicit/scheduled analysis
  under the same key (results are overwritten atomically as before). Benchmark
  mode calls the analyzer with a `persistResult` flag that skips invalidation and
  `SaveResult`, leaving live cached results and manual records untouched
  (verified by test).
- **Analysis statistics**: `analysis-stats.json` schema unchanged; benchmark
  entries are excluded from cumulative/live run stats (a benchmark-only task run
  writes nothing to `analysis-stats.json`).
- **Scheduled task**: existing `AngelFin — Analyze Filter Timing` metadata,
  triggers, queue semantics (dedupe, 3-attempt cap, crash resume, pause/cancel)
  and progress reporting are unchanged; `benchmarkId` handling is additive and
  only active for benchmark entries.
- **API**: all existing `/AngelFin/synchronization/*` routes keep their contracts;
  W5 adds `POST /AngelFin/synchronization/benchmark` and
  `GET /AngelFin/synchronization/benchmark/{id}` and new optional settings patch
  fields. Every route remains administrator-only through the existing policy
  convention. Handlers stay null-safe and never throw into request handling.
- **UI**: the Filters table keeps its six columns and existing Timing panel;
  Wave 5 only adds the new settings inputs to the existing Timing-section
  `Filter synchronization` block (same own Save button; no new nav section, no
  nested `<form>`). Nav order and column guards are unchanged.
- **Rollback**: removing the W5 build and restoring the previous plugin DLL is a
  file swap. Because synchronization data and enqueued entries are additive and
  tolerant, the old build ignores `benchmarkId` entries (unknown JSON properties
  are ignored; such entries would be treated as ordinary queue entries if the task
  processes them, so drain/cancel the queue before rolling back). Results carry
  only previously existing fields, and `benchmark/` files are simply unused.
  Documents with `audio-landmarks` fingerprints remain valid for pre-W5 builds
  (unknown block ignored, subtitle fingerprint path simply absent).

## Community registry — schema contract

- `src/lib/schema-v1.ts` keeps the W4 `subtitle-timing` `synchronizationSchema`
  semantics and bounds unchanged, and adds an additive union variant for
  `method: "audio-landmarks"` with strict bounds (windows 4..32 sorted/distinct,
  onsets 1..64 quantised to 10 ms in 0..30 000 ms strictly ascending, optional
  `windowEnergyDb` ≤ 100 points within -128..127, runtime ±1 %, 16 KB raw block
  cap). Documents without the block validate exactly as before; documents with a
  W4 fingerprint validate exactly as before.
- The block remains optional on `meta` (v1/v2 movie documents) and each
  `episodes[i]` block (v3 series documents). Zod `z.object` strips unknown keys,
  so the schema additions are what allow the block to round-trip on ingest; no
  publish/review workflow, DB model or endpoint changes were made. Revision
  documents are a JSONB column — **no database migration** is required and none
  was run.
- List/search/homepage surfaces continue to select `WorkSummary`/metadata rather
  than `Revision.document`, so neither fingerprint variant appears in list
  payloads; it rides only with a specific revision document fetch/download.
- Older Community deployments that do not yet accept the `audio-landmarks`
  variant reject only documents carrying that new block (validation failure), and
  never affect documents without it; deploying the schema change is a code-only
  release with no data migration.

## Compatibility test coverage

- Plugin: loader round-trip of optional blocks; `subtitle-timing` validator tests
  unchanged; audio-landmarks validator accept/reject tests; JSON round-trip
  without cue arrays; playback integration tests (audio never called from
  playback); benchmark runner/coordinator tests proving live results/manual
  records/stats are untouched; settings defaults/clamp/legacy-tolerant store tests.
- Community: existing `tests/synchronization-fingerprint.test.ts` unchanged and
  passing; new `tests/synchronization-audio-fingerprint.test.ts` covers both the
  audio variant and backward-compatible absence of the block.
