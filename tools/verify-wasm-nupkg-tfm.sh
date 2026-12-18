#!/usr/bin/env bash
# verify-wasm-nupkg-tfm.sh: the ShadowDusk.Wasm consumer-TFM gate. Used by wasm.yml's pack step
# and release.yml's Wasm package checks, and runnable locally against any packed nupkg (bash on
# Windows: Git Bash).
#
# The package must carry lib/net8.0/ and nothing under lib/net8.0-browser*: a -browser-only lib
# makes every plain-net8.0 consumer (Gum, KNI BlazorGL games) fail restore with NU1201, and no
# other lane catches it because ShaderFiddle.Web itself targets net8.0-browser.
#
# usage: tools/verify-wasm-nupkg-tfm.sh <path/to/ShadowDusk.Wasm.<version>.nupkg>
set -euo pipefail

pkg="${1:-}"
if [ -z "$pkg" ] || [ ! -f "$pkg" ]; then
    echo "::error::ShadowDusk.Wasm .nupkg not produced (got '${pkg}')" >&2
    exit 1
fi
echo "Inspecting $pkg"

if command -v unzip >/dev/null 2>&1; then
    listing=$(unzip -Z1 "$pkg")
else
    py=$(command -v python3 || command -v python)
    listing=$("$py" -c 'import sys, zipfile; print("\n".join(zipfile.ZipFile(sys.argv[1]).namelist()))' "$pkg")
fi
listing=$(tr -d '\r' <<<"$listing")

fail=0
if ! grep -qxF 'lib/net8.0/ShadowDusk.Wasm.dll' <<<"$listing"; then
    echo "::error::ShadowDusk.Wasm .nupkg has no lib/net8.0/ShadowDusk.Wasm.dll: plain-net8.0 consumers (Gum, KNI BlazorGL) would get NU1201" >&2
    fail=1
fi
browser=$(grep -E '^lib/net8\.0-browser' <<<"$listing" || true)
if [ -n "$browser" ]; then
    echo "::error::ShadowDusk.Wasm .nupkg has a lib/net8.0-browser* folder: plain-net8.0 consumers (Gum, KNI BlazorGL) would get NU1201" >&2
    echo "$browser" >&2
    fail=1
fi
[ "$fail" -eq 0 ] || exit 1
echo "ShadowDusk.Wasm .nupkg targets plain net8.0 (lib/net8.0/ShadowDusk.Wasm.dll, no -browser lib): OK"
