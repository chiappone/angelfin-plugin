# Watcher/Plugin Mutual Exclusion (PLG-061)

Two enforcement engines can act on the same Jellyfin session:

1. **AngelFin Jellyfin plugin** (C#, runs inside Jellyfin) — mutes/skips when a
   filter document **confirmed-matches** the playing item (TMDB id + runtime
   ±60s, PLG-020/021) or a user-accepted binding exists (PLG-022).
2. **Angelfin app Node mute-watcher** (`AngelFinApp/src/lib/mute-watcher.ts`)
   — polls `/Sessions` every 300 ms and fires Mute/Unmute/Seek from the app DB.

Double execution (two mutes, competing seeks) must never happen. The contract
below makes the plugin the owner whenever it is actively enforcing.

## The contract

**Plugin side (owner marker):**

- When the plugin starts enforcing a session (confirmed match or accepted
  binding, global mode `enforce`), it **claims** the session id in
  `SessionClaimRegistry` and publishes it at:

  ```
  GET /AngelFin/claims
  → { "plugin": "AngelFin", "claimSessions": true,
      "sessions": [ { "sessionId": "...", "claimedAtUtc": "..." } ] }
  ```

- The claim is released on session teardown (stop/session end/plugin unload).
- The claim is published only when the plugin config `ClaimSessions = true`
  (default). Claims are also mirrored to `<data>/angelfin/claims.json`.
- Sessions with an **unconfirmed** match (report-only) are NEVER claimed —
  the plugin sends no commands there, so the watcher may act.

**Watcher side (stand-down):**

- Before acting on any session, the watcher probes `GET /AngelFin/claims`
  (1.5 s timeout, result cached 2 s).
- If the session id appears in `sessions`, the watcher sends **no** Mute,
  Unmute, or Seek for it. If the watcher had issued a mute before the claim
  appeared, it releases it once and then stands down.
- If the endpoint is absent (404 — older plugin build) or unreachable, the
  watcher proceeds with legacy behavior. This makes deployment order safe:
  deploy the plugin first, then the watcher (or vice versa); a failed probe
  degrades to today's behavior rather than breaking either side.

## Safety properties

- The plugin claims only sessions where it will actually send commands
  (confirmed match + enforce mode). Report-only matches never claim.
- The plugin's own report-only mode (`EnforcementMode=report-only`) also never
  claims — the watcher remains the sole actor then.
- Probe failure never blocks the watcher (fail-open), matching the plugin's
  contract that a missing claims endpoint means "not claiming".

## Verification

- Plugin unit tests: `CoordinatorEditionMatchTests` (claim on enforce, release
  on teardown, no claim on report-only), `SessionClaimRegistryTests`.
- Live: `curl http://<jellyfin>/AngelFin/claims` shows claimed sessions during
  playback of a confirmed-match item; the watcher logs
  `plugin claims N session(s) — standing down (PLG-061)`.
