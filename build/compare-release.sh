#!/usr/bin/env bash
# Compare a locally built zip with the zip published on GitHub Releases.
#
#   build/compare-release.sh <local zip> <version>
#
# Byte equality is not expected (different compiler versions generate
# slightly different IL), so this checks what matters to Jellyfin:
#   1. same files in the zip
#   2. identical meta.json
#   3. identical assembly manifest: references + versions, attributes,
#      embedded resources (the config page)
#   4. identical type list
#   5. identical decompiled C# (ilspycmd)
# Needs ilspycmd on PATH (dotnet tool install -g ilspycmd). Exits 1 on any
# difference and prints it.
set -euo pipefail

LOCAL=${1:?local zip}; VERSION=${2:?version}
URL="https://github.com/cleverdevil/plexyfin/releases/download/v$VERSION/Plexyfin_$VERSION.zip"
W=$(mktemp -d)
trap 'rm -rf "$W"' EXIT
mkdir -p "$W/a" "$W/b"
curl -fsSL -o "$W/published.zip" "$URL"
unzip -q "$W/published.zip" -d "$W/a"
unzip -q "$LOCAL" -d "$W/b"
DLL="Plexyfin_$VERSION/Jellyfin.Plugin.Plexyfin.dll"
fail=0
check() { if "$@"; then echo "  same: $label"; else echo "  DIFFERENT: $label"; fail=1; fi; }

label="file list";  check diff <(cd "$W/a" && find . -type f | sort) <(cd "$W/b" && find . -type f | sort)
label="meta.json";  check cmp "$W/a/Plexyfin_$VERSION/meta.json" "$W/b/Plexyfin_$VERSION/meta.json"
for x in a b; do
  ilspycmd -il "$W/$x/$DLL" > "$W/$x.il"
  awk '/^\.assembly/{p=1} p&&/^}/{print;p=0} p' "$W/$x.il" > "$W/$x.manifest"
  grep -E '^\s*\.class ' "$W/$x.il" | sort > "$W/$x.classes"
  ilspycmd -p -o "$W/$x.src" "$W/$x/$DLL" >/dev/null
  # The informational version carries the git commit built (+<sha>); a
  # build from a dirty tree records the parent commit. Report, don't fail.
  info=$(grep -ho 'AssemblyInformationalVersion("[^"]*")' "$W/$x.src/Properties/AssemblyInfo.cs" || true)
  echo "  info ($([ $x = a ] && echo published || echo local)): $info"
  sed -i.bak -E 's/(AssemblyInformationalVersion\("[^"+]*)\+[0-9a-f]+/\1/' "$W/$x.src/Properties/AssemblyInfo.cs"
  rm -f "$W/$x.src/Properties/AssemblyInfo.cs.bak"
done
label="assembly manifest (references, attributes, resources)"; check diff "$W/a.manifest" "$W/b.manifest"
label="types ($(wc -l < "$W/a.classes"))";                      check diff "$W/a.classes" "$W/b.classes"
label="decompiled source";                                     check diff -r "$W/a.src" "$W/b.src"
[ "$fail" = 0 ] && echo "EQUIVALENT to published $VERSION" || echo "NOT equivalent to published $VERSION"
exit "$fail"
