#!/usr/bin/env bash
# Starts Xvfb and a D-Bus session, then runs session.sh. Usage: run_smoke.sh <path to Benson> [output dir]
set -euo pipefail
BENSON="$(readlink -f "$1")"
OUT="$(readlink -f "${2:-smoke-out}")"
HERE="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$OUT"
export DISPLAY=:99
Xvfb :99 -screen 0 1280x800x24 -nolisten tcp > "$OUT/xvfb.log" 2>&1 &
XVFB=$!
trap 'kill $XVFB 2>/dev/null || true' EXIT
for _ in $(seq 1 40); do xdpyinfo >/dev/null 2>&1 && break; sleep 0.25; done
export XDG_SESSION_TYPE=x11
export XDG_CURRENT_DESKTOP=openbox
dbus-run-session -- bash "$HERE/session.sh" "$BENSON" "$OUT"
