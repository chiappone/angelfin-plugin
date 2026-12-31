#!/usr/bin/env python3
"""AngelFin filter-synchronization benchmark driver (stdlib only).

Starts a dry-run diagnostic benchmark through the AngelFin plugin's admin API
and polls its status until completion, then prints the summary. Read-only with
respect to playback: it never changes playback behaviour, manual records or
live cached synchronization results, and never uploads anything.

Authentication: administrator Jellyfin API key, sent as
``Authorization: MediaBrowser Token="<key>"``. The key is read from
ANGELFIN_JELLYFIN_API_KEY or a key file (default
~/.config/angelfin/jellyfin-api-key, mode 0600) and never printed.

Usage:
  python3 scripts/sync-benchmark.py --limit 25
  python3 scripts/sync-benchmark.py --filter-id flt_example --timeout 600
  python3 scripts/sync-benchmark.py --base-url http://192.168.1.10:8096 --json

The plugin resolves the Jellyfin server's own FFmpeg for optional audio when
audio analysis is enabled; no media is uploaded and real-world numbers only
exist after running this against local media.
"""

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request

DEFAULT_BASE_URL = "http://localhost:8096"
DEFAULT_KEY_FILE = os.path.expanduser("~/.config/angelfin/jellyfin-api-key")


def read_api_key(path):
    env_key = os.environ.get("ANGELFIN_JELLYFIN_API_KEY", "").strip()
    if env_key:
        return env_key
    try:
        with open(path, "r", encoding="utf-8") as handle:
            key = handle.read().strip()
        return key
    except OSError as exc:
        print("error: could not read API key file: %s" % exc, file=sys.stderr)
        return ""


def api_request(base_url, path, api_key, payload=None, timeout=30):
    url = base_url.rstrip("/") + path
    data = None
    headers = {
        "Accept": "application/json",
        "Authorization": 'MediaBrowser Token="%s"' % api_key,
    }
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(url, data=data, headers=headers, method="POST" if payload is not None else "GET")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            body = response.read().decode("utf-8")
            return json.loads(body) if body else {}
    except urllib.error.HTTPError as exc:
        detail = ""
        try:
            detail = exc.read().decode("utf-8", "replace")[:300]
        except Exception:
            pass
        raise RuntimeError("HTTP %s for %s %s: %s" % (exc.code, request.get_method(), path, detail))
    except urllib.error.URLError as exc:
        raise RuntimeError("request failed for %s: %s" % (url, exc.reason))


def poll(base_url, benchmark_id, api_key, timeout, interval, as_json):
    deadline = time.time() + timeout
    last_status = None
    last = {}
    while True:
        last = api_request(base_url, "/AngelFin/synchronization/benchmark/%s" % benchmark_id, api_key)
        if not last.get("ok", False):
            raise RuntimeError(last.get("error") or "benchmark status failed")
        status = last.get("status", "Unknown")
        if status != last_status:
            completed = last.get("completedItems", 0)
            total = last.get("totalItems", 0)
            print("status: %s (%s/%s)" % (status, completed, total))
            last_status = status
        if status in ("Completed", "Failed"):
            break
        if time.time() >= deadline:
            print("error: timed out waiting for benchmark %s (last status %s)" % (benchmark_id, status), file=sys.stderr)
            return None, last
        time.sleep(interval)

    if as_json:
        print(json.dumps(last, indent=2, sort_keys=True))
    else:
        print("benchmarkId:", last.get("benchmarkId"))
        print("status:", last.get("status"))
        print("reportFile:", last.get("reportFile") or "(none)")
        print("summary:", last.get("summaryText") or "(none)")
        summary = last.get("summary") or {}
        for key in (
            "total", "analyzed", "alreadyAligned", "constantOffset", "linearDrift",
            "needsReview", "insufficientEvidence", "failed", "suspectedEditionMismatch",
            "medianErrorMs", "p95ErrorMs", "averageProcessingMs",
            "peakWorkingSetDeltaMb", "correctionsApplied", "groundTruthEvaluated",
            "falsePositiveCount", "falsePositiveRate",
        ):
            if key in summary:
                print("%s: %s" % (key, summary[key]))
        print("note:", last.get("note") or "")
    return last.get("status"), last


def main():
    parser = argparse.ArgumentParser(description="Run an AngelFin synchronization benchmark (dry-run diagnostic).")
    parser.add_argument("--base-url", default=os.environ.get("ANGELFIN_JELLYFIN_URL", DEFAULT_BASE_URL),
                        help="Jellyfin base URL (default %s)" % DEFAULT_BASE_URL)
    parser.add_argument("--api-key-file", default=DEFAULT_KEY_FILE,
                        help="file holding a Jellyfin API key (never printed)")
    parser.add_argument("--limit", type=int, default=50, help="max candidates (1..200, default 50)")
    parser.add_argument("--filter-id", action="append", default=[], help="restrict to a filter id (repeatable)")
    parser.add_argument("--scope", default=None, help="optional scope hint passed to the plugin")
    parser.add_argument("--timeout", type=int, default=600, help="seconds to wait for completion (default 600)")
    parser.add_argument("--interval", type=int, default=5, help="poll interval seconds (default 5)")
    parser.add_argument("--json", action="store_true", help="print the final status payload as JSON")
    args = parser.parse_args()

    limit = max(1, min(200, args.limit))
    api_key = read_api_key(args.api_key_file)
    if not api_key:
        print("error: no Jellyfin API key found (set ANGELFIN_JELLYFIN_API_KEY or --api-key-file)", file=sys.stderr)
        return 2

    payload = {"limit": limit, "dryRun": True}
    if args.filter_id:
        payload["filterIds"] = args.filter_id
    if args.scope:
        payload["scope"] = args.scope

    try:
        started = api_request(args.base_url, "/AngelFin/synchronization/benchmark", api_key, payload=payload)
    except RuntimeError as exc:
        print("error: %s" % exc, file=sys.stderr)
        return 1

    if not started.get("ok", False):
        print("error: %s" % (started.get("error") or "benchmark request failed"), file=sys.stderr)
        return 1

    benchmark_id = started.get("benchmarkId")
    print("started: %s (total=%s enqueued=%s dryRun=%s)" % (
        benchmark_id, started.get("total"), started.get("enqueued"), started.get("dryRun")))
    if started.get("total", 0) == 0:
        print("note:", started.get("note") or "")
        print("no local media candidates matched the loaded filters — nothing to benchmark.")
        return 0

    status, _ = poll(args.base_url, benchmark_id, api_key, args.timeout, max(1, args.interval), args.json)
    if status != "Completed":
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
