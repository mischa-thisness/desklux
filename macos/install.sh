#!/usr/bin/env bash
# Installs DeskLux for the current user on macOS:
#   1. builds /Applications/DeskLux.app with build.sh --with-display-off; the app bundle carries
#      the helpers (Contents/Resources/bin/desk-off, desk-brightness; Contents/Helpers/display-off-kbd)
#   2. links those helpers from ~/.local/bin (or --bin-dir) for Raycast, Hammerspoon, the shell and
#      the Windows peer, which runs desk-off from the bundle or ~/.local/bin
#   3. installs and loads the LaunchAgent us.thisness.desklux so the app starts at login
# Prints what it installed. --uninstall removes the links and the LaunchAgent (not the app).
set -euo pipefail

BIN_DIR="${HOME}/.local/bin"
DO_BUILD=1
AUTOSTART=1
UNINSTALL=0

usage() {
  echo "Usage: $0 [--no-build] [--no-autostart] [--bin-dir DIR] [--uninstall]"
}

while [ $# -gt 0 ]; do
  case "$1" in
    --no-build) DO_BUILD=0 ;;
    --no-autostart) AUTOSTART=0 ;;
    --bin-dir)
      [ $# -ge 2 ] || { usage >&2; exit 2; }
      BIN_DIR="$2"
      shift
      ;;
    --uninstall) UNINSTALL=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_BUNDLE="/Applications/DeskLux.app"
BUNDLE_ID="us.thisness.desklux"
PLIST_SRC="${SCRIPT_DIR}/launchagents/${BUNDLE_ID}.plist"
PLIST_DST="${HOME}/Library/LaunchAgents/${BUNDLE_ID}.plist"
GUI_DOMAIN="gui/$(id -u)"

# name -> path inside the bundle
HELPERS=(
  "desk-off:${APP_BUNDLE}/Contents/Resources/bin/desk-off"
  "desk-brightness:${APP_BUNDLE}/Contents/Resources/bin/desk-brightness"
  "display-off-kbd:${APP_BUNDLE}/Contents/Helpers/display-off-kbd"
)

if [ "$UNINSTALL" -eq 1 ]; then
  if [ -f "$PLIST_DST" ]; then
    echo "==> Unloading and removing LaunchAgent ${BUNDLE_ID}..."
    launchctl bootout "$GUI_DOMAIN" "$PLIST_DST" 2>/dev/null || true
    rm -f "$PLIST_DST"
  fi
  for entry in "${HELPERS[@]}"; do
    name="${entry%%:*}"
    target="${entry#*:}"
    link="${BIN_DIR}/${name}"
    if [ -L "$link" ] && [ "$(readlink "$link")" = "$target" ]; then
      echo "==> Removing link ${link}"
      rm -f "$link"
    fi
  done
  echo "==> Done. ${APP_BUNDLE} and ~/.config/desk-brightness were left in place."
  exit 0
fi

if [ "$DO_BUILD" -eq 1 ]; then
  "${SCRIPT_DIR}/DeskLux/build.sh" --with-display-off
fi
[ -x "${APP_BUNDLE}/Contents/MacOS/DeskLux" ] || { echo "${APP_BUNDLE} is missing; run without --no-build." >&2; exit 1; }

echo "==> Linking helpers into ${BIN_DIR}..."
mkdir -p "$BIN_DIR"
for entry in "${HELPERS[@]}"; do
  name="${entry%%:*}"
  target="${entry#*:}"
  link="${BIN_DIR}/${name}"
  if [ ! -x "$target" ]; then
    echo "    skipped ${name}: ${target} not found" >&2
    continue
  fi
  if [ -e "$link" ] && [ ! -L "$link" ]; then
    # An older hand-copied helper: keep it as a backup instead of silently replacing it.
    mv -f "$link" "${link}.pre-install"
    echo "    moved old ${link} to ${link}.pre-install"
  fi
  ln -sfn "$target" "$link"
  echo "    ${link} -> ${target}"
done

if [ "$AUTOSTART" -eq 1 ]; then
  echo "==> Installing LaunchAgent ${PLIST_DST}..."
  mkdir -p "$(dirname "$PLIST_DST")"
  install -m 0644 "$PLIST_SRC" "$PLIST_DST"
  launchctl bootout "$GUI_DOMAIN" "$PLIST_DST" 2>/dev/null || true
  launchctl bootstrap "$GUI_DOMAIN" "$PLIST_DST"
else
  echo "==> Launching ${APP_BUNDLE} (no LaunchAgent, --no-autostart)..."
  open -a "$APP_BUNDLE"
fi

echo
echo "Installed DeskLux:"
echo "  app:        ${APP_BUNDLE}"
echo "  helpers:    ${BIN_DIR}/desk-off, desk-brightness, display-off-kbd (links into the app)"
if [ "$AUTOSTART" -eq 1 ]; then echo "  autostart:  ${PLIST_DST}"; fi
case ":${PATH}:" in
  *":${BIN_DIR}:"*) ;;
  *) echo "Note: ${BIN_DIR} is not on PATH; add it to use desk-off and desk-brightness from a shell." ;;
esac
echo "Optional: Hammerspoon bindings in ${SCRIPT_DIR}/hammerspoon/desklux.lua, Raycast scripts in ${SCRIPT_DIR}/raycast."
echo "Grant Accessibility and Input Monitoring to DeskLux (and Hammerspoon if used) when macOS asks."
