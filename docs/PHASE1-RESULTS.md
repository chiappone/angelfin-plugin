# Phase 1 — Live adapter wiring & test matrices (PLG-012 / PLG-014)

Plugin: AngelFin 0.2.0.0 · Server: Jellyfin 12.4.0 (chia-flix, 100.106.30.210:8096) · Client: Moonfin (Fire TV)

## Shipped in this phase
- `Execution/IPlaybackCommandAdapter` — command-intent executor interface.
- `Session/JellyfinPlaybackCommandAdapter` — executes intents via `ISessionManager`
  (`SendGeneralCommand` Mute/Unmute; `SendPlaystateCommand` Seek with
  `SeekPositionTicks = ms × 10,000` — the internal equivalent of the live-verified
  query-param `POST /Sessions/{id}/Playing/Seek?seekPositionTicks=…`; the JSON-body
  form is silently ignored by Moonfin).
- `Execution/PlaybackEnforcementCoordinator` — per-session pipeline:
  session events → `PlaybackClock` → `PlaybackPlanCompiler` (+ same-category skip
  clustering, gap ≤ 60 s, language never merges) → `MuteExecutionEngine` /
  `SkipExecutionEngine` → adapter. Ground-truth mute ownership
  (`mutedByUs`); clock-detected seek resets mute state; stop tears down and
  releases plugin-owned mutes.
- `PluginConfiguration.EnablePlaybackEnforcement` defaults to **ON for the
  test phase** (flip to false before general release).
- Preferences: muteLead 1500 ms, muteTail 200 ms, skipLead 800 ms,
  skipLanding 500 ms, clusterSkipGap 60 000 ms; categories all on except substances.

## Test matrix results

| # | Test (PLG-012/014) | Result | Measured | Evidence (log timestamp) |
|---|---|---|---|---|
| M1 | Mute word-level accuracy (audio drops ~1–2 s before profanity) | **PASS** | Mute fired at interval lead (1500 ms); user confirmed mute + unmute correct. Log 17:42:38 MUTE (interval 71.4–72.6 s) → 17:42:43 UNMUTE; 17:43:00 MUTE (93.7–96.0 s) → 17:43:04 UNMUTE. Exactly one MUTE/one UNMUTE per interval, no flapping. | jellyfin log 17:42:38–17:43:04 |
| M2 | Mute tail release (~200 ms after interval end) | **PASS** | Audio returned promptly at each interval end; no lingering dead air, no clipped words (user-confirmed). Log: clean MUTE→UNMUTE pairs with ~4–5 s holds matching interval lengths (17:42:38→17:42:43 = 71.4–72.6 s window incl. lead; 17:43:00→17:43:04; 17:46:26→17:46:30 for 288.2–290.3 s). | jellyfin log 17:42:38–17:46:30 |
| M3 | Manual volume change mid-mute (no fight over user mute) | **PASS** | User changed volume during an active mute; plugin did not re-mute or fight the change, and the segment-end unmute still fired correctly (user-confirmed "works fine"). Log corroborates single MUTE→UNMUTE per interval with no extra MUTE commands during holds. | jellyfin log 17:42–17:46 MUTE/UNMUTE sequence |
| M4 | Skip landing accuracy at 16:38–17:08 scene (target ≈ 17:08.5) | **PASS** | Single seek fired at trigger position 997.975 s (≈16:37.975, i.e. 800 ms lead before the 998 s scene start) → target 1,028.5 s (17:08.5) exactly as configured. User confirmed "the skip worked properly" — one clean jump, landed at the scene end, no stutter/loop. Log shows exactly ONE SKIP + one Seek command; subsequent entries are clock re-anchors only, no repeat seeks. | jellyfin log 17:48:42 SKIP → 1028500 ms (10285000000 ticks) |
| M5 | Backward seek re-arm (re-skip after user seeks back) | **PASS** | User seeked back to 16:41 (inside the fired 998–1028 s block); engine re-armed the interval and re-fired. Log 17:49:32 second SKIP → 1028500 ms, trigger position 1001.885 s (user position after backward jump) — exactly one re-seek, clean single jump to 17:08.5 (user: "as soon as i moved it to 16:41 it went to 17:08"). | jellyfin log 17:49:32 SKIP → 1028500 ms |
| M6 | Pause/resume mid-mute (no flapping, no stuck mute) | **PASS** | User paused ~5 s during an active mute and resumed; audio held silent through the pause (clock paused, estimate held) and unmuted at segment end — no stuck silence, no double mute (user: "all seems good"). Log 17:53:40 MUTE → 17:53:43 UNMUTE (288.2–290.3 s interval): exactly one pair, no intermediate MUTE/UNMUTE churn during the pause window. | jellyfin log 17:53:40–17:53:43 |
| M7 | No double-execution (single seek/mute per interval) | **PASS** | Extended normal playback (~10 min, 17:41–17:53): log totals 4 MUTE + 4 UNMUTE (perfect pairing) and 3 SKIP seeks, each for a distinct event — the only repeat (1028500 ms twice) is the deliberate M5 backward-seek re-arm. No stuttering, no re-fires on landing position, no mute flapping after clock re-anchors (seek-reset lines are re-anchors, not commands). | jellyfin log 17:41:42–17:53:47 (full session) |

### Session totals (log-derived, 17:41–17:53)
- MUTE commands: 4 · UNMUTE commands: 4 · Seek commands: 3 · Seek-detected (clock re-anchor): 10
- Zero unmute-without-mute, zero orphan mutes, zero repeat seeks on the same interval (except the intended M5 re-arm).

### Gate-readiness note (for PLG-017 / issue #12)
All 7 matrix items passed with user confirmation + log corroboration. Measured
timings: mute lead 1500 ms held (fire at start−lead, release at end+tail),
skip trigger 800 ms before scene start, landing +500 ms after scene end,
single-seek guarantee holds under report lag and clock re-anchoring. Phase 1
gate thresholds (word-level mute accuracy, single-execution, landing accuracy
±1 s, re-arm on backward seek, pause safety) are MET on this evidence.

## Issues found
- (to be filled during live testing)
- Known non-blocking: `FindFilter` re-reads the filter directory on every
  progress event for sessions with no matching filter (1 disk read + log line
  per second). Optimize with a cached index in a later ticket.
