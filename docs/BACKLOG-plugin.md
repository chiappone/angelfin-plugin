# AngelFin Plugin — Development Backlog

> **Source of truth:** `docs/ARCHITECTURE-v2.md` (v0.2.4). Ticket IDs are stable — use them in commits/issues. Order within an epic is build order; epics map to spec Phase 1 → Phase 2. Issues synced 2026-12-11 (issues #40–#48 created from the v0.2.3/v0.2.4 architecture diff; duplicates #30 and #28 cleaned up).
> **Priority:** P0 = gate blocker, P1 = core, P2 = polish, P3 = later/deferred.

---

## Epic PLG-0 — Skeleton & Proof Environment (P0)

- [ ] **PLG-001** C# .NET Jellyfin plugin skeleton: manifest (`.ab`/meta), plugin class, config page (registry URL placeholder, Angelfin base URL, device token field), DI/logging wiring.
- [ ] **PLG-002** Load a filter document from local JSON (provisional schema v1 shape from §3) into an in-memory index; validate with sanity limits (§7) on ingest; quarantine invalid.
- [ ] **PLG-003** Local debug harness: scripted test media + a stub filter for a known movie (start with Wuthering Heights TMDB 1316092 data as fixture), dev docs for `dotnet build` → Jellyfin plugin dir deployment.
- [ ] **PLG-004** Session event plumbing: subscribe to `PlaybackStart`/`PlaybackProgress`/`PlaybackStop`; log item id, position, audio track, session/user. No actions yet.

## Epic PLG-1 — Playback Proof of Concept (P0 — Phase 1 gate)

*Known constraints to encode (from watcher validation, spec §10): query-param-only seek; ~1s position-report lag; unreliable client `IsMuted`; ~0.5s mute command round-trip.*

- [ ] **PLG-010** Monotonic estimated playback clock: anchored to latest client position report; pause/seek/stale-state invalidation (§5.3). Unit tests with simulated report cadence.
- [ ] **PLG-011** Mute execution: on clock entering `[startMs − lead, endMs + tail]` of a mute entry → send `Command/Mute` / `Command/Unmute` (ticks = ms × 10,000). Track plugin-issued mutes as ground truth (`mutedByUs`); never unmute user-initiated mutes; reconcile on stop.
- [ ] **PLG-012** Mute test matrix on unmodified Moonfin: word-level muting accuracy, audible leakage, manual volume change mid-mute, audio passthrough, user-already-muted, pause/resume mid-mute, disconnect mid-mute. Record measured thresholds (gate evidence).
- [ ] **PLG-013** Skip execution: seek via **query-param** `Playing/Seek?seekPositionTicks=` to `endMs + landing`; per-session fired-segments set to prevent seek loops; re-arm if user deliberately seeks backward into a pending segment.
- [ ] **PLG-014** Skip test matrix on Moonfin: seek accuracy (landing offset), seek during buffering, concurrent sessions, seek ignored/error handling, repeated-seek suppression.
- [ ] **PLG-015** Overlap/compilation engine: merge overlapping annotations → normalized playback plan; **skip precedence over mute**; apply category toggles, severity floor, action overrides (§3.1, §4). Pure unit-testable service.
- [ ] **PLG-016** Scene clustering: merge same-category skips with gap ≤ `clusterSkipGapMs` (default 60s, user-adjustable) into single skip blocks *after* preference filtering (§4).
- [ ] **PLG-017** **Phase 1 GATE review:** demo on Moonfin (macOS + Fire TV), record vs. thresholds; go/no-go decision + doc. If mute enforcement unreliable → investigate upstream Moonfin/Jellyfin auto-mute segments (§5.3) before any distribution.

# Phase 2 — Portable schema and Plugin control plane

Epics PLG-2/PLG-3/PLG-4 (P1) are the Phase 2 core; PLG-050/051 (registry
basics) and PLG-060–062 (watcher cutover) are Phase 2 stretch. Phase 1 gate
PASSED (docs/GATE-REVIEW-PHASE1.md, PLG-017): carry its conditions into Phase
2 acceptance — second-client validation before distribution claims, passthrough
+ concurrency tests before official catalog.

## Epic PLG-2 — Edition Matching & Item Resolution (P1)

- [x] **PLG-020** Item → work resolution via Jellyfin `ProviderIds` (Tmdb/Imdb); title+year as logged low-confidence fallback only.
  - Acceptance: session snapshot's TmdbId/ImdbId resolve to a filter document; title+year fallback logs `resolution=low-confidence`; unit tests for both paths and no-id case. (§3.3, §5.3)
- [x] **PLG-021** v1 matching predicate: confirmed = TMDB id match AND |runtime diff| ≤ 60s (± edition label when both declare). Anything else = unconfirmed → report-only until user accepts binding (§3.3).
  - Acceptance: predicate pure + unit-tested (exact / ±60s boundary / 61s / edition label mismatch); unconfirmed match never enforces without explicit user binding. (§3.3)
- [x] **PLG-022** Edition metadata capture: local runtime, edition hints; persist filter↔media-source binding; revalidate on file/edition change.
  - Acceptance: binding persisted per media source id; runtime change >60s invalidates binding; revalidation runs on playback start. (§3.3, §3.5)
- [x] **PLG-023** Audio-track language binding: resolve session audio language; on unknown/mismatched track, degrade `language`-category mutes to report-only; visual skips unaffected (§3.3).
  - Acceptance: session audio language (from snapshot media streams) gates language-category mutes; unknown language → mutes logged not fired; skip intervals unaffected; unit tests. (§3.3)
- [x] **PLG-024** Manual binding UI: when unconfirmed match, plugin surfaces "accept this filter for this file?" prompt + list of available revisions.
  - Acceptance: plugin status page lists unconfirmed matches with candidate revisions; accepting persists a binding (PLG-022); rejecting keeps report-only. (§3.3)
- [x] **PLG-025** Plugin management dashboard: a single Jellyfin admin page (AngelFin → Dashboard) unifying the UI surfaces from PLG-024/030/031/032/033 instead of scattered config fields.
  - Sections: (1) **Filters** — active filters with match status (confirmed/unconfirmed/report-only), edition bound, coverage per category (feeds PLG-033); (2) **Bindings** — unconfirmed matches with candidate revisions + accept/reject (IS PLG-024's UI); (3) **Preferences** — per-user modes and category toggles (feeds PLG-030/031/032); (4) **Activity** — recent enforcement events (mutes/skips fired with positions and session/client), the first thing to check when playback "seems off".
  - Acceptance: dashboard renders from plugin state without server restart; activity log retains last N events per session; all actions persist (bindings via PLG-022, prefs via PLG-030); no sensitive data (keys/tokens) displayed. Depends on PLG-020–022 match data.

## Epic PLG-3 — Preferences & Modes (P1)

- [x] **PLG-030** Per-Jellyfin-user preferences (§4 document shape): per-user storage with server defaults; config UI in plugin settings.
  - Acceptance: preferences resolve per UserId falling back to server defaults; editing the live WH prefs (muteLead 1500 etc.) takes effect on next playback start without restart. (§4)
- [x] **PLG-031** Modes: `enforce`, `report-only` (log what would have fired, act on nothing); `notify` only if client capability exists — probe and document.
  - Acceptance: report-only mode logs intents with zero Mute/Seek commands sent (log-verified); mode switchable per user; notify probed via session capabilities and documented. (§4, §5.3)
- [x] **PLG-032** Category toggles + severity floor + action overrides enforcement in the compile engine (with PLG-015 tests).
  - Acceptance: disabled categories/substances-off verified end-to-end live (already the Phase 1 default); overrides remap mute↔skip↔none; tests extend PLG-015 suite. (§4)
- [x] **PLG-033** Coverage/limitation surfacing: per-category coverage rendered from doc coverage fields in the PLG-025 dashboard; non-display surfacing via `CoverageStatusService` (enabled category with `notAnalyzed`/`partial` coverage never claims enforcement) (§4, §7). *Implemented — `Enforcement/CoverageStatusService.cs`, tests in `CoverageAndCapsTests.cs`; issue #21 closed.*
  - Acceptance: status endpoint/UI reflects coverage doc fields; unanalyzed category never silently treated as enforced. (§4, §7)
- [x] **PLG-034** Padding/clamping: `SanityCapService` clamps padding to runtime and applies caps after clustering + overrides; cumulative skip cap 30% hard / 15% warning; cumulative mute cap 30% (configurable). *Implemented — `Enforcement/SanityCapService.cs` (SkipWarningFraction 0.15, SkipHardCapFraction 0.30, MuteCapFraction 0.30), tests in `CoverageAndCapsTests.cs`; issue #22 closed.*
  - Acceptance: caps enforced AFTER clustering (cluster output re-checked); padding clamped to edition runtime; WH fixture still compiles 15/26 with warnings logged. (§4, §7)

## Epic PLG-4 — Cache, Resilience & Lifecycle (P1)

- [ ] **PLG-040** On-disk filter cache keyed by revision id; registry unreachable → play with last-known cached filters, surface "stale" status (§5.2).
  - Acceptance: cache hit serves playback with registry down; stale banner in status; cache invalidates on revision change. (§5.2)
- [ ] **PLG-041** Revision update handling: never swap an active session's filter; apply approved updates at next playback start (§3.5).
  - Acceptance: mid-playback revision update defers to next start (log-verified); active session unaffected. (§3.5)
- [x] **PLG-042** Session state lifecycle: per-session state machine, cancellation of pending actions on stop/seek/session change, reconciliation of plugin-owned mutes on disable/unload.
  - Acceptance: disable/unload mid-mute issues Unmute (already unit-tested in coordinator teardown); stop/seek cancel pending intents; live check with two rapid start/stop cycles. (§5.3)
- [ ] **PLG-043** Library discovery: scheduled-task scan of selected libraries; maintain item inventory for batch matching (no auto-upload — §7).
  - Acceptance: scheduled task enumerates selected libraries into a local inventory; nothing leaves the server. (§7)
  - Status: `Discovery/LibraryInventoryService` implemented (snapshot persist, incremental refresh); **scheduled-task registration is the missing piece** — tracked by **PLG-044 (#40)**.

## Epic PLG-5 — Registry Clients (P2 — Phase 2/4; Studio retired by spec v0.2.4)

- [ ] **PLG-044** C# scheduled-task host infrastructure: shared `IScheduledTask` wrapper + registration in `Plugin.cs` (idle-priority, serialized across plugin tasks, cancellation, progress). Prerequisite for PLG-043's scan trigger and PLG-106's runner. **(#40)** (§6.1, §10 Phase 3)
- [x] **PLG-050** Registry client abstraction + `GET /matches` bounded-batch lookup; private/local-only mode makes zero outbound registry calls; batch lookup bounded (≤ N ids per request); opt-out documented. *Implemented; issue #27 closed.* (§5.2)
- [x] **PLG-051** Scoped device token auth (read + publish scopes, revocable); token storage in plugin config; read-scope cannot publish; revoked token fails closed to cached filters (PLG-040); token never logged. *Implemented; issue #28 closed.* (§5.2, §6)
- [~] **~~PLG-052~~ Studio client: RETIRED by spec v0.2.4** — Studio deleted, `/api/studio/v1` removed. Surviving residue (generation job queue/status surfacing in the dashboard) folded into **PLG-106 (#42)**.
- [ ] **PLG-053** Publication flow: local draft → explicit user approval → `POST /filters` / `POST /filters/{filterId}/revisions` on Community; store returned revision identity locally; publish-scope token fails closed; machine-generated drafts land `pending_review` (§8.1). **(#48)** (§6.1 step 6, §7, §8)
- [ ] **PLG-054** ETag/conditional fetch of revisions (`If-None-Match`/304); revocation freshness handling (revoked = deselect when known; surface stale status). **(#46)** (§8, §7)
- [ ] **PLG-055** Reports from the plugin: "this skip was wrong / missed content" one-click report from the dashboard Activity section, tied to revision id → Community `POST /filters/{filterId}/report`; zero outbound calls in private/local-only mode. **(#47)** (§7, §8)

## Epic PLG-6 — Watcher Migration & Cutover (P2)

- [ ] **PLG-060** *(Phase 2 stretch)* Export existing app filters (filtersJson) → schema v1 documents + edition revalidation script (spec §9 migration).
  - Acceptance: live Angelfin DB WH filter exports to a schema-v1 doc loading in the plugin (FilterLoader valid, 0 quarantined); resolveAction mapping preserved (language→mute defaults).
- [ ] **PLG-061** *(Phase 2 stretch)* Watcher/plugin mutual exclusion: plugin enabled for a session → app watcher stands down (feature flag or detection); never double-execute.
  - Acceptance: with both running, exactly one executor issues Mute/Seek per interval (log cross-check between app watcher and plugin); flag to force either side for rollback testing. (§9)
  - Status: code complete both sides (plugin claims endpoint `GET /AngelFin/claims` + `SessionClaimRegistry`; app watcher stand-down in AngelFinApp 38c0c87), contract tests added (`AngelFinClaimsEndpointTests`, `CoordinatorEditionMatchTests`, `SessionClaimRegistryTests`). Remaining: live single-execution log cross-check + rollback probe — steps in docs/MUTUAL-EXCLUSION.md "Live verification". *(duplicate issue #30 closed 2026-12-11; #33 is canonical)*
- [ ] **PLG-062** *(Phase 2 stretch)* Cutover doc: runbook for switching Angelfin's live setup from watcher to plugin; rollback path (watcher re-enable).
  - Acceptance: runbook covers disable-watcher → verify plugin enforcing → rollback; rollback tested once on the live server. (§9)

## Epic PLG-8 — In-plugin Generation & Community Platform (P1/P2 — Phase 3/4, spec v0.2.4)

Spec v0.2.4: Studio retired — two products (Plugin: execution + generation; Community: distribution + single UI). GitHub issues #34-#39 (retitled/refocused by v0.2.4).

- [ ] **PLG-100** In-plugin generation engine: port TS pipeline to C# as scheduled tasks (§6, §6.3 porting rules) (#34, Phase 3). Decomposition in **#41** (PLG-100a): LLM lenient parser, Trickplay sprite reader, wordlist CPU path, classification contract, scene merging, draft-time validation gates, cross-language fixture harness — harness must exist **while AngelFinApp is still runnable**. *Implementation landed 2026-12-11: all PLG-100a sub-workstreams committed (`Generation/Analysis/**`, `Generation/Pipeline/GenerationPipeline.cs` 7-stage port + DI wiring); 33-case cross-language fixture harness (`tests/Fixtures/Generation/`) re-verified 2026-12-11 — TS side 33/33 against verbatim legacy tsc output, C# side 34/34; full audit of all 7 sub-items found zero divergences (one cosmetic [REVIEW] trailing-space xfail, README-documented). LIVE E2E (part 1, 2026-12-11): plugin 0.4.18.0 deployed to system76-pc; real job on Crimes and Misdemeanors completed all 7 stages — embedded SRT acquisition (2008 cues), wordlist 13 entries, schema-v1 draft written + deserialized as FilterDocument. Jellyfin 12 load defects found and fixed (commit 84828e5: registrations moved out of AngelFinPlugin, concrete IScheduledTask shells, MediaBrowser auth header, config store wired, 15s embedded timeout). Remaining: live restart-resume + playback-during-generation measurement (#45).*
- [x] **PLG-106** Generation runner: Jellyfin scheduled-task wrapper — serialized (concurrency 1), idle-priority, resumable from persisted stage state across restarts, cancellable, idempotent per media source + categories + config, stage progress in PLG-025 dashboard. Depends on PLG-044 (#40). **(#42)** (§6.1, §10 Phase 3) *(closed; issue #42, commit 93679c8 — `GenerationRunnerTask` + `GenerationJobQueue` + `PluginTaskProgressRegistry` wiring)*
- [x] **PLG-107** Subtitle acquisition service: embedded-SRT extraction with short timeout → subtitlecat fallback; English-likelihood gate on claimed-language labels; percent-encoded detail paths; subtitle-only path marks visual coverage not established. **(#43)** (§6.3, §10 Phase 3) *(closed; issue #43, commit b6d9099 — `Generation/Subtitles/**`)*
- [x] **PLG-108** Generation configuration: LLM endpoint URL + model selector w/ auto-detect probe, per-pipeline toggles (vision confirm/sweep), category scope, subtitle-fallback toggle, concurrency fixed at 1, external-inference consent disclosure gating generation. **(#44 — reopened 2026-12-12 for the missing settings UI, re-closed same day)** (§6.4, §10 Phase 3) *(Config store + endpoints: commit d1de46b — `Generation/Config/**`; consent gate enforced by `GenerationConfig.Clamp()`. Settings UI: commit b2466bf — Generation section in `AngelFinSettingsPage` wired to `/AngelFin/generation-config` incl. model auto-detect probe + consent Disclosure; `tests/.../Configuration/GenerationSettingsPageTests.cs` 3 tests.)*
- [~] **~~PLG-110~~ Auto-queue generation job on playback with no acceptable filter — REJECTED by user decision 2026-12-12.** **(#49 — closed not planned)** *(Implemented in b2466bf, removed in the same day's follow-up (v0.4.23.0): the user does NOT want playback-driven generation — an unfiltered movie must simply play normally. Generation is triggered manually/explicitly only; the spec §6.1 step 2 auto-queue trigger is intentionally divergent from the user's preference. `GenerationJobQueue.Enqueue` again has no playback-side call sites.)*
- [x] **PLG-111** Explicit movie picker + enqueue endpoint — admin searches the library in the dashboard Generation card and clicks Generate (the ONLY enqueue path). **(#50 — closed; live E2E 2026-12-12)** *(Commits 0f5680e + e5a911d — `Api/AngelFinGenerationJobsController.cs` (search + enqueue + immediate `ITaskManager.QueueScheduledTask<GenerationRunnerJellyfinTask>()` kick), dashboard picker UI, 14 tests; 771 passing. LIVE: Wuthering Heights picked → job ran all 7 stages → draft 79 entries (15% coverage) → ingested to Community as private PENDING_REVIEW draft.)*
- [x] **PLG-109** Generation gate test matrix: consumer playback OK during active generation job; wordlist-only path works with no LLM endpoint; restart-resume verified; cancel leaves no partial import; measured thresholds + go/no-go doc. Analog of PLG-012/014 gate evidence. Depends on #41/#42/#43/#44. **(#45)** (§10 Phase 3) *(closed 2026-12-11, gate GO; issue #45 — all six rows have live evidence in `docs/GATE-REVIEW-GENERATION.md`: automated 11/11 (commit 7978202), stranded-Running fix 87a9b18, live no-LLM E2E 0.4.18.0, live restart-resume 0.4.19.0 (mid-job docker kill → checkpoint resume), live playback-during-generation 0.4.20.0 (max 23.4% container CPU, no client stalls); trickplay dashed-GUID fix ed1bdf0.)*
- [x] **PLG-101** Community platform bootstrap — registry API v1, PostgreSQL, accounts, scoped tokens (#35, Phase 4). *(closed; issue #35 — implemented in `angelfin-community` repo, Group C wave 1; verified: npm run build + tsc pass, 22/22 end-to-end acceptance checks over live HTTP; interop test completed via PLG-105 #39.)*
- [x] **PLG-102** Community timeline editor — donated Next.js timeline; single editor for reviews/drafts/forks with edition-identity guards (#36, Phase 4). *(closed; issue #36 — `angelfin-community`, Group C wave 1; npm run build + tsc pass, 22/22 e2e acceptance checks.)*
- [x] **PLG-103** Community review queue — pending_review state, approve/correct/reject (#37, Phase 4). *(closed; issue #37 — `angelfin-community`, Group C wave 1; npm run build + tsc pass, 22/22 e2e acceptance checks.)*
- [x] **PLG-104** Community fork/derive — fork endpoint, private forks, attributed derived publication (#38, Phase 4). *(closed; issue #38 — `angelfin-community`, Group C wave 1; npm run build + tsc pass, 22/22 e2e acceptance checks.)*
- [x] **PLG-105** Plugin draft submission → author's Community account; deploy/publish re-targets Community drafts; AngelFinApp retires after cutover (#39, Phase 3/4). *(Plugin side landed 2026-12-11 per CONTRACT-wave2: `Registry/CommunityDraftClient.cs` (ICommunityDraftClient: IngestDraftAsync/FetchLatestAsync ETag-aware/PublishFilterAsync via:"plugin"/PublishRevisionAsync), runner ingest hook in `Generation/Runner/GenerationRunnerTask.cs` + job fields in `GenerationRunnerModels.cs` (local-only = zero HTTP; ingest failure never fails the job), dashboard deploy + publish flows in `Api/AngelFinCommunityController.cs` + `Api/AngelFinDashboardController.cs` Community card (explicit approval step, PENDING_REVIEW surfaced), settings-page Community labels + ingest-off-by-default disclosure. Tests: `tests/.../Registry/CommunityDraftClientTests.cs`, `tests/.../Generation/Runner/CommunityIngestHookTests.cs`, `tests/.../Api/AngelFinCommunityControllerTests.cs` — 678 passed / 0 failed. Community ingest route + e2e cutover owned by Community child/lead; AngelFinApp retirement still pending cutover.)*

## Epic PLG-7 — Distribution & Docs (P3 — Phase 4)

- [x] **PLG-070** Plugin packaging + custom Jellyfin plugin repository manifest; GitHub releases CI (§11: repo first, official catalog later). *Implemented — `plugin.json` holds the plugin identity (guid/name/description/owner/category/targetAbi/repository); `scripts/plugin-repo.py` builds the deterministic plugin archive `dist/AngelFin_<version>.zip` (DLL + deps.json + `meta.json`) with its MD5 checksum and upserts the version entry in the Jellyfin repository `manifest.json`; `.github/workflows/release.yml` runs build + tests on every push to `main`, cuts the `v<version>` GitHub release with the zip attached when the version has no release yet, and pushes the updated manifest to the `gh-pages` branch served at `https://chiappone.github.io/angelfin-plugin/manifest.json`; README §Install in Jellyfin documents the repository URL + catalog install flow. The archive also ships the plugin logo (`assets/icon.png`; `meta.json` `imagePath: "icon.png"`) and the manifest entry carries `imageUrl` served from Pages, so Jellyfin shows the AngelFin logo in the plugin list (`GET /Plugins/{id}/{version}/Image`).*
- [ ] **PLG-071** Consumer setup guide: install → point at Community registry (or self-hosted) → token → per-user prefs. Target: <5 min, no Studio.
- [ ] **PLG-072** Contributor guide: Studio setup, draft review, publication flow, licensing (CC-BY-4.0 draft default).
- [ ] **PLG-073** Opt-in telemetry hook for install/active-session metrics (spec §1) — default OFF, documented.
- [ ] **PLG-074** TV episodes: schema already extensible (`mediaType`) — identity per series/season/episode; defer until movies prove out (§11).

---

## Cross-cutting / definition-of-done (all tickets)

- Every executed action is validated behaviorally, not just API-2xx (§5.3).
- No secrets, credentials, or local paths in filter documents or logs.
- Schema validation shared with TS side — fixtures in both C# and Zod (§3.2).
- Unknown optional fields ignored; unknown schema majors rejected.

## Immediate next action

**PLG-001 + PLG-004** (skeleton + session events) — unblocks everything and answers the "can a C# plugin even see sessions reliably" question before any playback code.
