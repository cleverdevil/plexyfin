#!/usr/bin/env python3
"""Add a released version to metadata/stable/manifest.json.

  build/update-manifest.py <dist>/release.env [manifest]

Inserts {version, changelog, targetAbi, sourceUrl, checksum, timestamp}
(changelog from releases/<version>.json) and keeps the versions array
sorted newest first, so builds for several Jellyfin lines can be
released in any order. Jellyfin offers each server the highest version
whose targetAbi it supports. Re-adding an existing version replaces it.
"""
import datetime
import json
import os
import sys

env = dict(line.rstrip("\n").split("=", 1) for line in open(sys.argv[1]) if "=" in line)
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
manifest_path = sys.argv[2] if len(sys.argv) > 2 else os.path.join(root, "metadata/stable/manifest.json")
rel = json.load(open(os.path.join(root, "releases", env["VERSION"] + ".json")))

entry = {
    "version": env["VERSION"],
    "changelog": rel["changelog"],
    "targetAbi": env["TARGET_ABI"],
    "sourceUrl": "https://github.com/cleverdevil/plexyfin/releases/download/"
                 f"v{env['VERSION']}/{env['ZIP']}",
    "checksum": env["MD5"],
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}

manifest = json.load(open(manifest_path))
versions = [v for v in manifest[0]["versions"] if v["version"] != entry["version"]]
versions.append(entry)
versions.sort(key=lambda v: tuple(int(p) for p in v["version"].split(".")), reverse=True)
manifest[0]["versions"] = versions
with open(manifest_path, "w") as f:
    json.dump(manifest, f, indent=2, ensure_ascii=False)
    f.write("\n")
print(f"manifest: {entry['version']} (targetAbi {entry['targetAbi']}, md5 {entry['checksum']})")
