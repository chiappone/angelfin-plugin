# Phase 2 — Batch 1: Edition matching core + watcher mutual exclusion

Implements PLG-020, PLG-021, PLG-022, PLG-031 and PLG-061 (spec
`ARCHITECTURE-v2.md` §3.3, §4, §5.3).

## Behavior changes

### PLG-020 — Item → work resolution via ProviderIds
- The session snapshot now carries the item's full `ProviderIds`, title,
  production year and runtime (`RunTimeTicks/10 000 → RuntimeMs`).
- `WorkResolver` (existing) is now wired into the live path via
  `EditionMatchService`: ProviderIds (Tmdb/Imdb) are authoritative; the
  title+year fallback is **logged as `resolution=low-confidence`** and can
  never drive enforcement.

### PLG-021 — Strict v1 matching predicate (enforce gate)
- A filter match is **confirmed** only when the TMDB ids match AND
  `|item runtime − edition runtimeMs| ≤ 60 s` (edition label compared only
  when both sides declare one).
- **Unconfirmed** (id match, runtime/label disagrees) → the session runs in
  **report-only**: the full pipeline evaluates and every would-be Mute/SKIP is
  logged (`AngelFin ReportOnly: would have ...`) but **zero commands** reach
  the client. Log line on selection:
  `AngelFin match UNCONFIRMED for session X (filter F): <reason> — REPORT-ONLY...`.
- No id match (including low-confidence title+year) → no enforcement at all.

### PLG-022 — Binding persistence + revalidation
- Confirmed matches auto-persist a binding to
  `<data>/angelfin/bindings/<itemGuid>.json` (filterId, revisionId, media
  source, edition runtime/label/TMDB id, item runtime at bind time).
- An unconfirmed match can be promoted by a **user-accepted binding**
  (`PlaybackEnforcementCoordinator.AcceptBinding(sessionId)`; UI in PLG-024).
- Revalidation runs at every playback start: a filter/revision change or an
  item runtime change >60 s since bind time marks the binding **stale** →
  back to report-only.

### PLG-031 — Enforcement modes
- New plugin config field `EnforcementMode` (`enforce` default |
  `report-only` | `notify`). Non-enforce modes wrap the command adapter in a
  gate that logs intents and executes nothing. Per-match-state report-only
  (unconfirmed) is layered on top, per session.

### PLG-061 — Watcher/plugin mutual exclusion
- The plugin claims sessions it owns (confirmed match + enforce) and exposes
  them at `GET /AngelFin/claims` (plugin MVC controller). Claims are released
  on teardown/unload. See `docs/MUTUAL-EXCLUSION.md`.
- The Angelfin app mute-watcher now probes the claims endpoint (2 s cache)
  and stands down — no Mute/Unmute/Seek — for claimed sessions; a failed/404
  probe falls back to legacy behavior (safe deploy order). **Security update:**
  `GET /AngelFin/claims` now requires the administrator `RequiresElevation`
  policy; the watcher already sends its Jellyfin API-key Authorization header
  (API keys are administrators in Jellyfin 12.4) over Tailscale direct, so no
  app change is needed, but a normal-user key fails open and must not be used.
  The watcher is currently disabled.

## Tests
Suite grew 282 → 307 (all passing, zero warnings). New coverage:
- `EditionMatchServiceTests` — confirmed / ±60s boundary / 61s / id-missing /
  label-mismatch / title+year low-confidence / binding validity + staleness.
- `CoordinatorEditionMatchTests` — end-to-end: confirmed enforces + claims;
  runtime-mismatch, missing runtime, no-ids, no-filter → report-only/nothing;
  accepted binding promotes to enforce; stale binding demotes; auto-persisted
  bindings.
- `SessionClaimRegistryTests` — claim/release/persist/disabled.
- Existing coordinator suites updated to declare item runtime (7200000 ms)
  so they exercise the confirmed path under the new predicate.
