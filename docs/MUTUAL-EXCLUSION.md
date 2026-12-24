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
  Authorization: MediaBrowser Token="<Jellyfin API key or administrator token>"
  → { "plugin": "AngelFin", "claimSessions": true,
      "sessions": [ { "sessionId": "...", "claimedAtUtc": "..." } ] }
  ```

  The endpoint requires Jellyfin's `RequiresElevation` (administrator) policy.
  A Jellyfin API key satisfies it: in Jellyfin 12.4 API-key auth sets
  `IsApiKey=true` and `CustomAuthenticationHandler` maps that to
  `ClaimTypes.Role = Administrator`, which is exactly what the policy requires.
  No app change is needed because the watcher already sends its configured
  Jellyfin API-key Authorization header; it must NOT use a normal user token
  (403 → fail-open "no claims known").

- The claim is released on session teardown (stop/session end/plugin unload).
- The claim is published only when the plugin config `ClaimSessions = true`
  (default). Claims are also mirrored to `<data>/angelfin/claims.json`.
- Sessions with an **unconfirmed** match (report-only) are NEVER claimed —
  the plugin sends no commands there, so the watcher may act.

**Watcher side (stand-down):**

- Before acting on any session, the watcher probes `GET /AngelFin/claims`
  (1.5 s timeout, result cached 2 s) with
  `Authorization: MediaBrowser Token="<its Jellyfin API key>"` (already sent by
  `getClaimedSessions`; the watcher talks to Jellyfin directly over Tailscale,
  not through the public hostname).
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

## End-to-end flow

1. Playback starts; the plugin's `PlaybackEnforcementCoordinator` resolves the
   playing item against filter documents (PLG-020/021) and accepted bindings
   (PLG-022).
2. **Confirmed match + enforce mode** → the coordinator sends the mute/skip
   plan AND calls `SessionClaimRegistry.Claim(sessionId)` (coordinator line:
   "PLG-061: while we own (enforce) this session, the Node mute-watcher must
   stand down"). Report-only matches never claim.
3. `AngelFinClaimsController` serves `GET /AngelFin/claims` from
   `SessionClaimRegistry.Shared` under the `RequiresElevation` administrator
   policy (read-only session ids + timestamps; no longer anonymous). Claims are
   also mirrored to `<Jellyfin data>/angelfin/claims.json`.
4. The app watcher (AngelFinApp `src/lib/mute-watcher.ts`, `getClaimedSessions`,
   app commit 38c0c87) probes the endpoint every poll cycle (1.5 s timeout,
   2 s cache), builds a `Set<string>` of `sessions[].sessionId`, and skips all
   Mute/Unmute/Seek for claimed sessions — releasing any mute it had issued
   itself first.
5. On session teardown / stop / plugin unload the coordinator calls
   `Release`/`ReleaseAll`, the claim disappears from the payload, and the
   watcher resumes enforcement for that session if it still qualifies.

**Probe failure / rollback semantics (fail-open):** if the claims endpoint
returns non-200 (404 on an older plugin build, or 401/403 when the watcher's
Jellyfin API key is missing/revoked/not admin), times out, or is unreachable,
the watcher treats it as "no claims known" and behaves exactly as before
PLG-061. Consequences:

- Deploy order is safe in both directions (plugin first or watcher first).
- **Credential requirement:** after the security hardening, the watcher MUST
  use a valid Jellyfin API key (or administrator token) whose header is
  `Authorization: MediaBrowser Token="<key>"`; a normal user token gets 403 and
  degrades to fail-open double-enforcement. Verify with the header before
  enabling the watcher (which is currently disabled). The key comes from the
  app's existing Jellyfin API-key setting, over Tailscale direct to Jellyfin.
- **Rollback path:** disabling the plugin's enforcement (or the
  `ClaimSessions=false` config) empties `sessions` and sets `claimSessions:
  false`; the watcher automatically re-enables itself with no app change.
  Removing/uninstalling the plugin yields a 404 → same effect.
- The only unsafe window is a **silent partial failure** where the plugin is
  enforcing but the endpoint is unreachable (e.g. reverse-proxy blocks the
  path) — the watcher would then double-enforce. During cutover, verify the
  endpoint responds from the app host before enabling plugin enforcement.

## PLG-062 cutover runbook (stub — fill in during PLG-062)

Steps to retire the app watcher once the plugin is proven on the live server:

1. **Preconditions:** plugin deployed and enforcing on live Jellyfin;
   `curl -s -H 'Authorization: MediaBrowser Token="<key>"' http://<jellyfin>:8096/AngelFin/claims` returns 200 from the app host (without the header it must return 401);
   single-execution verified (see below).
2. **Cutover:** stop the watcher on the app host (systemd service / process
   supervisor for AngelFinApp) — do not change the plugin config. The plugin
   is now the sole executor.
3. **Flag/rollback path:** restart the watcher to re-enable it (it stands down
   only for claimed sessions); to force the watcher back as sole executor,
   set the plugin's `ClaimSessions=false` (or `EnforcementMode=report-only`)
   and restart Jellyfin — claims are never published, the watcher takes over
   immediately. Full rollback = disable plugin enforcement, keep watcher.
4. **Verification during cutover:** exactly one of
   - watcher log: `[mute-watcher] plugin claims N session(s) — standing down (PLG-061)`
   - Jellyfin log: `AngelFin enforcing plan for session ...` / `AngelFin MUTE: ...`
   appears per enforced interval — never both firing for the same session.

## Live verification (REMAINING — must be run by the lead)

Both sides are committed/deployed code-wise, but single-execution has **not**
been observed on the live server yet:

1. `ssh chiappone@192.168.69.210`
2. `docker logs jellyfin 2>&1 | grep -i AngelFin | tail -50` — start playback
   of a confirmed-match item first; expect
   `AngelFin session claims ENABLED (watcher mutual exclusion, PLG-061)` and
   `AngelFin enforcing plan for session <id>` / `AngelFin MUTE:` lines.
3. On the app host, check the watcher log for
   `[mute-watcher] plugin claims N session(s) — standing down (PLG-061)` for
   the same `<id>` — its presence proves stand-down; its absence while the
   plugin enforces is the failure to investigate.
4. Cross-check that for each enforced interval exactly ONE executor fired:
   a plugin `AngelFin MUTE:` line with no watcher mute/unmute lines for the
   same session id at the same timestamp.
5. Rollback probe: stop Jellyfin (or `curl` a blocked path) and confirm the
   watcher log resumes its legacy mute lines (fail-open path).

## Verification

- Plugin unit tests: `CoordinatorEditionMatchTests` (claim on enforce, release
  on teardown, no claim on report-only), `SessionClaimRegistryTests`.
- Live: `curl -H 'Authorization: MediaBrowser Token="<key>"' http://<jellyfin>/AngelFin/claims` shows claimed sessions during
  playback of a confirmed-match item; without credentials/authorization the same URL returns 401; the watcher logs
  `plugin claims N session(s) — standing down (PLG-061)`.
