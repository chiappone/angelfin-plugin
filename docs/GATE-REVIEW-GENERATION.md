# Generation Gate Review — PLG-109 (issue #45)

**Date:** 2026-12-11 · **Reviewer:** AngelFin plugin agent (Agent G)
**Artifact under review:** AngelFin.Plugin generation port on local `main` (baseline: PLG-100 pipeline, PLG-106 runner, PLG-107 subtitles, PLG-108 config — all landed)
**Evidence base:** `tests/AngelFin.Plugin.Tests/Generation/GateMatrix/` (11 automated tests), spec `docs/ARCHITECTURE-v2.md` §6/§7/§10 Phase 3

## Gate criterion (spec §10, Phase 3, issue #45 matrix)

> "Playback works during active generation beyond agreed thresholds; wordlist-only
> path works without an LLM; restart mid-job resumes from persisted stage state;
> cancel mid-job imports no partial draft; drafts validated against the shared
> schema with 15% warn / 30% hard-cap gates at draft time; record measured
> thresholds + go/no-go doc."

## Matrix status

| # | Matrix row (issue #45) | Status | Automated evidence |
|---|---|---|---|
| 1 | Playback works during active generation (§10) | **SPLIT — code half automated, live half pending** | `SerializationTests` (2 tests): serialization-gate exclusivity under two overlapping runner executions; idle-priority (`BelowNormal`) execution via `ScheduledTaskAdapter` |
| 2 | Wordlist-only path produces a valid draft with **no LLM endpoint** (§6.1) | **PASS (automated)** | `NoLlmPathTests` (2 tests) |
| 3 | Jellyfin restart mid-job resumes from persisted stage state, completes correctly | **PASS (code level, automated)** — live-host restart pending | `RestartResumeTests` (1 test) |
| 4 | Cancel mid-job → no partial draft imported; next run clean/resumes | **PASS (automated)** | `CancelIdempotencyTests` (2 tests) |
| 5 | Drafts validated against shared schema; 15% warn / 30% hard cap at draft time (§6.3) | **PASS (automated)** | `DraftValidationTests` (4 tests) |
| 6 | Measured thresholds + go/no-go doc | **This document** | — |

**Automated total: 11 tests, all green** (`dotnet test`: 657/657 passed, zero warnings, `TreatWarningsAsErrors` ON).

## What the automated rows prove (all against the REAL pipeline/runner/queue)

All rows drive the real `GenerationPipeline` (7 stages) through the real
`GenerationRunnerTask` + `GenerationJobQueue` over a temp data dir with the
persisted `jobs.json` — fake seams are limited to `ISubtitleAcquisitionService`
(small SRT fixture), `IGenerationItemProvisioner`, and the clock (existing
fake-clock pattern).

### Row 2 — no-LLM path (`NoLlmPathTests`)

- Full 7-stage run with **no LLM endpoint configured** (consent on, generation
  enabled, endpoint empty): job `Completed`, all 7 stages `Completed`,
  `DraftPath` recorded and the file exists.
- `llm-classify` stage succeeds with detail
  `…no LLM endpoint configured — wordlist-only draft (§6.1)…`.
- `vision-confirm` / `vision-sweep` skip cleanly
  (`skipped (no LLM endpoint configured)`).
- The draft JSON deserializes into `Filters.FilterDocument`: `schemaVersion 1`,
  runtime 1 200 000 ms, 2 wordlist entries (category `language`, action `mute`,
  severity 2, ±120 ms cue padding), coverage `language: complete`,
  `violence: partial`, counts mute=2/skip=0.
- Subtitle acquisition ran exactly once.

### Row 3 — restart-resume (`RestartResumeTests`)

- Stage 2 of 7 cancelled mid-flight (`OperationCanceledException` from the
  stage): job re-queued `Queued` with stage 1 (`acquire-subtitles`) persisted
  `Completed`, `DraftPath` null.
- Simulated restart — brand-new queue/runner/pipeline instances over the same
  data dir: job resumes from the **first incomplete stage** (stage 2), never
  re-runs acquisition (call count stays 1), runs stages 2–7 only, completes
  with `DraftPath` on disk and all 7 stages `Completed`, preserving the
  persisted stage-1 detail verbatim.

### Row 4 — cancel idempotency (`CancelIdempotencyTests`)

- Cancel from inside a stage with **no stages complete**: job stays `Queued`
  (resumable, not lost), `DraftPath` stays null, no stage state recorded; the
  next run executes all 7 stages and completes with a draft.
- Cancel from inside `vision-confirm` after stages 1–3 completed: job `Queued`,
  `DraftPath` null, exactly stages 1–3 persisted `Completed` — verified from a
  **fresh queue instance over the same `jobs.json`** (persistence, not
  memory); resume runs only stages 4–7 and completes.

### Row 5 — draft validation + coverage gates (`DraftValidationTests`)

Measured thresholds at draft time (spec §3.2/§6.3/§7):

| Scenario | Setup | Measured result | Threshold verdict |
|---|---|---|---|
| >600 s interval split | one 700 000 ms skip, 5 400 000 ms runtime | assemble-draft splits into [0–600 000] + [600 000–700 000]; FilterLoader reports **zero content errors** and a directory load shows **loaded, not quarantined** | ✅ normalization before load |
| >30% hard cap | 400 000 ms skip vs 1 200 000 ms runtime (33.3%) | assemble-draft **fails** with detail `…exceeds the 30% hard cap…`; no draft file written; job `Failed`, `DraftPath` null | ✅ hard cap enforced at draft time |
| 15–30% warning band | 300 000 ms skip vs 1 200 000 ms runtime (25%) | assemble-draft **succeeds**, detail carries `warning threshold` + `skip coverage 25`; draft content-valid for the loader | ✅ warning, no rejection |
| <15% clean | 100 000 ms skip vs 1 200 000 ms runtime (8.3%) | assemble-draft succeeds, detail has `skip coverage 8` and **no** `warning threshold` | ✅ silent below threshold |

Schema-validation finding: the loader's only rejection of the assembled draft
as-written is `filterId is required` — correct per spec §4/§6.1 step 4, where
document identity (`filterId`/`revisionId`) is assigned at promotion
(Community submission / import), not at assembly. The tests validate all
content rules (schema version, timeline bounds, 600 s cap, coverage caps,
sort, categories, severity) as passing, then stamp identity the way promotion
would and prove the promoted draft loads with zero quarantine.

### Row 1 — code-level half (`SerializationTests`)

- **Serialization:** two overlapping `GenerationRunnerTask` executions (two
  independent persisted queues, one job each) run through
  `ScheduledTaskAdapter`s sharing one `PluginTaskSerializationGate`: maximum
  1 concurrent stage execution observed (with a deliberate 25 ms in-stage
  delay that would deterministically expose interleaving), all 4 stage
  executions ran, both jobs `Completed` with drafts. This extends (does not
  duplicate) the PLG-044 gate tests and PLG-106 runner tests by proving the
  contract end-to-end for the generation runner specifically.
- **Idle priority:** the adapter runs the task body at
  `ThreadPriority.BelowNormal` for the duration of execution (spec §6.1),
  restored afterwards.

## LIVE VALIDATION PENDING (not faked — these need the real host)

1. **Playback smoothness during a real generation job (row 1, live half).**
   Measured client-side degradation thresholds (stall/latency deltas on
   Moonfin/Fire TV while a real job acquires subtitles, classifies and writes
   artifacts) require a live Jellyfin host + client session. The code-level
   preconditions are proven (serialized execution + BelowNormal priority),
   but no playback-during-generation threshold measurement exists yet.
2. **Restart-resume on the real host (row 3, live half).** The checkpoint/
   resume contract is proven with real runner/queue/pipeline over a persisted
   `jobs.json`, but an actual Jellyfin service restart (process kill mid-job,
   startup trigger drain) has not been exercised on the NUC.
3. **Real subtitle acquisition + trickplay sheets.** The matrix uses a fixture
   SRT; embedded-provider extraction and subtitlecat fallback on real media
   are covered by PLG-107 tests but not re-verified end-to-end here.

## Residual risks & findings for the lead

1. **Stranded-job gap (found by the matrix, code-level): FIXED 2026-12-11.**
   `GenerationJobQueue.RequeueRunningJobs()` re-queues persisted `Running` jobs
   (checkpoint preserved) at the start of every runner tick — the task is
   serialized (concurrency 1), so a persisted `Running` job provably has no
   active runner at tick start. Commit 87a9b18; regression coverage in
   `StrandedRunningJobRecoveryTests` (recovery over a fresh queue/runner,
   between-stage cancellation resumability, dedupe while stranded) plus a
   queue-level `RequeueRunningJobs` unit test.
2. **Draft identity at promotion:** assembled drafts intentionally carry no
   `filterId`/`revisionId`; whatever imports/promotes drafts into the live
   filter directory (Phase 3) must stamp identity before writing there, or
   `FilterLoader` will quarantine the file.
3. **Single fixture content.** Language coverage via the wordlist is exact
   (complete cue pass); LLM/vision entry quality is untested here by design
   (no-network matrix).

## GATE DECISION: **CONDITIONAL GO for Phase 3**

Every automation-expressible matrix row **passes** (11/11 tests) against the
real pipeline, runner and queue, with the 15%/30% and 600 s thresholds
measured at draft time. Phase 3 work may proceed. The gate should only be
declared **closed** once the live items above are measured on the real host:

- [ ] Playback-during-generation threshold measurement (row 1 live half)
- [ ] Real-host restart-resume exercise (row 3 live half)
- [x] Fix the stranded-`Running`-job gap (or explicitly accept + document it) — commit 87a9b18

**Live part 1 (2026-12-11, plugin 0.4.18.0 on system76-pc):** real no-LLM run on
Crimes and Misdemeanors (1989) completed all 7 stages — embedded SRT acquisition
(2008 cues), wordlist 13 mute entries, schema-v1 draft deserialized as
`Filters.FilterDocument`. Three Jellyfin 12 load defects found live and fixed in
commit 84828e5 (registrations moved out of `AngelFinPlugin` into
`AngelFinServiceRegistrator`, concrete `IScheduledTask` shells
`LibraryInventoryJellyfinTask`/`GenerationRunnerJellyfinTask`, MediaBrowser auth
header in the embedded subtitle provider; generation config store wired; 15s
embedded extraction timeout). Trickplay sheets verified on disk but not read
in-pipeline (wordlist-only run) — in-pipeline reading still unit-test-only until
an LLM endpoint is configured.

Completed work referenced: #34 (pipeline port), #42 (runner), #43 (subtitle
acquisition), #44 (config), #41 (analysis modules), this matrix (#45).
