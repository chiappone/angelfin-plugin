# AngelFin for Jellyfin

**Community-powered content filtering for media you own.** AngelFin is a Jellyfin server plugin that uses timestamped filters to **mute dialogue** or **skip scenes** during playback, without modifying or re-encoding your media files.

[Website](https://angelfin.app) · [Architecture](https://github.com/chiappone/angelfin-plugin/blob/main/docs/ARCHITECTURE-v2.md) · [Development backlog](https://github.com/chiappone/angelfin-plugin/blob/main/docs/BACKLOG-plugin.md) · [Issues](https://github.com/chiappone/angelfin-plugin/issues)

> **Development status:** AngelFin is under active development and is **not yet a general-purpose, officially distributed Jellyfin plugin**. It can be installed from the project's own plugin repository (see [Install from the plugin repository](#install-from-the-plugin-repository)), but it is not in the official Jellyfin catalog. Playback has been validated primarily with Moonfin; support and timing accuracy vary by client. Don't assume every scene or category has been analyzed or that filtering is infallible.

## How it works

1. **Find a filter.** AngelFin matches a movie in your Jellyfin library to an edition-compatible filter, either from local data or the AngelFin Community registry.
2. **Choose what to filter.** Set per-user categories, severity thresholds, and whether a category should be muted, skipped, or ignored.
3. **Watch normally.** During playback, the plugin coordinates Jellyfin mute/unmute and seek commands at the filter's timestamps. No media file is changed.
4. **Improve coverage.** Generate filter drafts from local subtitles and optional AI/Trickplay analysis, then contribute filter metadata to the Community workflow.

The **Jellyfin plugin** handles local playback, matching, caching, preferences, and generation. **[AngelFin Community](https://angelfin.app)** is the shared catalog and review/editing interface; it does not host your movies, subtitles, or Trickplay frames.

## Features

| Area | What AngelFin provides |
| --- | --- |
| Playback filtering | Mute dialogue or skip scenes based on timestamped filter entries; overlapping segments and configurable scene clustering are handled by the playback planner. |
| User control | Per-user enforcement/report-only mode, category switches, severity floors, and action overrides. |
| Edition-aware matching | Jellyfin TMDB/IMDb IDs and runtime checks help avoid applying timestamps to a different cut. Unconfirmed editions require explicit acceptance before enforcement. |
| Visibility | Per-category coverage, matching/binding status, and a recent activity log so filtering isn't mistaken for a guarantee. |
| Safety | Timestamp validation, quarantine for invalid filters, runtime-clamped padding, and cumulative skip/mute caps. |
| Offline resilience | Locally cached filter revisions can remain available when Community is unreachable; active sessions do not switch revisions mid-playback. |
| Local generation | A serialized Jellyfin task pipeline with subtitle acquisition, wordlist classification, optional configured LLM/vision stages, restart recovery, and draft validation. |
| Community integration | Registry lookup and metadata-only publication/review workflows, evolving alongside the Community service. |

**Default filtering behavior:** language/profanity and sexual dialogue are candidates for muting; visual content such as nudity or graphic scenes is generally a candidate for skipping. Actual behavior depends on the selected filter, its coverage, your preferences, and client capabilities. A filter's `complete` coverage label describes its analysis scope, **not a guarantee** that nothing was missed.

## Current status

The initial playback proof of concept and the generation gate have passed documented checks, including playback during generation and recovery after a Jellyfin restart. The C# generation pipeline and dashboard controls exist, but public distribution, broader client compatibility, and the full Community publication/review experience remain works in progress.

- [Playback gate review](https://github.com/chiappone/angelfin-plugin/blob/main/docs/GATE-REVIEW-PHASE1.md)
- [Generation gate review](https://github.com/chiappone/angelfin-plugin/blob/main/docs/GATE-REVIEW-GENERATION.md)
- [Architecture and roadmap](https://github.com/chiappone/angelfin-plugin/blob/main/docs/ARCHITECTURE-v2.md)
- [Open development tasks](https://github.com/chiappone/angelfin-plugin/issues)

## Install from the plugin repository

Requires **Jellyfin 12.4** (plugin ABI `12.4.0.0`, .NET 10).

1. In the Jellyfin dashboard open **Plugins → Repositories**, click **+**, and add:

   | Repository name | Repository URL |
   | --- | --- |
   | `AngelFin` | `https://chiappone.github.io/angelfin-plugin/manifest.json` |

2. Open **Plugins → Catalog**, find **AngelFin** (category *General*), and click **Install**.
3. Restart Jellyfin when prompted.
4. Open **Dashboard → Plugins → AngelFin** and configure **AngelFin Settings → Connection**
   (the Community registry is the built-in production app — enter a device token; the page
   walks through Community sign-up and token creation; generation stays locked until the
   connection test passes).

Updates arrive through the same repository. To install manually instead, download the zip from the [Releases page](https://github.com/chiappone/angelfin-plugin/releases) and extract it into Jellyfin's `plugins/` directory (one folder per version), then restart.

## Getting started (development build)

**Requirements:** .NET **10 SDK** and a compatible **Jellyfin 12.4** development/test server. The project targets `net10.0` and Jellyfin 12.4.0 packages. This is the source-build workflow; for a packaged install use the plugin repository above.

```bash
git clone https://github.com/chiappone/angelfin-plugin.git
cd angelfin-plugin

dotnet restore
dotnet build AngelFin.Plugin.sln -c Release
dotnet test AngelFin.Plugin.sln -c Release
```

After building, the plugin artifacts are under:

```text
src/AngelFin.Plugin/bin/Release/net10.0/
```

For a test Jellyfin instance:

1. Stop Jellyfin and create **one** versioned AngelFin plugin folder inside its plugin directory (often `/config/plugins/` in Docker). Match the folder version to the assembly version in `Directory.Build.props`.
2. Copy `AngelFin.Plugin.dll` and `AngelFin.Plugin.deps.json` from the Release output into that folder. A PDB is optional for debugging. Do not copy the Jellyfin framework assemblies.
3. Start Jellyfin and confirm that **AngelFin** loads successfully in the server logs/plugin list.
4. Open the AngelFin settings/dashboard in Jellyfin, configure your local filter source or Community connection as appropriate, and test with **report-only** mode first.

The repository's [development deployment guide](https://github.com/chiappone/angelfin-plugin/blob/main/scripts/README.md) documents a specific maintainer test environment; its hostnames, paths, and version examples are **not** general installation defaults.

### Releasing (maintainers)

`plugin.json` holds the plugin identity (guid, name, description, owner, category, `targetAbi`, repository, logo `imageUrl`) and `Directory.Build.props` `<Version>` is the release version. Pushing a version bump to `main` runs `.github/workflows/release.yml`: build + tests, package `dist/AngelFin_<version>.zip` (DLL + deps.json + `icon.png` + `meta.json`), create the `v<version>` GitHub release with the zip attached, and upsert the version into `manifest.json` on the `gh-pages` branch — the file served at the repository URL above. Commits that do not bump the version still run the build/test gate but cut no release.

The plugin logo (`assets/icon.png`, 256×256 PNG rendered from the site favicon) ships inside the zip with `meta.json` `imagePath: "icon.png"` (Jellyfin serves it at `/Plugins/{id}/{version}/Image` once installed) and is published next to the manifest on the same Pages site for the manifest entry's `imageUrl` (shown in the catalog and used as the download source).

The packaging steps are available locally:

```bash
python3 scripts/plugin-repo.py package --changelog "what changed"
python3 scripts/plugin-repo.py manifest --manifest manifest.json --package-json dist/package.json
```

## Using AngelFin

### Dashboard and preferences

Navigate to **Jellyfin Dashboard → Plugins → AngelFin** (the exact menu entry can vary by build), or open `/AngelFin` on your Jellyfin server.

| View | Purpose |
| --- | --- |
| Filters | Inspect loaded filters, edition matches, and coverage by category. |
| Bindings | Review and accept/reject uncertain edition matches. |
| Preferences | Choose per-user filtering modes, categories, and severity/action rules. |
| Activity | Review recent mute/skip decisions to investigate unexpected playback behavior. |
| Generate Filters | Search for a movie in your library, explicitly queue generation, and inspect job progress. |

Generation is **user-initiated** from the movie picker; playback itself does not automatically enqueue a generation job. Generation options include a wordlist-only path and optional AI stages using a configured endpoint. **Current generation configuration requires a Community registry connection and publish-scoped token** under the latest architecture; do not assume an AI endpoint or hosted inference is provided by the plugin.

### Playback and compatibility

- **Moonfin is the initial validation target.** Other Jellyfin clients, audio passthrough, and multi-client scenarios need further compatibility checks before broad support claims.
- Mute/unmute and seek behavior depend on Jellyfin client commands and timely position reports. Small timing inaccuracies are possible.
- In report-only mode, AngelFin records planned actions without issuing playback commands.
- If an edition or audio-language match cannot be trusted, relevant enforcement may be withheld rather than risking the wrong timestamps.

## Architecture at a glance

```text
                      AngelFin Community
                   Filter registry + reviews
                      (metadata only)
                             |
                         HTTPS API
                             |
   Your Jellyfin server      v
   +------------------------------------------------+
   | AngelFin Plugin                               |
   | Library discovery + edition matching           |
   | Filter cache + per-user preferences             |
   | Playback planner + mute/skip coordinator        |
   | Generation jobs (subtitles / wordlist / AI*)    |
   +------------------------------------------------+
             |                        |
      Jellyfin clients          Local media metadata
       (playback APIs)          subtitles + Trickplay

   * Optional configured local or external LLM endpoint
```

The generation pipeline runs **inside the plugin**, not in a separate Studio service. The hosted Community is intended for discovery, sharing, reviews, and timeline editing—not media storage or playback execution. See the [architecture specification](https://github.com/chiappone/angelfin-plugin/blob/main/docs/ARCHITECTURE-v2.md) for schema, privacy, and trust boundaries.

## Repository layout

```text
src/AngelFin.Plugin/
  Api/             Dashboard and Community/generation endpoints
  Configuration/   Plugin settings
  Discovery/       Jellyfin library inventory
  Enforcement/     Modes, caps, coverage, activity
  Execution/       Playback commands and coordinator
  Filters/         Filter documents and validation
  Generation/      Pipeline, subtitles, configuration, job runner
  Matching/        Media identity and edition bindings
  Planning/        Segment planning and clustering
  Playback/        Playback clock
  Preferences/     Per-user settings
  Registry/        Community client and filter cache
  Scheduling/      Jellyfin scheduled tasks
  Security/        Token handling
  Session/         Playback-session events
tests/              Automated tests and fixtures
docs/               Specs, backlog, gate evidence
scripts/            Maintainer deployment/debug notes + plugin-repo.py packaging/manifest tool
assets/icon.png     Plugin logo shipped in the zip (meta.json imagePath) + published as manifest imageUrl
plugin.json         Plugin identity for package metadata + Jellyfin repository manifest
.github/workflows/  Release CI (build, test, package, GitHub release, manifest gh-pages)
```

## Contributing

Issues, test reports, client compatibility results, and documentation improvements are welcome. Please [open an issue](https://github.com/chiappone/angelfin-plugin/issues) before larger changes so the implementation can stay aligned with the [architecture](https://github.com/chiappone/angelfin-plugin/blob/main/docs/ARCHITECTURE-v2.md). When reporting a playback problem, include the Jellyfin/client versions, the action (mute or skip), and relevant **redacted** activity/log details—never API tokens or private media.

## License

Plugin source code is licensed under the [MIT License](https://github.com/chiappone/angelfin-plugin/blob/main/LICENSE). Community-contributed filter metadata may have its **own license and provenance**; the code license does not automatically cover every published filter.
