# AngelFin Plugin — Debug Harness (local dev loop)

Full loop: build → deploy to the live Jellyfin 12.4 server (`system76-pc`, docker compose) → restart → verify load.

> **Releasing to users:** bump `<Version>` in `Directory.Build.props` and push to `main`.
> CI (`.github/workflows/release.yml`) builds, tests, cuts the `v<version>` GitHub release
> with `dist/AngelFin_<version>.zip`, and updates the plugin-repository manifest served at
> `https://chiappone.github.io/angelfin-plugin/manifest.json`. The manual loop below is
> only for deploying a local build to the dev server. Packaging helpers:
> `scripts/plugin-repo.py` (`version` / `package` / `manifest`).

## Prerequisites

- .NET 10 SDK: `~/.dotnet/dotnet` (repo TFM is `net10.0`, packages Jellyfin.Controller/Model/Common 12.4.0).
- SSH to the Jellyfin host (key-only, user `chiappone`):
  `ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210`
  (Do NOT use `~/.ssh/remote-access` or the old `chiappone` key — both rotated/decommissioned.)
- On the server, Jellyfin runs from compose at `~/Projects/MediaServer/compose.yml`
  (container `jellyfin`, image `jellyfin/jellyfin:12.4`), with config volume
  `~/Projects/MediaServer/configs/jellyfin-config:/config`.
  Inside the container that is `/config`, so server paths map:
  | Server (host) | Container |
  |---|---|
  | `~/Projects/MediaServer/configs/jellyfin-config/plugins` | `/config/plugins` |
  | `~/Projects/MediaServer/configs/jellyfin-config/data/angelfin/filters` | `/config/data/angelfin/filters` (plugin's default FilterDirectory) |

## 1. Build + test

```bash
cd ~/Projects/AngelFin/angelfin-plugin
~/.dotnet/dotnet test tests/AngelFin.Plugin.Tests
~/.dotnet/dotnet build src/AngelFin.Plugin -c Release
# artifacts: src/AngelFin.Plugin/bin/Release/net10.0/{AngelFin.Plugin.dll,AngelFin.Plugin.deps.json,AngelFin.Plugin.pdb}
```

Jellyfin supplies the Jellyfin.* framework assemblies itself, so only the three files
above need deploying (no Jellyfin.Controller/Model DLLs).

## 2. Deploy

```bash
BIN=src/AngelFin.Plugin/bin/Release/net10.0
ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210 \
  'mkdir -p ~/Projects/MediaServer/configs/jellyfin-config/plugins/AngelFin.Plugin_0.1.0.0'
scp -i ~/.ssh/chiappone2 $BIN/AngelFin.Plugin.dll $BIN/AngelFin.Plugin.deps.json $BIN/AngelFin.Plugin.pdb \
  chiappone@192.168.69.210:~/Projects/MediaServer/configs/jellyfin-config/plugins/AngelFin.Plugin_0.1.0.0/
```

**Duplicate-folder gotcha:** Jellyfin never deletes stale plugin folders — it renames
them with a `[✓]` suffix (see `LogoSwap [✓]_1.6.0.0` on this server). Before deploying a
new build, remove any previous `AngelFin*` folder yourself so exactly ONE AngelFin
folder lands in the plugins dir:

```bash
ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210 \
  'ls ~/Projects/MediaServer/configs/jellyfin-config/plugins/ | grep -i angel'
# if a stale one exists and you are replacing it:
ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210 \
  'rm -rf ~/Projects/MediaServer/configs/jellyfin-config/plugins/AngelFin.Plugin_0.1.0.0'
```

Bump the folder name to match the assembly version you built (`Directory.Build.props` `<Version>`).

## 3. Restart + verify

```bash
ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210 'sudo -n docker restart jellyfin'
sleep 25
ssh -i ~/.ssh/chiappone2 chiappone@192.168.69.210 \
  "docker logs jellyfin --since 3m 2>&1 | grep -iE 'angel|malfunction'"
```

Expected on success (verified 2026-11-28 on the live 12.4 server):

```
PluginManager: Loaded assembly AngelFin.Plugin, Version=0.1.0.0 ... from /config/plugins/AngelFin.Plugin_0.1.0.0/AngelFin.Plugin.dll
AngelFinPlugin: AngelFin plugin initialized. ...
PluginManager: Loaded plugin: AngelFin 0.1.0.0
```

Cross-check via API (Jellyfin 12 auth header — bare `X-Emby-Token` gets 401):

```bash
KEY=<api key from Angelfin app DB>
curl -s -H "Authorization: MediaBrowser Token=\"$KEY\"" http://100.106.30.210:8096/Plugins \
  | python3 -c "import json,sys; [print(p['Name'],p['Version'],p.get('Id')) for p in json.load(sys.stdin)]"
# expect: AngelFin 0.1.0.0 b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10  (and no 'malfunctioned' marker)
```

## 4. Filter fixtures

The plugin loads filter documents from `/config/data/angelfin/filters/` (host:
`~/Projects/MediaServer/configs/jellyfin-config/data/angelfin/filters/`). The test
fixture `tests/fixtures/wuthering-heights.json` deploys there too:

```bash
scp -i ~/.ssh/chiappone2 tests/fixtures/wuthering-heights.json \
  chiappone@192.168.69.210:~/Projects/MediaServer/configs/jellyfin-config/data/angelfin/filters/
```

Expected load line (verified live):

```
AngelFinPlugin: Loaded filter document flt_wh_heights_theatrical (revision null, 52 entries) ...
AngelFinPlugin: AngelFin filters loaded: 1 valid, 0 quarantined
```

A warning `cumulative skip coverage 21.7 % exceeds warning threshold 15 %` is expected
for this fixture (real 10s-sweep data, dense skips) — it is a warning, not a rejection.

## Post-deploy security checks (required after the auth-hardening release)

Immediately after deploying the plugin, run:

```bash
export ANGELFIN_JELLYFIN_API_KEY="$(cat ~/.config/angelfin/jellyfin-api-key)"
export ANGELFIN_IMPORT_CHECK_FILTER_ID="<guide already installed at its current approved revision>"
# optional: export ANGELFIN_IMPORT_CHECK_REVISION_ID="rev_..."  # assert same-installed revision
python3 scripts/post_deploy_auth_check.py
```

Create the API key in Jellyfin Dashboard → Advanced → API Keys (API keys are
administrators in Jellyfin 12.4). Store it in an owner-only 0600 file outside
the repo/scripts and export it as an environment variable; never put it in a
script, URL, log, CLI argument or page markup. The check runs **all anonymous
GETs first** and aborts before any POST on the first non-401; anonymous POSTs
are limited to inputs that are provably harmless even if authorization failed
(no anonymous POST to `generation-config`; upgraded POST coverage lives in the
disposable rehearsal). The one import call must use a guide already installed at
its current approved revision so it writes nothing new. Any failure prints
`ROLLBACK TRIGGER:` and exits 2 — roll back the plugin binary immediately.
The nightly/import scripts must send the same Authorization header BEFORE the
plugin is deployed (the old plugin ignores it; scripts keep working on
rollback). The mute watcher must stay off until the claims check passes.

## If the server rejects the DLL (ABI/manifest error)

Watch for `PluginManager` errors mentioning the plugin being marked malfunctioned
(folder renamed with `[✓]`). Consult the 12.x conventions in
`jellyfin/jellyfin-plugin-template` (branch `master` targets 10.11.x/12.x), fix the
manifest/packages, redeploy per §2, and record what was wrong in NOTE.md.
