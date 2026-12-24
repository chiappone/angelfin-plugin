#!/usr/bin/env python3
"""Post-deploy live checks for the /AngelFin/* authorization hardening.

Run this IMMEDIATELY after deploying the plugin (and BEFORE relying on nightly
scripts or enabling the mute watcher):

    export ANGELFIN_JF_BASE="http://localhost:8096"       # optional; set to your Jellyfin base URL
    export ANGELFIN_JELLYFIN_API_KEY="$(cat ~/.config/angelfin/jellyfin-api-key)"
    export ANGELFIN_IMPORT_CHECK_FILTER_ID="<guide already installed at its current approved revision>"
    # optional: assert the imported revision is the one already installed
    export ANGELFIN_IMPORT_CHECK_REVISION_ID="rev_..."
    python3 scripts/post_deploy_auth_check.py

The API key must be a Jellyfin API key (Jellyfin Dashboard -> Advanced -> API
Keys), stored in an owner-only 0600 file outside the repo/scripts and exported
as an environment variable. The token is never printed, never placed in a URL,
and every error body is scrubbed of the token before logging.

SAFETY ORDER: all anonymous GET checks run first; any failure aborts before a
single POST is sent. Anonymous POSTs are limited to the short list below whose
handlers return an input-validation error BEFORE touching settings, filters,
prefs, jobs, bindings or the network if authorization were missing. The live
script never sends an anonymous POST to /AngelFin/generation-config (an empty
save could rewrite real settings if auth failed); that route is exercised only
in the disposable rehearsal, not live.

ROLLBACK TRIGGER (exit code 2):
  * any /AngelFin/* route answers without sign-in (expected 401), or
  * a harmless anonymous POST is not refused (expected 401), or
  * the settings/dashboard/generate pages stop working for an administrator, or
  * the one Community import call (VidAngel nightly path) fails or returns a
    revision other than the already-installed one.
Roll back the plugin binary immediately if any trigger fires. Nightly scripts
that already send the Authorization header keep working against the old plugin
(it ignores the header).
"""
from __future__ import annotations

import json
import html as html_lib
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("ANGELFIN_JF_BASE", "http://localhost:8096").rstrip("/")
KEY = os.environ.get("ANGELFIN_JELLYFIN_API_KEY", "")
IMPORT_FILTER_ID = os.environ.get("ANGELFIN_IMPORT_CHECK_FILTER_ID", "").strip()
IMPORT_REVISION_ID = os.environ.get("ANGELFIN_IMPORT_CHECK_REVISION_ID", "").strip()
SKIP_IMPORT = "--skip-import" in sys.argv

# Anonymous GETs must all return 401. /Users is Jellyfin's own protected
# endpoint used as a control. styles.css is admin-only (the settings page
# embeds its own CSS and never loads it); the anonymous allow list is empty.
# /AngelFin, /dashboard and /generate are admin-only too — there is no
# standalone page.
PROTECTED_GET_ROUTES = [
    "/AngelFin",
    "/AngelFin/dashboard",
    "/AngelFin/generate",
    "/AngelFin/styles.css",
    "/AngelFin/claims",
    "/AngelFin/users",
    "/AngelFin/prefs/00000000000000000000000000000000",
    "/AngelFin/generation-config",
    "/AngelFin/generation-search?q=",
    "/AngelFin/generation-episodes?seriesItemId=00000000000000000000000000000000",
    "/AngelFin/community/browse?page=1&q=",
    "/Users",  # Jellyfin control: must also answer 401 without credentials
]

# Anonymous POSTs that are harmless EVEN IF authorization failed: each handler
# rejects the empty/invalid input before any side effect or outbound call.
# (path, body_kind, proof)
HARMLESS_ANONYMOUS_POSTS = [
    ("/AngelFin/filters/delete", "form",
     "empty form has no filterId -> DeleteCore returns 400 before any file access"),
    ("/AngelFin/prefs/save", "form",
     "empty form has no userId -> SavePreferences returns 400 before store access"),
    ("/AngelFin/generation-config/models", "form",
     "empty form has empty baseUrl -> returns ok=false before ProbeFactory/saved key/network"),
    ("/AngelFin/test-connection", "json",
     "{} has unknown target -> TestCore returns failure before probe/network"),
    ("/AngelFin/community/fetch", "form",
     "empty form has no filterId -> FetchCore returns failure before registry/write"),
    ("/AngelFin/community/publish", "form",
     "empty form has no jobId -> PublishCore returns failure before queue/draft/network"),
    ("/AngelFin/community/report", "form",
     "empty form has no filterId -> ReportCore returns failure before client/network"),
    ("/AngelFin/bindings/accept", "form",
     "empty form has Guid.Empty itemId -> AcceptCore returns 400 before store access"),
    ("/AngelFin/bindings/reject", "form",
     "empty form has Guid.Empty itemId -> RejectCore returns 400 before registry mutation"),
    ("/AngelFin/generation-jobs", "json",
     "{} has no itemId -> CreateCore returns 400 before config/token/provisioner/queue"),
]

# NOTE: /AngelFin/generation-config is intentionally NOT in the anonymous POST
# list: SaveConfig with an empty body would load and re-save current settings,
# which must never be reachable anonymously. It is covered by the rehearsal.


def scrub(text: str) -> str:
    return text.replace(KEY, "[REDACTED]") if KEY else text


def fail(msg: str) -> None:
    print(scrub("ROLLBACK TRIGGER: " + msg), file=sys.stderr)
    sys.exit(2)


def request(method: str, path: str, *, auth: bool = False, body_kind: str | None = None,
            form: dict[str, str] | None = None, accept: str = "*/*") -> tuple[int, str]:
    url = BASE + path
    if method == "POST":
        if body_kind == "json":
            data = b"{}"
            content_type = "application/json"
        else:
            data = urllib.parse.urlencode(form or {}).encode("utf-8")
            content_type = "application/x-www-form-urlencoded"
    else:
        data = None
        content_type = None
    req = urllib.request.Request(url, data=data, method=method)
    if content_type:
        req.add_header("Content-Type", content_type)
    req.add_header("Accept", accept)
    if auth:
        req.add_header("Authorization", 'MediaBrowser Token="' + KEY + '"')
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            return resp.status, resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read().decode("utf-8", "replace")
    except Exception as exc:  # noqa: BLE001 - report transport failure without credentials
        fail(f"{method} {path}: request failed: {exc}")


def main() -> int:
    if not KEY:
        print("ANGELFIN_JELLYFIN_API_KEY is required (Jellyfin API key; never put it in a URL/log/script).", file=sys.stderr)
        return 1
    if not SKIP_IMPORT and not IMPORT_FILTER_ID:
        print("ANGELFIN_IMPORT_CHECK_FILTER_ID is required for the Community import call check "
              "(choose a guide already installed at its current approved revision; "
              "or pass --skip-import, not recommended for release).", file=sys.stderr)
        return 1

    # ------------------------------------------------------------------
    # 1. Anonymous GET checks FIRST. Any failure aborts before any POST.
    # ------------------------------------------------------------------
    for path in PROTECTED_GET_ROUTES:
        status, _body = request("GET", path)
        if status != 401:
            fail(f"protected route answered without sign-in: GET {path} -> {status} (expected 401)")

    # ------------------------------------------------------------------
    # 2. Harmless anonymous POST checks ONLY (proven no-side-effect inputs).
    # ------------------------------------------------------------------
    for path, body_kind, proof in HARMLESS_ANONYMOUS_POSTS:
        status, _body = request("POST", path, body_kind=body_kind)
        if status != 401:
            fail(f"anonymous POST {path} -> {status} (expected 401; harmless input: {proof})")

    # ------------------------------------------------------------------
    # 3. Administrator API-key checks: settings, dashboard, generate, claims.
    # ------------------------------------------------------------------
    status, body = request("GET", "/AngelFin/generation-config", auth=True, accept="application/json")
    if status != 200:
        fail(f"GET /AngelFin/generation-config with API key -> {status} (expected 200)")
    try:
        json.loads(body)
    except json.JSONDecodeError:
        fail("GET /AngelFin/generation-config did not return JSON")

    status, body = request("GET", "/AngelFin", auth=True, accept="text/html")
    if status != 200 or "<h2>Filters</h2>" not in body:
        fail(f"GET /AngelFin with API key -> {status} or missing dashboard content")
    if "Open AngelFin from the Jellyfin dashboard" in body:
        fail("GET /AngelFin still contains the removed standalone landing text")

    status, body = request("GET", "/AngelFin/generate", auth=True, accept="text/html")
    if status != 200 or "gen-search-input" not in body:
        fail(f"GET /AngelFin/generate with API key -> {status} or missing picker")

    status, body = request("GET", "/AngelFin/styles.css", auth=True, accept="text/css")
    if status != 200 or len(body.strip()) < 20:
        fail(f"GET /AngelFin/styles.css with API key -> {status} (expected 200 CSS)")

    status, body = request("GET", "/web/configurationpage?name=AngelFinSettings", auth=True, accept="text/html")
    if status != 200 or ("AngelFinSettingsPage" not in body and "afSettingsRoot" not in body):
        fail(f"settings page /web/configurationpage?name=AngelFinSettings -> {status} or missing plugin markup")

    status, body = request("GET", "/AngelFin/claims", auth=True, accept="application/json")
    if status != 200:
        fail(f"GET /AngelFin/claims with API key -> {status} (watcher mutual exclusion would fail)")
    try:
        claims = json.loads(body)
    except json.JSONDecodeError:
        fail("GET /AngelFin/claims did not return JSON")
    if claims.get("plugin") != "AngelFin" or not isinstance(claims.get("sessions"), list):
        fail("GET /AngelFin/claims response shape changed (watcher reads data.sessions[].sessionId)")

    # ------------------------------------------------------------------
    # 4. One real Community import call (the VidAngel nightly path).
    #    FILTER_ID must be a guide already installed at its current approved
    #    revision so re-deploying writes the same document (no new revision,
    #    no new filter). If IMPORT_REVISION_ID is supplied, assert it matches.
    # ------------------------------------------------------------------
    if SKIP_IMPORT:
        print("WARNING: import call check skipped by --skip-import", file=sys.stderr)
    else:
        status, body = request("POST", "/AngelFin/community/fetch", auth=True,
                               form={"filterId": IMPORT_FILTER_ID}, accept="text/html")
        ok_marker = "status-pill ok" in body.lower() or "Deployed revision" in body
        if status != 200 or not ok_marker:
            fail(f"Community import call POST /AngelFin/community/fetch filterId={IMPORT_FILTER_ID} -> {status}, "
                 "ok marker missing (VidAngel nightly import would fail)")
        if IMPORT_REVISION_ID:
            # The result page embeds HTML-encoded outcome JSON
            # (&quot;RevisionId&quot;:&quot;rev_...&quot;); unescape before parsing.
            decoded = html_lib.unescape(body)
            match = re.search(r'"RevisionId"\s*:\s*"([^"]+)"', decoded)
            if not match or match.group(1) != IMPORT_REVISION_ID:
                got = match.group(1) if match else "missing"
                fail(f"import check returned revision {got}, expected already-installed {IMPORT_REVISION_ID} "
                     "(choose a guide installed at its current approved revision)")

    print("POST-DEPLOY AUTH CHECK: PASS")
    print("  - all protected GET routes answered 401 without credentials")
    print("  - harmless anonymous POST probes answered 401")
    print("  - administrator API-key access works for settings/dashboard/generate/styles/claims")
    if not SKIP_IMPORT:
        extra = f" (revision {IMPORT_REVISION_ID})" if IMPORT_REVISION_ID else ""
        print(f"  - Community import call succeeded for already-installed guide {IMPORT_FILTER_ID}{extra}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
