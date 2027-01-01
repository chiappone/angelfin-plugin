# AngelFin Plugin — Anonymous Usage Statistics (PLG-073)

AngelFin Community publishes aggregate, privacy-respecting product analytics
(active installations, filtered playbacks, retention, downloads, contributions)
behind the admin dashboard at `angelfin.media/admin/analytics`. This document
describes the plugin half of that pipeline.

## Enabled by default (opt-out)

- `PluginConfiguration.TelemetryEnabled` defaults to **true**.
- Settings → Connection → **Share anonymous usage statistics** is checked by
  default; unchecking it disables telemetry (`TelemetryEnabled: false`).
- While disabled the plugin makes **zero telemetry requests** (no heartbeat, no
  filtered-playback events).
- Normal Community API calls (registry lookup, draft/revision fetch, publish,
  reports, evidence upload) always carry the headers below **regardless** of the
  telemetry setting — the installation id is a random local UUID, not an
  identity.

## What is collected

| Datum | Where it goes | Notes |
| --- | --- | --- |
| Installation id | `X-AngelFin-Installation` header on every Community API call; `installationId` in telemetry bodies | Random UUID generated locally, persisted at `<DataPath>/angelfin/installation-id.json` (file mode `0600` on Unix) |
| Plugin version | `X-AngelFin-Version` header; `pluginVersion` in telemetry bodies | Assembly informational version, `"unknown"` fallback |
| Activity class | `X-AngelFin-Activity` header (`background` / `user`) | `user` only while a dashboard-initiated Community action (fetch, browse, publish, report) is in flight; `background` for all other plugin traffic |
| Heartbeat | `POST /api/registry/v1/telemetry/heartbeat` | `{ installationId, pluginVersion, telemetryEnabled: true }` — sent at plugin startup and every 24 h when enabled; `jellyfinVersion` included only when available (currently omitted) |
| Filtered playbacks | `POST /api/registry/v1/telemetry/playback` | Batched (≤ 50 events, flushed every 60 s) only for **confirmed** filter matches with a non-empty compiled plan |

Never collected: titles, file paths, usernames, IP addresses, hostnames,
subtitle text, or any identity stored server-side from the request IP. A
missing field is omitted rather than guessed.

### Filtered-playback event payload

```json
{
  "installationId": "<uuid>",
  "pluginVersion": "<version>",
  "events": [
    {
      "sessionKey": "pb_<32 hex>",
      "workTmdbId": 603,
      "filterId": "flt_…",
      "revisionId": "rev_…",
      "mediaType": "movie",
      "reportOnly": false,
      "muteIntervals": 3,
      "skipIntervals": 2,
      "planEntries": 5,
      "startedAt": "2026-12-31T10:00:00.000Z"
    }
  ]
}
```

- `sessionKey` = SHA-256 over session id + Jellyfin item id + session start
  instant, rendered as `pb_` + 32 hex chars (stable per session + item + start,
  ≤ 128 chars, not reversible to any user identifier).
- `workTmdbId` is the TMDB id from the matched filter document (positive int).
- `reportOnly` is true when the session was gated to report-only (unconfirmed
  match or non-enforce mode); these are counted separately from enforced
  playbacks.
- `muteIntervals` / `skipIntervals` / `planEntries` are counts from the compiled
  playback plan (`planEntries = muteIntervals + skipIntervals`).
- `startedAt` is the UTC session-start instant in ISO-8601 (`Z`).
- `filterId` / `revisionId` are omitted when blank.

## Endpoints (Community side)

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `POST /api/registry/v1/telemetry/heartbeat` | anonymous | Installation liveness / version |
| `POST /api/registry/v1/telemetry/playback` | anonymous | Filtered-playback events (1–50 per request) |

Both endpoints are rate-limited server-side and validated against the same
installation-id shape (`^[A-Za-z0-9_-]{8,64}$`).

## Failure modes (fail-open everywhere)

- Installation identity cannot be loaded/created → telemetry is disabled (no
  headers with id, no outbound telemetry calls); startup never fails.
- Telemetry disabled → zero telemetry HTTP requests; events are not queued.
- Network failure / non-2xx → playback events stay queued (bounded, deduped by
  `sessionKey`) for the next flush; the playback path is never affected (the
  hook runs in try/catch through a nullable static slot).
- Registry unreachable → heartbeat silently no-ops; local playback enforcement
  is unaffected.

## Implementation map

- `Telemetry/InstallationIdentity.cs` — persistent random UUID (restricted
  permissions, fail-open).
- `Telemetry/CommunityActivityScope.cs` — `AsyncLocal` scope for the activity
  header; `CommunityActivityScope.User()` wraps dashboard actions in
  `Api/AngelFinCommunityController.cs`.
- `Telemetry/CommunityHeaderHandler.cs` — `DelegatingHandler` attached to every
  plugin→Community `HttpClient` in `Plugin.cs` (drafts, registry, reports,
  telemetry); also `TelemetryVersion.GetPluginVersion()`.
- `Telemetry/FilteredPlaybackReporter.cs` — bounded, deduped queue + 60 s batch
  flusher (`POST .../telemetry/playback`), `FilteredPlaybackEvent` +
  `BuildSessionKey`.
- `Telemetry/TelemetryHeartbeatReporter.cs` — startup + 24 h heartbeat.
- `Execution/PlaybackEnforcementCoordinator.cs` — best-effort `Record(...)`
  hook in `EnsureState` for Confirmed matches with a non-empty plan.
- `Api/AngelFinRuntime.cs` — nullable static reporter slot.
- `Configuration/AngelFinSettingsPage.html` / `.js` — `TelemetryEnabled`
  checkbox + privacy hint (Connection section).
