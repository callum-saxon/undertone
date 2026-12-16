#!/bin/bash
# Builds "Undertone.app" into mac/dist/, ready to drag into Applications.
#
#   mac/scripts/build-app.sh          build, sign for this Mac, and zip
#   CODESIGN_IDENTITY="Developer ID Application: …" mac/scripts/build-app.sh
#                                     sign with your Apple developer certificate
#
# Needs macOS 26 and Xcode 26 (or its Command Line Tools), and the internet
# the first time: llama.cpp (which runs Undertone's own AI model) and
# sherpa-onnx (which tells voices apart) are downloaded into mac/.vendor and
# put inside the app.
set -euo pipefail

# Pinned versions. LLAMA_CPP_TAG is shared with the Windows build.
LLAMA_CPP_TAG="${LLAMA_CPP_TAG:-b13358}"
# Checked when the tag is b13358; another tag is used as downloaded.
LLAMA_MACOS_SHA256_B13358="284cb96e84cfe0102c3d47f0f28fca7098fb5c35aa320a63e8f349e44d2a332f"
SHERPA_VERSION="2.0.4"
SHERPA_SHA256="25f092730705c8d9f8edbab94d18a8984c938675f4410d97b2652929f94f7b77"

cd "$(dirname "$0")/.."
ROOT="$(pwd)"            # the mac folder
REPO="$(cd .. && pwd)"   # the repository (shared context and version)
APP_NAME="Undertone"
VERSION="$(cat "$REPO/VERSION" 2>/dev/null || echo 0.1.0)"
BUILD_NUMBER="${BUILD_NUMBER:-$(git rev-list --count HEAD 2>/dev/null || echo 1)}"
DIST="$ROOT/dist"
APP="$DIST/$APP_NAME.app"

echo "Building Undertone $VERSION ($BUILD_NUMBER)…"
swift build -c release --product Undertone
BIN_DIR="$(swift build -c release --show-bin-path)"

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN_DIR/Undertone" "$APP/Contents/MacOS/Undertone"
cp "$ROOT/Resources/Info.plist" "$APP/Contents/Info.plist"
cp "$ROOT/Resources/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $VERSION" "$APP/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion $BUILD_NUMBER" "$APP/Contents/Info.plist"

# Undertone's own AI: llama.cpp's server and its libraries (Metal build for Apple silicon).
VENDOR="$ROOT/.vendor"
mkdir -p "$VENDOR"
LLAMA_DIR="$VENDOR/llama-$LLAMA_CPP_TAG"
if [ ! -x "$LLAMA_DIR/llama-server" ]; then
  echo "Getting llama.cpp ${LLAMA_CPP_TAG}…"
  rm -rf "$LLAMA_DIR" "$VENDOR/llama-unpacked"
  mkdir -p "$LLAMA_DIR" "$VENDOR/llama-unpacked"
  got="$VENDOR/llama-${LLAMA_CPP_TAG}-bin-macos-arm64.tar.gz"
  curl -fsSL -o "$got" "https://github.com/ggml-org/llama.cpp/releases/download/$LLAMA_CPP_TAG/$(basename "$got")" \
    || { echo "Could not download llama.cpp $LLAMA_CPP_TAG for macOS." >&2; exit 1; }
  if [ "$LLAMA_CPP_TAG" = "b13358" ]; then
    echo "$LLAMA_MACOS_SHA256_B13358  $got" | shasum -a 256 -c -
  fi
  tar -xzf "$got" -C "$VENDOR/llama-unpacked"
  server="$(find "$VENDOR/llama-unpacked" -name llama-server -type f | head -1)"
  [ -n "$server" ] || { echo "llama-server is not in $(basename "$got")." >&2; exit 1; }
  # The server and the libraries it loads, without the other command-line tools and their libraries.
  cp "$server" "$LLAMA_DIR/"
  find "$(dirname "$server")" -maxdepth 1 \( -name '*.dylib' -o -name '*.metallib' -o -name 'LICENSE*' \) \
    ! \( -name 'libllama-*-impl.dylib' ! -name 'libllama-server-impl.dylib' \) -exec cp -a {} "$LLAMA_DIR/" \;
  rm -rf "$VENDOR/llama-unpacked" "$got"
fi
# Only code may sit in Contents/Helpers (codesign rejects other files there), so the licence goes to Resources.
mkdir -p "$APP/Contents/Helpers/llama"
rsync -a --exclude 'LICENSE*' "$LLAMA_DIR/" "$APP/Contents/Helpers/llama/"
cp "$LLAMA_DIR/LICENSE" "$APP/Contents/Resources/llama.cpp-LICENSE.txt"

# Telling voices apart: sherpa-onnx's C library and ONNX Runtime, from sherpa-onnx's NuGet package.
SHERPA_DIR="$VENDOR/sherpa-$SHERPA_VERSION"
if [ ! -f "$SHERPA_DIR/libsherpa-onnx-c-api.dylib" ]; then
  echo "Getting sherpa-onnx ${SHERPA_VERSION}…"
  package="$VENDOR/sherpa.nupkg"
  curl -fsSL -o "$package" "https://www.nuget.org/api/v2/package/org.k2fsa.sherpa.onnx.runtime.osx-arm64/$SHERPA_VERSION"
  echo "$SHERPA_SHA256  $package" | shasum -a 256 -c -
  rm -rf "$SHERPA_DIR" "$VENDOR/sherpa-unpacked"
  mkdir -p "$SHERPA_DIR"
  ditto -x -k "$package" "$VENDOR/sherpa-unpacked"
  cp "$VENDOR/sherpa-unpacked/runtimes/osx-arm64/native/"*.dylib "$SHERPA_DIR/"
  rm -rf "$VENDOR/sherpa-unpacked" "$package"
fi
mkdir -p "$APP/Contents/Frameworks/sherpa"
cp -a "$SHERPA_DIR/." "$APP/Contents/Frameworks/sherpa/"
cp "$REPO/THIRD-PARTY-NOTICES.md" "$APP/Contents/Resources/"

# The starter context, copied into ~/Documents/Undertone/Context on first run.
mkdir -p "$APP/Contents/Resources/StarterContext"
rsync -a --exclude 'README.md' --exclude '.DS_Store' "$REPO/context/" "$APP/Contents/Resources/StarterContext/"

IDENTITY="${CODESIGN_IDENTITY:--}"
# The helper and libraries inside are signed first, each on its own, then the app.
NESTED=$(find "$APP/Contents/Helpers" "$APP/Contents/Frameworks" -type f \( -name '*.dylib' -o -perm -u+x \))
if [ "$IDENTITY" = "-" ]; then
  # Ad-hoc signature: runs on this Mac. macOS may ask for permissions again
  # after each rebuild, because the signature changes.
  while IFS= read -r file; do codesign --force --sign - "$file"; done <<< "$NESTED"
  codesign --force --sign - --entitlements "$ROOT/Resources/Undertone.entitlements" "$APP"
else
  while IFS= read -r file; do codesign --force --options runtime --timestamp --sign "$IDENTITY" "$file"; done <<< "$NESTED"
  codesign --force --options runtime --timestamp \
    --entitlements "$ROOT/Resources/Undertone.entitlements" --sign "$IDENTITY" "$APP"
fi
codesign --verify --deep --strict "$APP"

(cd "$DIST" && rm -f "Undertone-macOS-$VERSION.zip" && ditto -c -k --keepParent "$APP_NAME.app" "Undertone-macOS-$VERSION.zip")

echo
echo "Done: $APP"
echo "Zip:  $DIST/Undertone-macOS-$VERSION.zip"
echo "Install: drag it into /Applications, then open it. It appears in the menu bar."
