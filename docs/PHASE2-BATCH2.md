# Phase 2 — Batch 2: Per-user preferences, manual binding flow, management dashboard

Implements PLG-024, PLG-025, PLG-030 and PLG-032 (plus the PLG-033 **display
half**) — spec `ARCHITECTURE-v2.md` §3.3, §4, §7.

## PLG-030 — Per-Jellyfin-user preferences

- Storage: `data/angelfin/prefs/users/<userId>.json` per user (JSON-file store
  `JsonUserPreferencesStore`, atomic writes, corrupt files warn and fall back),
  plus `data/angelfin/prefs/server-defaults.json` for server-wide defaults.
  The server default is **seeded from the plugin configuration** at startup
  (mode, leads/tails, seek grace, category toggles) and still overridden
  field-by-field by `server-defaults.json` when that file exists.
- Document shape (spec §4): `mode` (**null = inherit** the server default —
  persisted only when explicitly set), per-category toggles (`language`,
  `sexNudity`, `violence`, `substances`, `misc`), `minSeverity` (0–5 floor),
  `actionOverrides` (`"category"` or `"category/subcategory"` → `mute` |
  `skip` | `none`), `userSeekGraceMs` override, padding fields.
- Resolution: per session start, the coordinator resolves the playing user's
  document and maps it onto the compile-engine preferences
  (`UserPreferenceResolver.ToPlanning`); log line
  `AngelFin user preferences resolved for user <id>: mode=... categories=[...] ...`.
  Unknown/missing user, no store, or resolution failure → server-wide
  preferences (never throws).

## PLG-032 — Compile-engine enforcement of toggles, floors, overrides, caps

- The compile path applies, per effective preferences: disabled categories are
  dropped, entries below the severity floor are dropped, action overrides
  remap mute↔skip↔none (`none` drops), skip clustering runs after preference
  filtering (`Clustering.Cluster`, same-category only).
- Caps (§7, PLG-034 service reused): padding clamped to `[0, runtime]`,
  forward-only skip spans (overlaps clipped/merged), cumulative skip cap 30%
  hard (latest entries dropped, warning logged) / 15% warning, mute cap 30%
  (configurable via `SanityCapService.Options`) — measured on padded-union
  durations after clustering.
- Boundary cases, clamping to runtime edges, cap-boundary and drop-latest
  behavior are unit-tested (`SanityCapServiceTests`,
  `EnforcementModeTests.DisabledCategory/SeverityFloor/...`,
  `CoordinatorUserPreferencesTests`).

## PLG-024 — Manual binding flow (REST)

- When a session resolves to an **unconfirmed** match, the coordinator
  surfaces a **pending candidate** (item id, media source, detected
  TMDB/IMDB ids + runtime, candidate filter revisions with edition metadata)
  in the `PendingBindingRegistry` (in-memory, per (item, media source)).
- REST endpoints on the plugin MVC surface (`AngelFinServiceRegistrator`):
  - `GET  /AngelFin/bindings/pending` — current candidates;
  - `POST /AngelFin/bindings/accept` `{itemId, filterId?}` — persists the
    binding via `JsonBindingStore` (`MatchOutcome.Unconfirmed`, user-accepted),
    clears the candidate;
  - `POST /AngelFin/bindings/reject` `{itemId}` — remembers the rejection with
    the detection signature (ids + runtime): the item stays report-only and
    the candidate is **not re-surfaced** while the signature is unchanged; a
    changed signature (different file/edition) re-surfaces it.
- `AcceptBinding(sessionId)` (session-path accept) also clears the pending
  candidate. Registry stays disabled until configured by the plugin, so
  library/test contexts are unaffected.

## PLG-025 — Management dashboard (`GET /AngelFin`)

Server-rendered HTML (`AngelFinDashboardController`, minimal JS, no build
toolchain, no keys/tokens displayed), four sections:

1. **Filters** — every loaded filter document: id, revision, work, edition,
   match status (confirmed / bound-accepted-unconfirmed / unconfirmed-pending
   / unmatched), bound edition, and per-category coverage from the doc's
   coverage map via `CoverageStatusService` (`complete`/`partial`/
   `notAnalyzed`, colored) — the PLG-033 display half.
2. **Bindings** — pending unconfirmed candidates with detected ids/runtime,
   candidate revisions and Accept/Reject forms posting to the PLG-024
   endpoints.
3. **Preferences** — per-user editors for each Jellyfin user (via
   `IUserManager.GetUsersIds()`, degrading gracefully when unavailable) plus a
   manual user-id entry: mode dropdown (inherit/enforce/report-only/notify),
   category checkboxes, severity floor, seek grace; saving writes the
   PLG-030 prefs file (takes effect at next playback start, no restart).
4. **Activity** — last 50 events from the in-memory ring buffer
   (`ActivityLog`, 200 events) written by the coordinator on every
   MUTE/UNMUTE/SKIP: timestamp, event type, session id, item title, position,
   executed vs report-only.

Authorization (security hardening — supersedes the earlier assumption): every
`/AngelFin/*` MVC action requires Jellyfin's `RequiresElevation` administrator
policy. The earlier statement that the surface sat "within Jellyfin's plugin
API scope" without an `[Authorize]` attribute was wrong: no controller had an
authorize attribute and all routes answered anonymously. The anonymous allow
list is now empty — no standalone page exists outside Jellyfin; direct URL hits
to `/AngelFin`, `/dashboard` and `/generate` return 401, while the signed-in
settings page fetches the card HTML with scripted requests carrying the web
client's Jellyfin Authorization header (obtained from `window.ApiClient` at
request time). Native form posts are converted to scripted requests.
No keys/tokens in payloads, markup, URLs, logs or plugin storage.

## Results (PLG-024 / PLG-025 verification — December 2026)

- Suite: **346 passing, zero warnings** (was 325 at batch completion). Added:
  - `ActivityLogTests` — ring-buffer retention at capacity (200), last-N
    windowing, **per-session filtering with count applied after the filter**,
    clear, and the shared-instance path the coordinator + dashboard use.
  - `AngelFinEndpointsTests.Accept_MultipleRevisions_PersistsTheSelectedRevision`
    — accepting with a specific `filterId` binds THAT revision (id, label,
    runtime), not the first candidate.
  - `AngelFinEndpointsTests.Reject_UnknownItem_Returns404` — reject 404 path.
  - `AngelFinEndpointsTests.Dashboard_MultiRevisionCandidate_RendersRevisionSelector`
    — multi-revision candidates render a revision `<select>`; single-revision
    candidates keep the hidden-input form.
- Bug fixed during verification: `ActivityLog.Recent(count, sessionId)` applied
  the count window against the *unfiltered* buffer, so "last N events **per
  session**" dropped valid events whenever a session filter was combined with a
  count. It now applies `TakeLast(count)` after the session filter (PLG-025
  acceptance criterion).
- Dashboard gap fixed during verification: candidates carrying multiple
  candidate revisions previously bound the first revision silently; the Accept
  form now renders a revision selector (PLG-024 "list of available revisions").

## Not verifiable without a live user session

The following are covered by tests at the Core/handler level but need a real
Jellyfin session (live playback) to verify end to end:

- The dashboard rendering and authorization surface (navigation entry in the
  dashboard drawer). Superseded: the earlier claim that the surface sat in
  Jellyfin's authenticated scope was wrong — no controller had an `[Authorize]`
  attribute until the security hardening; see `docs/ARCHITECTURE-v2.md` §5.5
  and the post-deploy live checks.
- The coordinator actually surfacing pending candidates on real unconfirmed
  matches during playback (tests surface candidates directly through
  `PendingBindingRegistry`).
- Per-user preference changes taking effect at the next playback start
  (resolution path is unit-tested; live behavior is not).
- `IUserManager`-backed user listing in the Preferences section (tests run
  without a user manager and assert graceful degradation only).
- Activity events from real playback (MUTE/UNMUTE/SKIP written by the
  coordinator) appearing in the dashboard ACTIVITY section.

## Tests

Suite: 346 passing (was 307 at batch start), zero warnings, `TreatWarningsAsErrors` on. New:
- `PendingBindingRegistryTests` — surface/accept/reject/re-surface rules,
  signature change, filter-id lookup, disabled-by-default.
- `CoordinatorUserPreferencesTests` — server-default fallback (no store / no
  user / unknown user), per-user category toggle off (other user unaffected),
  severity floor, action override skip→mute, per-user report-only mode with
  mode inheritance.
- `AngelFinEndpointsTests` — bindings pending/accept/reject handlers with a
  fake-free real `JsonBindingStore`, rejection memory, dashboard renders all
  four sections incl. accept/reject + prefs forms and no token text, prefs
  save persists the user file.
- `FilterPreferencesTests` updated for the nullable (inherit) mode semantics;
  `JsonUserPreferencesStore` now also parses `userSeekGraceMs` from files.
