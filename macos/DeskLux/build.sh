#!/usr/bin/env bash
set -euo pipefail

RESTART=0
WITH_DISPLAY_OFF=0
REBUILD_ICON=0
for arg in "$@"; do
  case "$arg" in
    --restart) RESTART=1 ;;
    --with-display-off) WITH_DISPLAY_OFF=1 ;;
    --rebuild-icon) REBUILD_ICON=1 ;;
    -h|--help)
      echo "Usage: $0 [--restart] [--with-display-off] [--rebuild-icon]"
      exit 0
      ;;
    *)
      echo "Unknown option: $arg" >&2
      exit 2
      ;;
  esac
done

PROJECT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_NAME="DeskLux"
APP_BUNDLE="/Applications/${APP_NAME}.app"
BUNDLE_ID="us.thisness.desklux"
BUILD_OUT="${PROJECT_DIR}/dist"
SDK_PATH="$(xcrun --show-sdk-path)"

mkdir -p "$BUILD_OUT"

echo "==> 1. Compiling native arm64 ${APP_NAME}.app..."
swiftc -O -whole-module-optimization \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework AppKit -framework SwiftUI -framework Combine -framework Carbon -framework Foundation \
  "${PROJECT_DIR}/Sources/DeskLuxConfig.swift" \
  "${PROJECT_DIR}/Sources/DisplayBridges.swift" \
  "${PROJECT_DIR}/Sources/DeskLuxCoordinator.swift" \
  "${PROJECT_DIR}/Sources/DeskLuxAgentServer.swift" \
  "${PROJECT_DIR}/Sources/HotKeyManager.swift" \
  "${PROJECT_DIR}/Sources/DeskLuxOsdWindow.swift" \
  "${PROJECT_DIR}/Sources/DeskLuxViewModel.swift" \
  "${PROJECT_DIR}/Sources/CalibrationPatchWindow.swift" \
  "${PROJECT_DIR}/Sources/DeskLuxPopoverView.swift" \
  "${PROJECT_DIR}/Sources/main.swift" \
  -o "${BUILD_OUT}/${APP_NAME}"

# The icon only depends on the Swift drawing code below, so reuse dist/AppIcon.icns while it is
# newer than this script. --rebuild-icon forces a fresh render.
if [ "$REBUILD_ICON" -eq 0 ] && [ -f "${BUILD_OUT}/AppIcon.icns" ] && [ "${BUILD_OUT}/AppIcon.icns" -nt "${PROJECT_DIR}/build.sh" ]; then
  echo "==> 2. Reusing ${BUILD_OUT}/AppIcon.icns (newer than build.sh; --rebuild-icon to regenerate)"
else
echo "==> 2. Generating vector AppIcon.icns..."
ICON_TMP="$(mktemp -d)"
ICONSET="${ICON_TMP}/AppIcon.iconset"
mkdir -p "$ICONSET"

swift - "$ICONSET" <<'SWIFT'
import AppKit
import Foundation

let iconsetPath = CommandLine.arguments[1]
let sizes: [(String, Int)] = [
    ("icon_16x16.png", 16), ("icon_16x16@2x.png", 32),
    ("icon_32x32.png", 32), ("icon_32x32@2x.png", 64),
    ("icon_128x128.png", 128), ("icon_128x128@2x.png", 256),
    ("icon_256x256.png", 256), ("icon_256x256@2x.png", 512),
    ("icon_512x512.png", 512), ("icon_512x512@2x.png", 1024),
]

for (name, px) in sizes {
    let s = CGFloat(px)
    let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px,
        bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
        isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0
    )!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

    let rect = NSRect(x: 0, y: 0, width: s, height: s)
    let card = rect.insetBy(dx: s * 0.07, dy: s * 0.07)
    let bg = NSBezierPath(roundedRect: card, xRadius: s * 0.22, yRadius: s * 0.22)
    let grad = NSGradient(
        starting: NSColor(calibratedRed: 0.11, green: 0.13, blue: 0.19, alpha: 1.0),
        ending: NSColor(calibratedRed: 0.05, green: 0.07, blue: 0.11, alpha: 1.0)
    )!
    grad.draw(in: bg, angle: -90)

    // Warm gold luminance halo
    let haloRect = rect.insetBy(dx: s * 0.18, dy: s * 0.18)
    let haloPath = NSBezierPath(ovalIn: haloRect)
    let haloGrad = NSGradient(
        starting: NSColor(calibratedRed: 1.0, green: 0.72, blue: 0.30, alpha: 0.26),
        ending: NSColor(calibratedRed: 1.0, green: 0.72, blue: 0.30, alpha: 0.0)
    )!
    haloGrad.draw(in: haloPath, relativeCenterPosition: .zero)

    // Amber rim border
    NSColor(calibratedRed: 1.0, green: 0.72, blue: 0.30, alpha: 0.55).setStroke()
    bg.lineWidth = max(1.0, s * 0.022)
    bg.stroke()

    if let sym = NSImage(systemSymbolName: "sun.max.fill", accessibilityDescription: nil) {
        let cfg = NSImage.SymbolConfiguration(pointSize: s * 0.46, weight: .semibold)
        let colorCfg = NSImage.SymbolConfiguration(paletteColors: [
            NSColor(calibratedRed: 1.0, green: 0.76, blue: 0.34, alpha: 1.0)
        ])
        let configured = sym.withSymbolConfiguration(cfg.applying(colorCfg)) ?? sym
        let imgSize = configured.size
        let dest = NSRect(
            x: (s - imgSize.width) / 2,
            y: (s - imgSize.height) / 2,
            width: imgSize.width,
            height: imgSize.height
        )
        configured.draw(in: dest, from: .zero, operation: .sourceOver, fraction: 1.0)
    }

    NSGraphicsContext.restoreGraphicsState()
    let data = rep.representation(using: .png, properties: [:])!
    try data.write(to: URL(fileURLWithPath: iconsetPath).appendingPathComponent(name))
}
SWIFT

iconutil -c icns "$ICONSET" -o "${BUILD_OUT}/AppIcon.icns"
rm -rf "$ICON_TMP"
fi

if [ "$WITH_DISPLAY_OFF" -eq 1 ]; then
  echo "==> 2b. Compiling native display-off-kbd (bundled into Contents/Helpers)..."
  clang -fobjc-arc -O2 -Wall -Wextra -Werror \
    -framework Cocoa -framework IOKit -framework CoreGraphics -framework ApplicationServices \
    "${PROJECT_DIR}/../display-off-kbd/main.m" \
    -o "${BUILD_OUT}/display-off-kbd"
fi

echo "==> 3. Packaging & ad-hoc signing ${APP_BUNDLE}..."
pkill -x "$APP_NAME" 2>/dev/null || true
sleep 0.25
rm -rf "$APP_BUNDLE"
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Resources"
cp "${BUILD_OUT}/${APP_NAME}" "${APP_BUNDLE}/Contents/MacOS/${APP_NAME}"
cp "${PROJECT_DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
cp "${BUILD_OUT}/AppIcon.icns" "${APP_BUNDLE}/Contents/Resources/AppIcon.icns"
chmod +x "${APP_BUNDLE}/Contents/MacOS/${APP_NAME}"

# CLI helpers ship inside the bundle; macos/install.sh links them from ~/.local/bin.
mkdir -p "${APP_BUNDLE}/Contents/Resources/bin"
for tool in desk-off desk-brightness; do
  cp "${PROJECT_DIR}/../cli/${tool}" "${APP_BUNDLE}/Contents/Resources/bin/${tool}"
  chmod +x "${APP_BUNDLE}/Contents/Resources/bin/${tool}"
done

if [ "$WITH_DISPLAY_OFF" -eq 1 ]; then
  mkdir -p "${APP_BUNDLE}/Contents/Helpers"
  cp "${BUILD_OUT}/display-off-kbd" "${APP_BUNDLE}/Contents/Helpers/display-off-kbd"
  chmod +x "${APP_BUNDLE}/Contents/Helpers/display-off-kbd"
  codesign --force --sign - --identifier "${BUNDLE_ID}.display-off-kbd" "${APP_BUNDLE}/Contents/Helpers/display-off-kbd"
fi

# Nested code (Contents/Helpers) is signed above; signing the bundle seals it and the scripts.
codesign --force --sign - --identifier "$BUNDLE_ID" "$APP_BUNDLE"
ls -lh "${APP_BUNDLE}/Contents/MacOS/${APP_NAME}"

if [ "$RESTART" -eq 1 ]; then
  PLIST="${HOME}/Library/LaunchAgents/${BUNDLE_ID}.plist"
  if [ -f "$PLIST" ]; then
    echo "==> Reloading LaunchAgent ${BUNDLE_ID}..."
    launchctl bootout "gui/$(id -u)" "$PLIST" 2>/dev/null || true
    sleep 0.2
    launchctl bootstrap "gui/$(id -u)" "$PLIST"
  else
    echo "==> Launching ${APP_BUNDLE}..."
    open -a "$APP_BUNDLE"
  fi
fi

echo "==> Done: ${APP_BUNDLE}"
