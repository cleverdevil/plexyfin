#!/usr/bin/env bash
# Build and package one Plexyfin release:  build/package.sh <version> [outdir]
#
# releases/<version>.json is the source of truth: it becomes the zip's
# meta.json unchanged, and its targetAbi picks the Jellyfin line to build
# against (10.11.x -> net9 / Jellyfin 10.11, 12.x -> net10 / 12). Releases
# for 10.10 and older (<= 0.6.3.0) were built by the old scripts. Writes <outdir>/Plexyfin_<version>.zip (plugin DLL +
# meta.json, the layout Jellyfin installs) and <outdir>/release.env with
# VERSION, ZIP, MD5 and TARGET_ABI for the release workflow.
# Works on Linux and macOS; never edits tracked files.
set -euo pipefail

VERSION=${1:?usage: build/package.sh <version> [outdir]}
OUT=${2:-dist}
ROOT=$(cd "$(dirname "$0")/.." && pwd)
REL="$ROOT/releases/$VERSION.json"
PROJ="$ROOT/Jellyfin.Plugin.Plexyfin"
[ -f "$REL" ] || { echo "no $REL" >&2; exit 1; }

TARGET_ABI=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["targetAbi"])' "$REL")
FILE_VERSION=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$REL")
[ "$FILE_VERSION" = "$VERSION" ] || { echo "$REL says version $FILE_VERSION" >&2; exit 1; }
case "$TARGET_ABI" in
  10.11.*) TARGET=10.11 ;;
  12.*)    TARGET=12 ;;
  *) echo "unsupported targetAbi $TARGET_ABI" >&2; exit 1 ;;
esac

mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)
STAGE="$OUT/Plexyfin_$VERSION"
ZIP="Plexyfin_$VERSION.zip"
rm -rf "$STAGE" "$OUT/$ZIP" "$OUT/publish"
mkdir -p "$STAGE"

echo "Building Plexyfin $VERSION for Jellyfin $TARGET (targetAbi $TARGET_ABI)"
dotnet publish "$PROJ" \
  --configuration Release \
  --output "$OUT/publish" \
  --self-contained false \
  -p:JellyfinTarget="$TARGET" \
  -p:AssemblyVersion="$VERSION" \
  -p:FileVersion="$VERSION" \
  -p:DebugSymbols=false \
  -p:DebugType=none \
  -p:TreatWarningsAsErrors=false

# Only the plugin DLL: Jellyfin provides every dependency.
cp "$OUT/publish/Jellyfin.Plugin.Plexyfin.dll" "$STAGE/"
cp "$REL" "$STAGE/meta.json"
rm -rf "$OUT/publish"

(cd "$OUT" && zip -q -r -X "$ZIP" "Plexyfin_$VERSION")
if command -v md5sum >/dev/null; then
  MD5=$(md5sum "$OUT/$ZIP" | awk '{print $1}')
else
  MD5=$(md5 -q "$OUT/$ZIP")
fi
printf 'VERSION=%s\nZIP=%s\nMD5=%s\nTARGET_ABI=%s\n' "$VERSION" "$ZIP" "$MD5" "$TARGET_ABI" > "$OUT/release.env"
echo "Packaged $OUT/$ZIP (md5 $MD5)"
