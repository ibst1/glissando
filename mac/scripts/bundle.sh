#!/bin/bash
# Builds Glissando.app (one universal binary for Intel and Apple-chip Macs) and zips it.
# Usage: scripts/bundle.sh VERSION [OUTDIR]
# Signing: with GLISSANDO_SIGN_IDENTITY set (a code-signing identity in the keychain), signs with it, so the
# app keeps its Accessibility and Input Monitoring permissions from one version to the next; else ad hoc.
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION="${1:-0.0.0}"
OUT="${2:-build}"
swift build -c release --arch arm64 --arch x86_64
BIN=".build/apple/Products/Release/Glissando"
APP="$OUT/Glissando.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Glissando"
sed "s/@VERSION@/$VERSION/g" Resources/Info.plist > "$APP/Contents/Info.plist"
[ -f Resources/Glissando.icns ] && cp Resources/Glissando.icns "$APP/Contents/Resources/"
lipo -info "$APP/Contents/MacOS/Glissando"
if [ -n "${GLISSANDO_SIGN_IDENTITY:-}" ]; then
  codesign --force --sign "$GLISSANDO_SIGN_IDENTITY" --identifier se.glissando.mac "$APP"
else
  codesign --force --sign - --identifier se.glissando.mac "$APP"
fi
codesign --verify --verbose "$APP"
codesign -d -r- "$APP" 2>&1 | tail -1
(cd "$OUT" && rm -f Glissando-mac.zip && ditto -c -k --sequesterRsrc --keepParent Glissando.app Glissando-mac.zip)
echo "$OUT/Glissando-mac.zip"
