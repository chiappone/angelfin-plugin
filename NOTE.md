# NOTE: Jellyfin 12.x retarget (2026-11-28)

## Verified
- Jellyfin 12.x renamed the SDK packages from `MediaBrowser.*` to `Jellyfin.*`:
  `Jellyfin.Model`, `Jellyfin.Controller`, `Jellyfin.Common` (plus `Jellyfin.Data`,
  `Jellyfin.Extensions`, `Jellyfin.Naming`). The 12.x line on NuGet runs
  12.0.0 … 12.4.0; the old `MediaBrowser.*` packages stopped in the 10.x line
  (`MediaBrowser.Common` latest is 4.11.0.18-beta, no 12.x releases).
- Target framework: the 12.4.0 packages only ship a `net10.0` dependency group
  (per their nuspec on NuGet), so the repo was retargeted from `net8.0` to
  `net10.0` (.NET SDK 10.0.404).
- Package versions targeted: Jellyfin.Controller / Jellyfin.Model /
  Jellyfin.Common 12.4.0 (matching the user's live jellyfin/jellyfin:12.4 server),
  Microsoft.Extensions.Logging.Abstractions 10.0.14 (version Jellyfin.Model's
  dependency chain requires).
- The C# namespaces were NOT renamed: `MediaBrowser.Common.Plugins`,
  `MediaBrowser.Controller.*`, `MediaBrowser.Model.*` all still resolve against
  the 12.4.0 packages, so `Plugin.cs`, `JellyfinSessionEventSource.cs`,
  `ISessionPlaybackEventProvider.cs` (including `ISessionManager` event
  signatures, `PlaybackProgressEventArgs`, `PlaybackStopEventArgs`,
  `SessionInfo.FullNowPlayingItem`) compiled unchanged.
- `dotnet build`: zero errors, zero warnings. `dotnet test`: 91/91 passed.

## Uncertain (needs verification against a live 12.4 server)
- ~~Plugin manifest/ABI requirements for 12.4~~ → RESOLVED (see below).

## Live load verification (PLG-003, 2026-11-28)
- **The plugin LOADS on the live Jellyfin 12.4.0 server — no manifest fix needed.**
  No `.ab`/`.meta` manifest file is required; DLL + deps.json is sufficient.
- Deployed: Release build of `AngelFin.Plugin` 0.1.0.0 →
  `/config/plugins/AngelFin.Plugin_0.1.0.0/` on system76-pc (compose config
  `~/Projects/MediaServer/configs/jellyfin-config`), container restarted.
- Server log: `Loaded assembly AngelFin.Plugin, Version=0.1.0.0 ... from
  /config/plugins/AngelFin.Plugin_0.1.0.0/AngelFin.Plugin.dll` and
  `Loaded plugin: AngelFin 0.1.0.0`. `GET /Plugins` (MediaBrowser Token header)
  returns `AngelFin 0.1.0.0` (guid `b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10`),
  no malfunctioned marker.
- Test fixture `tests/fixtures/wuthering-heights.json` (52 entries, 22 mute / 30 skip,
  real timestamps exported from the live Angelfin app filter revision
  `cmwza13n00001ph0elmwre2lu`; edition runtimeMs 8,169,301 = the item's actual
  81,693,010,000 ticks — NOT the ~6,300,000 estimated in the ticket) deployed to
  `/config/data/angelfin/filters/` (the plugin's default FilterDirectory) and loaded
  live: `Loaded filter document flt_wh_heights_theatrical (52 entries)`, `1 valid,
  0 quarantined`. Expected warning only (skip coverage 21.7% > 15% threshold).
- Duplicate-folder gotcha avoided: exactly one `AngelFin.Plugin_0.1.0.0` folder in
  the plugins dir; stale folders on that server keep `[✓]` rename artifacts.
- Full dev loop documented in `scripts/README.md` (SSH access uses
  `~/.ssh/chiappone2` + `chiappone@192.168.69.210`; key-only).
- Not yet verified live: actual enforcement during a playback session
  (session event wiring, mute/skip execution) — that is beyond load/ABI.
