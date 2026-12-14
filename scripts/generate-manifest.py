#!/usr/bin/env python3
"""
Generates or updates a Jellyfin Plugin Repository manifest.json entry for Jellyfin.Plugin.Clipper.
"""

import argparse
import datetime
import hashlib
import json
import os
import sys

PLUGIN_GUID = "7e4c9a12-5b8d-4f63-9c2a-8f31d4e6b709"
PLUGIN_NAME = "Clipper"
PLUGIN_OVERVIEW = (
    "YouTube-style MP4 and GIF video clipper directly inside Jellyfin's web video player."
)
PLUGIN_DESCRIPTION = (
    "Native, fully authenticated Jellyfin plugin delivering a YouTube-style clipping drawer "
    "with automatic live looping, zoomed 60s dual-handle scrubbing, text and image subtitle burn-in, "
    "optional black-bar cropping, and 2-pass Lanczos GIF export."
)
PLUGIN_CATEGORY = "General"


def compute_md5(file_path: str) -> str:
    h = hashlib.md5()
    with open(file_path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def normalize_version(raw: str) -> str:
    v = raw.strip().lstrip("vV")
    parts = v.split(".")
    while len(parts) < 4:
        parts.append("0")
    return ".".join(parts[:4])


def main() -> int:
    parser = argparse.ArgumentParser(description="Update Jellyfin plugin manifest.json")
    parser.add_argument("--manifest", default="manifest.json", help="Path to manifest.json")
    parser.add_argument("--zip", required=True, help="Path to packaged release .zip file")
    parser.add_argument("--version", required=True, help="Plugin version (e.g. 1.0.0.0)")
    parser.add_argument("--target-abi", default="12.4.0.0", help="Target Jellyfin ABI version")
    parser.add_argument("--source-url", required=True, help="Download URL for the release .zip")
    parser.add_argument("--owner", default="jellyfin-clipper", help="Repository owner name")
    parser.add_argument("--changelog", default="", help="Release changelog text")
    parser.add_argument("--image-url", default="", help="Optional plugin icon URL")
    args = parser.parse_args()

    if not os.path.isfile(args.zip):
        print(f"Error: zip file not found: {args.zip}", file=sys.stderr)
        return 1

    version = normalize_version(args.version)
    checksum = compute_md5(args.zip)
    timestamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    changelog = args.changelog.strip() or f"Release {version}"

    manifest = []
    if os.path.isfile(args.manifest):
        with open(args.manifest, "r", encoding="utf-8") as f:
            existing = json.load(f)
            if isinstance(existing, list):
                manifest = existing

    plugin_entry = None
    for item in manifest:
        if isinstance(item, dict) and item.get("guid", "").lower() == PLUGIN_GUID.lower():
            plugin_entry = item
            break

    if plugin_entry is None:
        plugin_entry = {
            "guid": PLUGIN_GUID,
            "name": PLUGIN_NAME,
            "description": PLUGIN_DESCRIPTION,
            "overview": PLUGIN_OVERVIEW,
            "owner": args.owner,
            "category": PLUGIN_CATEGORY,
            "versions": [],
        }
        if args.image_url:
            plugin_entry["imageUrl"] = args.image_url
        manifest.append(plugin_entry)
    else:
        plugin_entry["name"] = PLUGIN_NAME
        plugin_entry["description"] = PLUGIN_DESCRIPTION
        plugin_entry["overview"] = PLUGIN_OVERVIEW
        plugin_entry["owner"] = args.owner
        plugin_entry["category"] = PLUGIN_CATEGORY
        if args.image_url:
            plugin_entry["imageUrl"] = args.image_url

    new_version_entry = {
        "version": version,
        "changelog": changelog,
        "targetAbi": args.target_abi,
        "sourceUrl": args.source_url,
        "checksum": checksum,
        "timestamp": timestamp,
    }

    versions = [
        v for v in plugin_entry.get("versions", [])
        if isinstance(v, dict) and v.get("version") != version
    ]
    versions.insert(0, new_version_entry)
    plugin_entry["versions"] = versions

    with open(args.manifest, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")

    print(f"Updated {args.manifest}: v{version} (MD5: {checksum})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
