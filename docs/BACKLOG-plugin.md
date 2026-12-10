# AngelFin Plugin — Development Backlog

> **Source of truth:** `docs/ARCHITECTURE-v2.md` (v0.2.1). Ticket IDs are stable — use them in commits/issues. Order within an epic is build order; epics map to spec Phase 1 → Phase 2.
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
- [ ] **PLG-033** Coverage/limitation surfacing: (DISPLAY HALF DONE in PLG-025 dashboard — per-category coverage rendered from doc coverage fields; remaining: any non-display surfacing) when a category is `notAnalyzed`/`partial` in the selected revision, show it in plugin status — never claim filtering succeeded (§4, §7).
  - Acceptance: status endpoint/UI reflects coverage doc fields; unanalyzed category never silently treated as enforced. (§4, §7)
- [ ] **PLG-034** Padding/clamping: clamp all padding to runtime; apply sanity caps after clustering + overrides; cumulative skip cap 30% hard / 15% warning; cumulative mute cap 30% (configurable).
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

## Epic PLG-5 — Studio & Registry Clients (P2 — Phase 2/3)

- [ ] **PLG-050** *(Phase 2 stretch)* Registry client abstraction + `GET /matches` bounded-batch lookup; **disclosure + opt-out**: registry queries reveal requested work ids — implement private/local-only mode (§5.2).
  - Acceptance: private/local-only mode makes zero outbound registry calls; batch lookup bounded (≤ N ids per request); opt-out documented in setup guide. (§5.2)
- [ ] **PLG-051** *(Phase 2 stretch)* Scoped device token auth (read + publish scopes, revocable); token storage in plugin config.
  - Acceptance: read-scope token cannot publish; revoked token fails closed to cached filters (PLG-040); token never logged. (§5.2, §6)
- [ ] **PLG-052** Studio client: submit generation jobs, poll status, fetch/approve drafts (`/api/studio/v1` §6.3); item marked "uncovered" when no Studio configured.
- [ ] **PLG-053** Publication flow: local draft → explicit user approval → POST revision to registry; store returned revision identity locally (§6.1).
- [ ] **PLG-054** ETag/conditional fetch of revisions; revocation freshness handling (revoked = deselect when known; surface stale status).
- [ ] **PLG-055** Reports from the plugin: "this skip was wrong / missed content" one-click report tied to revision id (§7, §8).

## Epic PLG-6 — Watcher Migration & Cutover (P2)

- [ ] **PLG-060** *(Phase 2 stretch)* Export existing app filters (filtersJson) → schema v1 documents + edition revalidation script (spec §9 migration).
  - Acceptance: live Angelfin DB WH filter exports to a schema-v1 doc loading in the plugin (FilterLoader valid, 0 quarantined); resolveAction mapping preserved (language→mute defaults).
- [ ] **PLG-061** *(Phase 2 stretch)* Watcher/plugin mutual exclusion: plugin enabled for a session → app watcher stands down (feature flag or detection); never double-execute.
  - Acceptance: with both running, exactly one executor issues Mute/Seek per interval (log cross-check between app watcher and plugin); flag to force either side for rollback testing. (§9)
  - Status: code complete both sides (plugin claims endpoint `GET /AngelFin/claims` + `SessionClaimRegistry`; app watcher stand-down in AngelFinApp 38c0c87), contract tests added (`AngelFinClaimsEndpointTests`, `CoordinatorEditionMatchTests`, `SessionClaimRegistryTests`). Remaining: live single-execution log cross-check + rollback probe — steps in docs/MUTUAL-EXCLUSION.md "Live verification".
- [ ] **PLG-062** *(Phase 2 stretch)* Cutover doc: runbook for switching Angelfin's live setup from watcher to plugin; rollback path (watcher re-enable).
  - Acceptance: runbook covers disable-watcher → verify plugin enforcing → rollback; rollback tested once on the live server. (§9)

## Epic PLG-8 — Studio Core & Community Platform (P1/P2 — Phase 3/4, spec v0.2.3)

Spec v0.2.3: Studio is headless (API-only); Community web UI is the platform's single user-facing interface (review, drafts, forks). GitHub issues #34-#39.

- [ ] **PLG-100** Extract Studio Core from AngelFinApp — headless API-only worker, /api/studio/v1, persistent job queue (#34, Phase 3).
- [ ] **PLG-101** Community platform bootstrap — registry API v1, PostgreSQL, accounts, scoped tokens (#35, Phase 4).
- [ ] **PLG-102** Community timeline editor — donate Next.js timeline component; single editor for reviews/drafts/forks with edition-identity guards (#36, Phase 4).
- [ ] **PLG-103** Community review queue — pending_review state, approve/correct/reject (#37, Phase 4).
- [ ] **PLG-104** Community fork/derive — fork endpoint, private forks, attributed derived publication (#38, Phase 4).
- [ ] **PLG-105** Studio draft submission — drafts post to author's Community account; plugin deploy re-targets Community drafts; AngelFinApp UI retires after cutover (#39, Phase 3/4).

## Epic PLG-7 — Distribution & Docs (P3 — Phase 4)

- [ ] **PLG-070** Plugin packaging + custom Jellyfin plugin repository manifest; GitHub releases CI (§11: repo first, official catalog later).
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
