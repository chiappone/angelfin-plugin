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
- Plugin manifest/ABI requirements for 12.4: this repo has no `.ab`/`.meta`
  manifest file (the plugin DLL is loaded by guid via `PluginGuid` in
  `Plugin.cs`, unchanged). We could not verify whether Jellyfin 12.4 requires a
  newer `Jellyfin.Plugin.Abstractions` ABI marker, an updated `abfVersion`
  constant, or packaging changes in the built artifact without installing the
  plugin on a live server. If the server rejects the plugin DLL on load, check
  Jellyfin 12.x plugin template (jellyfin/jellyfin-plugin-template on the 12.x
  branch) for the required manifest/package layout.
