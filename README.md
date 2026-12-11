# angelfin-plugin

AngelFin Plugin — C# Jellyfin server plugin that executes AngelFin content filters (mute / skip) during playback, and (per spec v0.2.4) hosts the content-generation pipeline that was formerly the separate Studio app.

Spec: [docs/ARCHITECTURE-v2.md](docs/ARCHITECTURE-v2.md) · Backlog: [docs/BACKLOG-plugin.md](docs/BACKLOG-plugin.md)

## Status

Phase 2 complete (portable schema, plugin control plane); Phase 1 gate **PASSED** ([GATE-REVIEW-PHASE1.md](docs/GATE-REVIEW-PHASE1.md)). Phase 3 (in-plugin generation) is next — see backlog epics PLG-4/PLG-8 and issues [#40](https://github.com/chiappone/angelfin-plugin/issues/40)–[#48](https://github.com/chiappone/angelfin-plugin/issues/48).

## What it does

- **Playback enforcement** — mutes and skips filtered segments live during Jellyfin playback, driven by a monotonic playback clock anchored to client position reports. Skip uses the query-param `Playing/Seek?seekPositionTicks=` form (the JSON-body form is silently ignored by clients like Moonfin); plugin-issued mutes are tracked as ground truth (`mutedByUs`) so user-initiated mutes are never overridden.
- **Edition matching** — resolves items via TMDB/IMDB `ProviderIds`; a filter only enforces when the edition is confirmed (TMDB id + runtime ±60s). Unconfirmed matches stay report-only until accepted in the dashboard's Bindings section.
- **Per-user preferences** — enforce / report-only modes, category toggles, severity floors, action overrides, scene clustering (default 60s gap, adjustable).
- **Safety caps** — cumulative padded skip duration capped at 30% hard / 15% warning, mute cap 30% (configurable), applied after clustering; padding clamped to edition runtime. Invalid filters are quarantined, never executed.
- **Resilience** — on-disk filter cache keyed by revision id; registry unreachable → play with last-known filters and surface stale status. Revision updates never swap an active session's filter.
- **Coverage honesty** — categories that are `notAnalyzed`/`partial` in the selected revision are surfaced as such and never silently treated as enforced.

## Dashboard

The plugin ships a single Jellyfin admin page (**AngelFin → Dashboard**):

| Section | Purpose |
|---|---|
| Filters | Active filters with match status, edition bound, per-category coverage |
| Bindings | Unconfirmed edition matches with candidate revisions — accept/reject |
| Preferences | Per-user modes and category toggles |
| Activity | Recent enforcement events (mutes/skips with positions and client) — first stop when playback "seems off" |

## Layout

```
src/AngelFin.Plugin/
  Api/          Dashboard + bindings/claims MVC controllers, service registration
  Matching/     Work resolution, edition match predicate, binding store, session claims
  Planning/     Playback plan compiler (overlap, clustering, preference post-processing)
  Enforcement/  Modes, coverage surfacing, sanity caps, activity log, preference resolver
  Execution/    Mute/skip engines + enforcement coordinator, claims endpoint (PLG-061)
  Playback/     Monotonic playback clock
  Preferences/  Per-user preference storage
  Registry/     Community registry client, filter cache, revision update decisions
  Discovery/    Library inventory scanner (scheduled-task hook point — see PLG-044)
  Filters/      Filter document model + loader with validation/quarantine
  Session/      Session event plumbing
  Security/     Token handling
  Configuration/ Embedded settings + dashboard pages (HTML/JS)
tests/          xUnit test suite (366 tests) + shared fixtures
docs/           Architecture spec, backlog, gate reviews, phase docs
```

## Build & test

Requires .NET 10 SDK (`~/.dotnet/dotnet` on this machine).

```sh
dotnet build
dotnet test tests/AngelFin.Plugin.Tests
```

Deploy: `dotnet build` output DLL drops into Jellyfin's plugin directory alongside the manifest, then restart Jellyfin. The debug harness and test-media workflow are described in the Phase 1 docs (PLG-003).

## Known client constraints (from watcher validation, Moonfin macOS/Android TV)

- Remote Mute/Unmute works, ~0.5s state change; dominant timing error is ~1s position-report lag (covered by the 1500ms mute lead).
- Seek executes **only** via query param; the JSON-body form returns 204 and does nothing.
- Reported `IsMuted` is unreliable — the plugin treats its own issued mutes as ground truth.
- Audio passthrough and multi-client concurrency must be validated before official distribution (Phase 2 gate conditions).
