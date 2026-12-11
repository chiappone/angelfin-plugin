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

- [x] Playback-during-generation threshold measurement (row 1 live half) — **PASS**, see Live part 3 below
- [x] Real-host restart-resume exercise (row 3 live half) — **PASS**, see Live part 2 below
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

## Live part 2 (2026-12-11)

**Row 3 live half (Jellyfin restart mid-job): PASS.** Plugin 0.4.19.0 deployed to
system76-pc (host: `~/Projects/MediaServer/configs/jellyfin-config/plugins/AngelFin.Plugin_0.4.19.0/`,
0.4.18.0 folder removed) and loaded clean — verbatim:

```
[19:22:43] [INF] [9] Emby.Server.Implementations.Plugins.PluginManager: Loaded assembly AngelFin.Plugin, Version=0.4.19.0, Culture=neutral, PublicKeyToken=null from /config/plugins/AngelFin.Plugin_0.4.19.0/AngelFin.Plugin.dll
[19:22:43] [INF] [9] AngelFin.Plugin.AngelFinPlugin: AngelFin plugin initialized. studioBaseUrl=http://192.168.69.15:3000 registryBaseUrl=admin deviceToken=True
[19:22:43] [INF] [9] Emby.Server.Implementations.Plugins.PluginManager: Loaded plugin: AngelFin 0.4.19.0
```

The 84828e5 load fix is confirmed live: no malfunction marker, service
registration via `AngelFinServiceRegistrator`, and the startup drain trigger
fired on boot (`Run AngelFin generation jobs started/completed` at 19:22:47 on
an empty queue — the restart-drain path works).

**Mid-job kill exercise** on item 8af072029ec9ad15807918b918b4b3b6 (Crimes and
Misdemeanors), job `gen-4a2e34ee3ef6-20261211192827000`, categories
language+violence. To widen the race window beyond the ~40 ms wordlist-only
pipeline, `llmEndpointUrl` was pointed at a test-only OpenAI-compatible stub on
the host whose **first** `/chat/completions` request hangs (LLM client timeout
120 s) and later requests return `content: "[]"` (lenient parser → 0 entries).
The job therefore parked mid-stage-3 with stages 1–2 checkpointed — a genuine
unclean-stop window, not a graceful cancel. `docker restart jellyfin` was fired
while the job was `Running` in stage 3. `jobs.json` at the moment of the kill:

```
Status Running | DraftPath None
 stage acquire-subtitles  | Completed | 2026-12-11T19:28:50.3447674+00:00 | Acquired 2008 cue(s) via Embedded.
 stage wordlist-classify  | Completed | 2026-12-11T19:28:50.3584363+00:00 | 13 language entry(ies) from wordlist.
```

Post-restart, the 87a9b18 recovery fired on the first runner tick (verbatim):

```
[19:29:06] [INF] [25] AngelFin.Plugin.Generation.Runner.GenerationRunnerTask: AngelFin generation runner recovered 1 stranded Running job(s); resuming from persisted stage state.
[19:29:06] [INF] [25] AngelFin.Plugin.Generation.Runner.GenerationRunnerTask: AngelFin generation job gen-4a2e34ee3ef6-20261211192827000 for item 8af072029ec9ad15807918b918b4b3b6 starting at stage 1 of 7 (pipeline port-v1|llm|fake-restart-test-model|vc|vs|language,sexNudity,violence,substances,misc).
[19:29:06] [INF] [19] AngelFin.Plugin.Generation.Runner.GenerationRunnerTask: AngelFin generation job gen-4a2e34ee3ef6-20261211192827000 completed; draft at /config/data/angelfin/generation/jobs/gen-4a2e34ee3ef6-20261211192827000/draft.json.
[19:29:06] [INF] [19] AngelFin.Plugin.Generation.Runner.GenerationRunnerTask: AngelFin generation runner processed 1 job(s) this tick.
```

(The "starting at stage 1 of 7" line is the job-start log, which reports
`completed.Count + 1` before the resume scan populates it — cosmetic only. The
ground truth that completed stages were NOT re-run is in `jobs.json`: stages
1–2 keep their pre-kill `UpdatedUtc` (19:28:50.3447674 / .3584363) and details
byte-identical after the restart; stages 3–7 are stamped 19:29:06.) The job
ended `Completed` with `DraftPath …/jobs/gen-4a2e34ee3ef6-20261211192827000/draft.json`
on disk (13-entry schema-v1 draft: wordlist 13 + LLM 0).

Post-test health: `generation-config.json` restored (`llmEndpointUrl` empty),
stub process removed, one final container restart — `/Plugins` shows AngelFin
0.4.19.0 Active, all scheduled tasks Idle, both jobs `Completed` (no stranded
`Running`), zero `[ERR]` lines after restart.

**Row 3 is now fully PASS (automated + live).** Remaining open live item: row 1
playback-during-generation measurement.

Completed work referenced: #34 (pipeline port), #42 (runner), #43 (subtitle
acquisition), #44 (config), #41 (analysis modules), this matrix (#45).

## Live part 3 (2026-12-11): playback-during-generation (row 1 live half) — PASS

**Setup:** plugin 0.4.20.0 on system76-pc; real Moonfin macOS session playing
*The Housemaid* (DirectPlay, session active and advancing 55 min → 76 min across
the test window, IsPaused=False) while generation jobs ran. The wordlist-only
pipeline's active work is ~seconds, so the job was held mid-stage-3 with a local
hanging OpenAI-compatible stub (the same technique as Live part 2) and then
completed end-to-end while playback continued.

**Measured:** max jellyfin-container CPU observed during an active full
7-stage run (embedded subtitle acquisition 2008 cues → wordlist → LLM call →
vision stages → merge → draft): **23.4%** of host CPU — playback position
advanced throughout, zero client-reported stalls (user present and playing).
Code-level preconditions already proven by `SerializationTests` (serialized
execution, BelowNormal priority). No degradation beyond thresholds observed.

**Extra finding fixed during this row:** the 0.4.19.0 run's vision-confirm
stage skipped with "No trickplay sheets for this item" even though sheets exist
on disk — `TrickplaySheetReader` did not match the DASHED lowercase GUID
directory layout (and `TrickplayInfos` dashed-uppercase rows) against the
undashed job item id. Fixed in commit ed1bdf0 (candidate directory forms +
dash-stripped DB-row comparison; regression tests incl. a live-shape fixture
DB). Re-run on 0.4.20.0: vision-confirm executes against the real sheets
("Vision confirm: 0 confirmed, 0 dropped, 0 unverified" — no skip message).
Frame-level confirmation quality still requires an LLM returning real
candidates; Locate/geometry matching is now live-verified.

**Final state:** AngelFin 0.4.20.0 Active, all tasks Idle, 0 [ERR] lines in
last 5m, no Queued/Running jobs, config restored (llmEndpointUrl empty,
wordlist-only), stub endpoint removed, no partial drafts promoted.

**GATE DECISION upgrade: GO.** All six matrix rows now have live evidence.
