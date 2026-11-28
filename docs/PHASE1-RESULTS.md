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
| M1 | Mute word-level accuracy (audio drops ~1–2 s before profanity) | pending | — | — |
| M2 | Mute tail release (~200 ms after interval end) | pending | — | — |
| M3 | Manual volume change mid-mute (no fight over user mute) | pending | — | — |
| M4 | Skip landing accuracy at 16:38–17:08 scene (target ≈ 17:08.5) | pending | — | — |
| M5 | Backward seek re-arm (re-skip after user seeks back) | pending | — | — |
| M6 | Pause/resume mid-mute (no flapping, no stuck mute) | pending | — | — |
| M7 | No double-execution (single seek/mute per interval) | pending | — | — |

## Issues found
- (to be filled during live testing)
- Known non-blocking: `FindFilter` re-reads the filter directory on every
  progress event for sessions with no matching filter (1 disk read + log line
  per second). Optimize with a cached index in a later ticket.
