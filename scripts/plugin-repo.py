#!/usr/bin/env python3
"""AngelFin plugin packaging + Jellyfin plugin-repository manifest tooling (PLG-070).

Subcommands:
  version   Print the plugin version declared in Directory.Build.props.
  package   Package the Release build into dist/AngelFin_<version>.zip (DLL +
            deps.json + meta.json) and write dist/package.json with the archive
            name, MD5 checksum, timestamp and changelog (the fields the Jellyfin
            plugin-repository manifest needs).
  manifest  Upsert that package as a version entry in a Jellyfin plugin
            repository manifest.json. Existing version entries are kept as-is
            (idempotent), so re-running a release for an already-published
            version does not churn the manifest.

Metadata (guid/name/description/owner/category/targetAbi/repository) lives in
plugin.json at the repo root — the single source of truth for both the archive
meta.json and the repository manifest entry.

Stdlib only: runs both in GitHub Actions and on the dev box.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from typing import NoReturn

ROOT = Path(__file__).resolve().parent.parent
METADATA_FILE = ROOT / "plugin.json"
PROPS_FILE = ROOT / "Directory.Build.props"
DEFAULT_BIN_DIR = ROOT / "src" / "AngelFin.Plugin" / "bin" / "Release" / "net10.0"
DEFAULT_OUT_DIR = ROOT / "dist"
# Files copied from the Release build output into the plugin archive. Jellyfin
# supplies the Jellyfin.* framework assemblies itself, so only the plugin's own
# assembly + deps.json are shipped (pdb is dev-only). SkiaSharp (trickplay tile
# cropping) is also supplied by the Jellyfin 12.4 server (same ALC fallback as
# Jellyfin.Controller) — the plugin references it but deliberately does NOT
# ship SkiaSharp.dll or its native assets.
RELEASE_FILES = ("AngelFin.Plugin.dll", "AngelFin.Plugin.deps.json")
# Plugin logo: shipped at the archive root as icon.png (meta.json imagePath) so
# the installed plugin serves it at GET /Plugins/{id}/{version}/Image, and also
# published on the gh-pages Pages site for the manifest entry's imageUrl (shown
# in the catalog before install and used as the download source).
ICON_SOURCE = ROOT / "assets" / "icon.png"
ICON_NAME = "icon.png"
REQUIRED_METADATA = (
    "guid",
    "name",
    "description",
    "overview",
    "owner",
    "category",
    "targetAbi",
    "repository",
    "imageUrl",
)
# Deterministic zip entries (fixed mtime + mode) so rebuilding the same commit
# yields a byte-identical archive and therefore a stable MD5 that still matches
# the checksum recorded in the manifest.
ZIP_MTIME = (1980, 1, 1, 0, 0, 0)
ZIP_MODE = 0o644 << 16


def die(message: str) -> NoReturn:
    print(f"error: {message}", file=sys.stderr)
    raise SystemExit(1)


def read_version(props: Path) -> str:
    if not props.is_file():
        die(f"{props} not found")
    text = props.read_text(encoding="utf-8")
    match = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", text)
    if not match:
        die(f"no <Version> element in {props}")
    return match.group(1)


def load_metadata() -> dict:
    if not METADATA_FILE.is_file():
        die(f"{METADATA_FILE} not found")
    meta = json.loads(METADATA_FILE.read_text(encoding="utf-8"))
    missing = [key for key in REQUIRED_METADATA if not str(meta.get(key, "")).strip()]
    if missing:
        die(f"{METADATA_FILE} is missing required fields: {', '.join(missing)}")
    return meta


def normalize_timestamp(value: str | None) -> str:
    """Normalize an ISO-8601 timestamp (or now) to Jellyfin's ``...Z`` UTC form."""
    if not value:
        moment = datetime.now(timezone.utc)
    else:
        text = value.strip()
        if text.endswith("Z"):
            text = text[:-1] + "+00:00"
        moment = datetime.fromisoformat(text)
        if moment.tzinfo is None:
            moment = moment.replace(tzinfo=timezone.utc)
        moment = moment.astimezone(timezone.utc)
    return moment.strftime("%Y-%m-%dT%H:%M:%SZ")


def write_archive(path: Path, bin_dir: Path, meta_document: dict) -> None:
    entries: list[tuple[str, bytes]] = []
    for name in RELEASE_FILES:
        source = bin_dir / name
        if not source.is_file():
            die(f"build output missing: {source} — run `dotnet build -c Release` first")
        entries.append((name, source.read_bytes()))
    if not ICON_SOURCE.is_file():
        die(f"plugin icon missing: {ICON_SOURCE}")
    entries.append((ICON_NAME, ICON_SOURCE.read_bytes()))
    meta_json = json.dumps(meta_document, indent=4) + "\n"
    entries.append(("meta.json", meta_json.encode("utf-8")))

    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for arcname, data in entries:
            info = zipfile.ZipInfo(arcname, date_time=ZIP_MTIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = ZIP_MODE
            zf.writestr(info, data)


def cmd_version(args: argparse.Namespace) -> int:
    print(read_version(Path(args.props)))
    return 0


def cmd_package(args: argparse.Namespace) -> int:
    meta = load_metadata()
    version = args.version or read_version(Path(args.props))
    timestamp = normalize_timestamp(args.timestamp)
    changelog = args.changelog or ""
    bin_dir = Path(args.bin_dir)
    out_dir = Path(args.out_dir)
    file_name = f"{meta['name']}_{version}.zip"
    zip_path = out_dir / file_name

    meta_document = {
        "category": meta["category"],
        "changelog": changelog,
        "description": meta["description"],
        "guid": meta["guid"],
        "name": meta["name"],
        "overview": meta["overview"],
        "owner": meta["owner"],
        "targetAbi": meta["targetAbi"],
        "imagePath": ICON_NAME,
        "timestamp": timestamp,
        "version": version,
    }
    write_archive(zip_path, bin_dir, meta_document)

    checksum = hashlib.md5(zip_path.read_bytes()).hexdigest().upper()  # noqa: S324 - Jellyfin manifest checksum is MD5
    package = {
        "version": version,
        "file": file_name,
        "path": str(zip_path),
        "checksum": checksum,
        "timestamp": timestamp,
        "changelog": changelog,
    }
    package_json = out_dir / "package.json"
    package_json.write_text(json.dumps(package, indent=2) + "\n", encoding="utf-8")

    print(f"packaged {zip_path} ({zip_path.stat().st_size} bytes)")
    print(f"checksum (md5): {checksum}")
    print(f"wrote {package_json}")
    return 0


def version_key(version: str) -> tuple[int, ...]:
    parts = []
    for piece in version.split("."):
        try:
            parts.append(int(piece))
        except ValueError:
            parts.append(0)
    return tuple(parts)


def cmd_manifest(args: argparse.Namespace) -> int:
    meta = load_metadata()
    package_path = Path(args.package_json)
    if not package_path.is_file():
        die(f"{package_path} not found — run the `package` subcommand first")
    package = json.loads(package_path.read_text(encoding="utf-8"))
    version = package["version"]
    manifest_path = Path(args.manifest)
    source_url = args.source_url or (
        f"https://github.com/{meta['repository']}/releases/download/v{version}/{package['file']}"
    )

    manifest: list = []
    if manifest_path.is_file():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        if not isinstance(manifest, list):
            die(f"{manifest_path} is not a Jellyfin repository manifest (expected a JSON array)")

    entry = next((item for item in manifest if item.get("guid") == meta["guid"]), None)
    if entry is None:
        entry = {}
        manifest.append(entry)

    # Top-level metadata always mirrors plugin.json; version entries are
    # immutable release records. Field order on a fresh entry matches the
    # official repository manifest layout (guid, name, description, overview,
    # owner, category, versions).
    entry["guid"] = meta["guid"]
    entry["name"] = meta["name"]
    entry["description"] = meta["description"]
    entry["overview"] = meta["overview"]
    entry["owner"] = meta["owner"]
    entry["category"] = meta["category"]
    entry["imageUrl"] = meta["imageUrl"]

    versions = entry.setdefault("versions", [])
    existing = next((v for v in versions if v.get("version") == version), None)
    if existing is not None:
        print(f"manifest already has {meta['name']} {version} — keeping existing entry")
    else:
        versions.append(
            {
                "version": version,
                "changelog": package.get("changelog") or "",
                "targetAbi": meta["targetAbi"],
                "sourceUrl": source_url,
                "checksum": package["checksum"],
                "timestamp": package["timestamp"],
            }
        )
        versions.sort(key=lambda item: version_key(str(item.get("version", "0"))), reverse=True)
        print(f"added {meta['name']} {version} -> {source_url}")

    manifest_path.parent.mkdir(parents=True, exist_ok=True)
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {manifest_path} ({len(versions)} version(s))")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="AngelFin plugin packaging + repository manifest tooling")
    parser.add_argument("--props", default=str(PROPS_FILE), help="path to Directory.Build.props")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("version", help="print the plugin version from Directory.Build.props")

    package = sub.add_parser("package", help="build dist/AngelFin_<version>.zip + dist/package.json")
    package.add_argument("--version", help="plugin version (default: Directory.Build.props)")
    package.add_argument("--bin-dir", default=str(DEFAULT_BIN_DIR), help="Release build output directory")
    package.add_argument("--out-dir", default=str(DEFAULT_OUT_DIR), help="output directory")
    package.add_argument("--timestamp", help="ISO-8601 timestamp for meta.json (default: now UTC)")
    package.add_argument("--changelog", default="", help="changelog text stored in meta.json")

    manifest = sub.add_parser("manifest", help="upsert a release into a Jellyfin repository manifest.json")
    manifest.add_argument("--manifest", default=str(ROOT / "manifest.json"), help="manifest.json path")
    manifest.add_argument("--package-json", default=str(DEFAULT_OUT_DIR / "package.json"), help="dist/package.json path")
    manifest.add_argument("--source-url", help="override the release download URL")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.command == "version":
        return cmd_version(args)
    if args.command == "package":
        return cmd_package(args)
    if args.command == "manifest":
        return cmd_manifest(args)
    die(f"unknown command {args.command}")
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
