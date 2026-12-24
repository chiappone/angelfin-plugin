# Watcher → Plugin cutover runbook (PLG-062, §9)

Live setup: Jellyfin 12.4 container on system76-pc (:8096); Angelfin app
(Next.js, AngelFinApp) with the legacy Node mute-watcher
(`src/lib/mute-watcher.ts`). Since PLG-061 the two never double-execute: the
plugin claims enforced sessions at `GET /AngelFin/claims`, the watcher probes
it (1.5 s timeout, 2 s cache) and stands down for claimed sessions. Probe
failure is fail-open (watcher behaves as before PLG-061), so deployment order
is safe in either direction.

**The watcher only runs when `ANGELFIN_MUTE_WATCHER=1`** (app
`src/instrumentation.ts`); default is OFF. The plugin claims only sessions it
actually enforces (confirmed match + enforce mode); report-only matches never
claim, so a report-only plugin hands enforcement back to a running watcher.

## 0. Preconditions

- [ ] Plugin Active: `curl -s -H 'Authorization: MediaBrowser Token="<key>"' http://localhost:8096/Plugins | jq '.[] | select(.Name=="AngelFin.Plugin")'` → Status Active, expected version.
- [ ] Post-deploy security checks passed: `ANGELFIN_JELLYFIN_API_KEY=... ANGELFIN_IMPORT_CHECK_FILTER_ID=... ANGELFIN_IMPORT_CHECK_REVISION_ID=... python3 scripts/post_deploy_auth_check.py` → `POST-DEPLOY AUTH CHECK: PASS` (no `ROLLBACK TRIGGER`; use a guide already installed at its current approved revision).
- [ ] Server log shows `Loaded plugin: AngelFin.Plugin <ver>`.
- [ ] You have a known-filtered title (confirmed match) for testing.
- [ ] `docker logs jellyfin --since 10m | grep -i angel` is clean of errors.

## 1. Disable the watcher (cutover)

1. Check whether the watcher is currently enabled: in the app's compose/env,
   is `ANGELFIN_MUTE_WATCHER=1` set?
   - If set: remove the variable (or set to `0`) and recreate the app
     container: `docker compose up -d` from `AngelFinApp/`.
   - If not set: the watcher is already off — nothing to do.
2. Confirm: `docker logs <app-container> --since 2m | grep -i watcher` shows
   no poll activity after restart.

## 2. Verify the plugin is enforcing

1. Play the known-filtered title, reaching a filtered interval.
2. Plugin side: `docker logs jellyfin --since 5m | grep -iE "mute|seek|angel"`
   → MUTE/Seek command lines with timestamps from the plugin.
3. Watcher side (must be silent): `docker logs <app-container> --since 5m | grep -iE "mute|seek"` → no enforcement lines.
4. Cross-check single execution: count Mute commands for the session in both
   logs — exactly one executor per interval.
5. Stop playback; confirm the session claim is released:
   `curl -s -H 'Authorization: MediaBrowser Token="<key>"' http://localhost:8096/AngelFin/claims` → `sessions` no longer
   contains the session id (without the Authorization header this URL must return 401).

## 3. Rollback (watcher re-enable)

1. Set `ANGELFIN_MUTE_WATCHER=1` in the app env and recreate the container.
2. If the plugin should stay passive during rollback, switch its mode to
   report-only in the plugin dashboard (per-session preference changes apply
   to NEW sessions — stop and restart the title after changing).
3. Verify: play the filtered title → watcher log shows Mute/Seek; plugin log
   shows no commands (report-only lines only, or nothing if uninstalled).
4. Fail-open note: even with the plugin left in enforce mode, a running
   watcher stands down only while claims exist; with the plugin enforcing,
   rollback step 2 is what actually hands control back.

## 4. Rollback test record

- **2026-12-11, plugin 0.4.14 live, app @ 346747c** — PASSED both directions.
- **Cutover**: watcher disabled (env gate rebuilt into angelfin container, 0
  watcher log lines); user played The Housemaid on Moonfin → plugin resolved
  `mode=enforce`, executed `SKIP: seek → 3428500 ms` (18:29:49); app log
  showed zero mute/seek activity; `/AngelFin/claims` listed exactly the
  playing session. Single executor confirmed.
- **Rollback**: `ANGELFIN_MUTE_WATCHER=1` restored → watcher started and
  stood down while the claim existed (`plugin claims 1 session(s) — standing
  down`). User switched admin to report-only + restarted the title → plugin
  logged `ReportOnly: would have SKIPPED ... (no command executed)` and the
  **watcher became sole executor** (`skipped 3318s–3428s`, `muted @ 3320s`,
  `unmuted @ 3430s`). NOTE (documented limitation): the watcher ignores
  per-user prefs — with it enabled it enforces the app-DB filter for every
  user. Mode flipped back to enforce → plugin resumed enforcement
  (SKIP + command sent, 18:36:04). Zero double-execution in any phase.
- Steady state: `ANGELFIN_MUTE_WATCHER=1` commented out in compose
  (rollback = uncomment + `docker compose up -d`).
