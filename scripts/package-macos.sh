#!/usr/bin/env bash
# Packages Subtitle Adder.app: the SwiftUI app + the PyInstaller (onedir) engine.
#
#   scripts/package-macos.sh
#
# Environment variables:
#   SIGN_IDENTITY   Developer ID identity ("Developer ID Application: Name (TEAMID)").
#                   If unset, ad-hoc signing (`-`); only runs on this machine.
#   NOTARY_PROFILE  Profile name saved with `xcrun notarytool store-credentials`;
#                   if set (and SIGN_IDENTITY is set), notarizes and staples.
#   NOTARY_KEY_PATH / NOTARY_KEY_ID / NOTARY_ISSUER
#                   App Store Connect API key for notarytool, instead of NOTARY_PROFILE (used in CI).
#   NOTARY_ALLOW_FAILURE=1
#                   Warns and keeps the signed, unnotarized package if notarization or stapling fails.
#   SIGN_STATUS_FILE
#                   Writes the result to this file: adhoc | signed-unnotarized | signed-notarized.
#   VERSION         Short version (default: the VERSION file at the repository root)   BUILD_NUMBER (default: 1)
#   BUNDLE_ID       default: app.subtitleadder.mac
#   MAKE_DMG=1      Also builds build/Subtitle Adder.dmg.
#   SKIP_ENGINE_BUILD=1  Skips PyInstaller if build/engine-dist is already built.
#
# Builds only for the architecture of the build machine (arm64 on Apple Silicon); not universal.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
BUILD="$ROOT/build"
APP="$BUILD/Subtitle Adder.app"
CONTENTS="$APP/Contents"
ENGINE_DIST="$BUILD/engine-dist/subtitle-engine"
SIGN_IDENTITY="${SIGN_IDENTITY:--}"
VERSION="${VERSION:-$(tr -d '[:space:]' < "$ROOT/VERSION")}"
BUILD_NUMBER="${BUILD_NUMBER:-1}"
BUNDLE_ID="${BUNDLE_ID:-app.subtitleadder.mac}"
ENTITLEMENTS="$ROOT/scripts/macos/engine.entitlements"

# CFBundleShortVersionString takes numbers only.
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Invalid version '$VERSION' (expected X.Y.Z)." >&2
    exit 1
fi

# Checked before the build, so a wrong setup does not cost one.
NOTARY_ARGS=()
if [ -n "${NOTARY_KEY_PATH:-}${NOTARY_KEY_ID:-}${NOTARY_ISSUER:-}" ]; then
    if [ -z "${NOTARY_KEY_ID:-}" ] || [ -z "${NOTARY_ISSUER:-}" ] || [ ! -f "${NOTARY_KEY_PATH:-}" ]; then
        echo "An API key needs NOTARY_KEY_PATH (an existing file), NOTARY_KEY_ID and NOTARY_ISSUER." >&2
        exit 1
    fi
    NOTARY_ARGS=(--key "$NOTARY_KEY_PATH" --key-id "$NOTARY_KEY_ID" --issuer "$NOTARY_ISSUER")
elif [ -n "${NOTARY_PROFILE:-}" ]; then
    NOTARY_ARGS=(--keychain-profile "$NOTARY_PROFILE")
fi
if [ "${#NOTARY_ARGS[@]}" -gt 0 ] && [ "$SIGN_IDENTITY" = "-" ]; then
    echo "Notarization requires SIGN_IDENTITY (Developer ID)." >&2
    exit 1
fi

log() { printf '\n==> %s\n' "$*"; }

# Notarizes $1 (the app's zip or the dmg) and staples the ticket to $2. notarytool can return 0 even on an "Invalid"
# result, so the status is read from its output; Apple's log is printed on failure.
notarize() {
    local out id status
    out="$(xcrun notarytool submit "$1" "${NOTARY_ARGS[@]}" --wait --output-format json)" || true
    id="$(plutil -extract id raw -o - - <<<"$out" 2>/dev/null)" || id=""
    status="$(plutil -extract status raw -o - - <<<"$out" 2>/dev/null)" || status=""
    if [ "$status" != "Accepted" ]; then
        echo "Notarization of $1 failed (${status:-no answer}). $out" >&2
        if [ -n "$id" ]; then xcrun notarytool log "$id" "${NOTARY_ARGS[@]}" >&2 || true; fi
        return 1
    fi
    xcrun stapler staple "$2"
}

# What to do when it did not work: stop, or go on with a signed but unnotarized package.
notarization_failed() {
    if [ "${NOTARY_ALLOW_FAILURE:-0}" != "1" ]; then exit 1; fi
    echo "Warning: continuing with a signed, unnotarized package." >&2
    SIGN_STATUS="signed-unnotarized"
}

if ! command -v uv >/dev/null 2>&1; then
    for d in "$HOME/.local/bin" /opt/homebrew/bin /usr/local/bin "$HOME/.cargo/bin"; do
        if [ -x "$d/uv" ]; then PATH="$d:$PATH"; break; fi
    done
fi
# python.org's framework-style Python puts a nested .framework in the onedir; uv's own Python doesn't.
export UV_PYTHON_PREFERENCE=only-managed

log "1/5 Building app (swift build -c release)"
(cd "$ROOT/apps/macos" && swift build -c release)
APP_BIN_DIR="$(cd "$ROOT/apps/macos" && swift build -c release --show-bin-path)"
APP_BIN="$APP_BIN_DIR/SubtitleAdderApp"

if [ "${SKIP_ENGINE_BUILD:-0}" != "1" ] || [ ! -x "$ENGINE_DIST/subtitle-engine" ]; then
    log "2/5 Building engine (PyInstaller onedir)"
    if ! command -v uv >/dev/null 2>&1; then
        echo "uv not found; add it to PATH (https://docs.astral.sh/uv/)." >&2
        exit 1
    fi
    (cd "$ROOT/engine" && uv run --group build pyinstaller subtitle-engine.spec --noconfirm \
        --distpath "$BUILD/engine-dist" --workpath "$BUILD/engine-work")
else
    log "2/5 Engine build skipped"
fi

log "3/5 Assembling bundle"
rm -rf "$APP"
mkdir -p "$CONTENTS/MacOS" "$CONTENTS/Resources"
cp "$APP_BIN" "$CONTENTS/MacOS/SubtitleAdderApp"
# SwiftPM resource bundles (String Catalogs: SubtitleAdder_SubtitleAdderApp.bundle, SubtitleAdder_EngineKit.bundle).
# Bundle.module looks for them in Contents/Resources; without them the UI falls back to Turkish keys.
RESOURCE_BUNDLES=()
for name in SubtitleAdder_SubtitleAdderApp.bundle SubtitleAdder_EngineKit.bundle; do
    if [ ! -d "$APP_BIN_DIR/$name" ]; then
        echo "Missing SwiftPM resource bundle $APP_BIN_DIR/$name (localization would be missing)." >&2
        exit 1
    fi
    cp -R "$APP_BIN_DIR/$name" "$CONTENTS/Resources/"
    RESOURCE_BUNDLES+=("$CONTENTS/Resources/$name")
done
# The engine lives under Contents/Resources/subtitle-engine: codesign rejects any non-Mach-O file
# in places like Frameworks/MacOS/Helpers ("code object is not signed at all"),
# while the PyInstaller folder contains many data files such as .py/.json/.onnx. The Mach-O files
# in Resources are signed one by one below (notarization wants all of them, wherever they are).
# cp -R: keeps PyInstaller's symlinks as they are.
cp -R "$ENGINE_DIST" "$CONTENTS/Resources/subtitle-engine"
sed -e "s|__BUNDLE_ID__|$BUNDLE_ID|" -e "s|__VERSION__|$VERSION|" -e "s|__BUILD__|$BUILD_NUMBER|" \
    "$ROOT/scripts/macos/Info.plist.in" > "$CONTENTS/Info.plist"
printf 'APPL????' > "$CONTENTS/PkgInfo"
# Icon: drawn at 1024 px by scripts/macos/make-icon.swift, converted to .icns with iconutil.
ICONSET="$BUILD/AppIcon.iconset"
rm -rf "$ICONSET" && mkdir -p "$ICONSET"
swift "$ROOT/scripts/macos/make-icon.swift" "$BUILD/AppIcon-1024.png" 1024
for px in 16 32 128 256 512; do
    sips -z "$px" "$px" "$BUILD/AppIcon-1024.png" --out "$ICONSET/icon_${px}x${px}.png" >/dev/null
    sips -z $((px * 2)) $((px * 2)) "$BUILD/AppIcon-1024.png" --out "$ICONSET/icon_${px}x${px}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$CONTENTS/Resources/AppIcon.icns"
plutil -lint "$CONTENTS/Info.plist" >/dev/null

if [ "$SIGN_IDENTITY" = "-" ]; then SIGN_LABEL="ad-hoc"; else SIGN_LABEL="$SIGN_IDENTITY"; fi
log "4/5 Signing ($SIGN_LABEL)"
SIGN_ARGS=(--force --sign "$SIGN_IDENTITY")
if [ "$SIGN_IDENTITY" != "-" ]; then
    SIGN_ARGS+=(--options runtime --timestamp)
fi
# Inside out: first every Mach-O file inside the engine (dylib/.so/binary), then the engine, then the app.
ENGINE_DIR="$CONTENTS/Resources/subtitle-engine"
ENGINE_BIN="$ENGINE_DIR/subtitle-engine"
while IFS= read -r -d '' f; do
    [ "$f" = "$ENGINE_BIN" ] && continue
    case "$(file -b "$f")" in *Mach-O*) codesign "${SIGN_ARGS[@]}" "$f" ;; esac
done < <(find "$ENGINE_DIR" -type f -print0)
ENGINE_ARGS=("${SIGN_ARGS[@]}")
if [ "$SIGN_IDENTITY" != "-" ]; then ENGINE_ARGS+=(--entitlements "$ENTITLEMENTS"); fi
codesign "${ENGINE_ARGS[@]}" --identifier "$BUNDLE_ID.engine" "$ENGINE_BIN"
for b in "${RESOURCE_BUNDLES[@]}"; do codesign "${SIGN_ARGS[@]}" "$b"; done
codesign "${SIGN_ARGS[@]}" "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"
# --deep doesn't verify Mach-O files under Resources as code; verify each one separately.
while IFS= read -r -d '' f; do
    case "$(file -b "$f")" in
        *Mach-O*) codesign --verify --strict "$f" || { echo "Unsigned or invalid signature: $f" >&2; exit 1; } ;;
    esac
done < <(find "$ENGINE_DIR" -type f -print0)

if [ "$SIGN_IDENTITY" = "-" ]; then SIGN_STATUS="adhoc"; else SIGN_STATUS="signed-unnotarized"; fi
if [ "${#NOTARY_ARGS[@]}" -gt 0 ]; then
    log "Notarization"
    ZIP="$BUILD/notarize.zip"
    ditto -c -k --keepParent "$APP" "$ZIP"
    if notarize "$ZIP" "$APP"; then SIGN_STATUS="signed-notarized"; else notarization_failed; fi
    rm -f "$ZIP"
fi

if [ "${MAKE_DMG:-0}" = "1" ]; then
    log "5/5 DMG"
    DMG="$BUILD/Subtitle Adder.dmg"
    STAGE="$BUILD/dmg-stage"
    rm -rf "$STAGE" "$DMG"
    mkdir -p "$STAGE"
    cp -R "$APP" "$STAGE/"
    ln -s /Applications "$STAGE/Applications"
    hdiutil create -volname "Subtitle Adder" -srcfolder "$STAGE" -ov -format UDZO "$DMG" >/dev/null
    rm -rf "$STAGE"
    if [ "$SIGN_IDENTITY" = "-" ]; then
        echo "Warning: an ad-hoc signed dmg is blocked by Gatekeeper on another Mac." >&2
    else
        codesign --force --sign "$SIGN_IDENTITY" --timestamp "$DMG"
        # Not tried when the app itself was refused.
        if [ "$SIGN_STATUS" = "signed-notarized" ]; then
            notarize "$DMG" "$DMG" || notarization_failed
        fi
    fi
fi

if [ -n "${SIGN_STATUS_FILE:-}" ]; then printf '%s\n' "$SIGN_STATUS" > "$SIGN_STATUS_FILE"; fi
log "Done: $APP $VERSION ($SIGN_STATUS)"
du -sh "$APP" "$ENGINE_DIR"
