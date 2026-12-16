#!/bin/bash
# Builds "OUTDIR/Record Skills.app" with whisper-cli and its model in Contents/Resources/whisper, signs it and zips it
# as "OUTDIR/Record Skills.zip". Does not launch the app. Run from anywhere; paths are relative to this folder.
#
#   WHISPER_CLI=/path/whisper-cli WHISPER_MODEL=/path/ggml-base.en-q5_1.bin ./build-app.sh OUTDIR
#
# WHISPER_CLI must be self-contained (no dylibs beside it). WHISPER_MODEL is checked against its pinned SHA-256.
# APP_ICNS (optional): the app icon; defaults to ../assets/icon.icns. Pass an empty value to omit the icon.
# SIGN_IDENTITY (optional): a codesigning identity name or SHA-1. Without it the app is ad-hoc signed ("-"),
# which is fine for local use; the build is not notarized either way.
set -euo pipefail
OUT="${1:?usage: build-app.sh OUTDIR}"
: "${WHISPER_CLI:?set WHISPER_CLI to the whisper-cli binary}"
: "${WHISPER_MODEL:?set WHISPER_MODEL to ggml-base.en-q5_1.bin}"
MODEL_SHA256="4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f"
SIGN_IDENTITY="${SIGN_IDENTITY:--}"

abs() { echo "$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"; }
[ -x "$WHISPER_CLI" ] || { echo "WHISPER_CLI is not an executable file: $WHISPER_CLI" >&2; exit 1; }
[ -f "$WHISPER_MODEL" ] || { echo "WHISPER_MODEL not found: $WHISPER_MODEL" >&2; exit 1; }
APP_ICNS="${APP_ICNS-$(dirname "$0")/../assets/icon.icns}"
if [ -n "$APP_ICNS" ]; then
  [ -f "$APP_ICNS" ] || { echo "APP_ICNS not found: $APP_ICNS" >&2; exit 1; }
  APP_ICNS="$(abs "$APP_ICNS")"
fi
WHISPER_CLI="$(abs "$WHISPER_CLI")"
WHISPER_MODEL="$(abs "$WHISPER_MODEL")"
GOT=$(shasum -a 256 "$WHISPER_MODEL" | awk '{print $1}')
[ "$GOT" = "$MODEL_SHA256" ] || { echo "WHISPER_MODEL sha256 is $GOT, expected $MODEL_SHA256" >&2; exit 1; }
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
cd "$(dirname "$0")"

swift build -c release
BIN="$(swift build -c release --show-bin-path)/RecordSkills"
[ -x "$BIN" ] || { echo "binary not found: $BIN" >&2; exit 1; }

NAME="Record Skills"
APP="$OUT/$NAME.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources/whisper"
cp "$BIN" "$APP/Contents/MacOS/$NAME"
cp Info.plist "$APP/Contents/Info.plist"
cp ../LICENSE ../THIRD_PARTY_NOTICES.md "$APP/Contents/Resources/"
printf 'APPL????' > "$APP/Contents/PkgInfo"
cp "$WHISPER_CLI" "$APP/Contents/Resources/whisper/whisper-cli"
cp "$WHISPER_MODEL" "$APP/Contents/Resources/whisper/ggml-base.en-q5_1.bin"
chmod 755 "$APP/Contents/Resources/whisper/whisper-cli"
if [ -n "$APP_ICNS" ]; then
  cp "$APP_ICNS" "$APP/Contents/Resources/AppIcon.icns"
  /usr/libexec/PlistBuddy -c "Add :CFBundleIconFile string AppIcon" "$APP/Contents/Info.plist" >/dev/null 2>&1 \
    || /usr/libexec/PlistBuddy -c "Set :CFBundleIconFile AppIcon" "$APP/Contents/Info.plist"
fi

echo "--- signing with \"$SIGN_IDENTITY\""
codesign --force -s "$SIGN_IDENTITY" --options runtime --timestamp=none "$APP/Contents/Resources/whisper/whisper-cli"
codesign --force -s "$SIGN_IDENTITY" --identifier com.recordskills.app --options runtime --timestamp=none \
  --entitlements RecordSkills.entitlements "$APP"

echo "--- plist"
plutil -lint "$APP/Contents/Info.plist"
echo "--- verify"
codesign --verify --deep --strict --verbose=2 "$APP" 2>&1
echo "--- sha256"
shasum -a 256 "$APP/Contents/MacOS/$NAME"

echo "--- zip"
rm -f "$OUT/$NAME.zip"
ditto -c -k --keepParent "$APP" "$OUT/$NAME.zip"
zip -qj "$OUT/$NAME.zip" "$APP/Contents/Resources/LICENSE" "$APP/Contents/Resources/THIRD_PARTY_NOTICES.md"
shasum -a 256 "$OUT/$NAME.zip"

echo "Built: $APP and $OUT/$NAME.zip (not launched)"
