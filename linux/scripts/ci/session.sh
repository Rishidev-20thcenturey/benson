#!/usr/bin/env bash
# Runs inside "dbus-run-session" on an Xvfb display. Starts a window manager, the accessibility bus
# and a keyring, then checks Benson's Linux platform layer end to end:
#   capture, pointer, frontmost window, AT-SPI tree, typing into a GTK field, pressing a button,
#   the Secret Service keyring, the GStreamer capture bindings, the MCP server, the --run argument
#   checks, and the desktop app itself (top bar window, global shortcut, single-instance commands).
set -uo pipefail

BENSON="$1"
OUT="${2:-smoke-out}"
mkdir -p "$OUT"
fail=0
check() { if [ "$1" -eq 0 ]; then echo "PASS: $2"; else echo "FAIL: $2"; fail=1; fi; }

export NO_AT_BRIDGE=0
export GTK_A11Y=atspi
# Wake the accessibility bus (D-Bus activation starts at-spi-bus-launcher and the registry).
gdbus call --session --dest org.a11y.Bus --object-path /org/a11y/bus --method org.a11y.Bus.GetAddress >/dev/null 2>&1 || true
# A login keyring, created and unlocked the way PAM does it at login (--login reads the password from stdin).
printf 'benson-ci' | gnome-keyring-daemon --daemonize --login > /dev/null 2>&1 || true
eval "$(gnome-keyring-daemon --start --components=secrets 2>/dev/null)" || true
openbox --sm-disable >/dev/null 2>&1 &
sleep 1.5

# --- platform checks against a GTK window ---
python3 "$(dirname "$0")/smoke_app.py" > "$OUT/app.out" 2> "$OUT/app.err" &
APP=$!
for _ in $(seq 1 40); do xdotool search --name "Benson smoke" >/dev/null 2>&1 && break; sleep 0.25; done
WID="$(xdotool search --name "Benson smoke" | head -n 1)"
xdotool windowactivate --sync "$WID" >/dev/null 2>&1 || true
sleep 1

"$BENSON" --self-test --json --type "benson-smoke-42" --keyring --gstreamer \
  --require session,platform,capture,pointer,frontmost,atspi,typing,keyring,gstreamer | tee "$OUT/self-test.json"
check "${PIPESTATUS[0]}" "self-test: capture, pointer, frontmost, AT-SPI, typing, keyring, GStreamer"

"$BENSON" --self-test --json --press "Submit" --require atspi,press | tee "$OUT/self-test-press.json"
check "${PIPESTATUS[0]}" "self-test: press a button through AT-SPI"

wait_ok=1
for _ in $(seq 1 40); do if ! kill -0 "$APP" 2>/dev/null; then wait_ok=0; break; fi; sleep 0.25; done
kill "$APP" 2>/dev/null || true
typed="$(tr -d '\n' < "$OUT/app.out")"
echo "GTK app received: '$typed'"
[ "$wait_ok" -eq 0 ] && [ "$typed" = "benson-smoke-42" ]
check $? "typed text reached the GTK field and Submit was pressed"

# --- MCP server ---
INIT='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}'
LIST='{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
SHOT='{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"benson_screenshot","arguments":{}}}'
printf '%s\n%s\n%s\n' "$INIT" "$LIST" "$SHOT" | timeout 60 "$BENSON" --mcp > "$OUT/mcp.out" 2> "$OUT/mcp.err"
grep -q '"benson-linux"' "$OUT/mcp.out"
check $? "MCP initialize names benson-linux"
grep -q '"benson_click"' "$OUT/mcp.out"
check $? "MCP tools/list"
grep -q '"image/jpeg"' "$OUT/mcp.out"
check $? "MCP screenshot returns a JPEG"

# --- headless run argument and environment checks (no key, no network) ---
env -u BENSON_API_KEY "$BENSON" --run "open the settings" --json > "$OUT/run-nokey.out" 2>&1
code=$?
[ "$code" -eq 2 ] && grep -q "BENSON_API_KEY" "$OUT/run-nokey.out"
check $? "--run without a key exits 2 and says why"
"$BENSON" --run "x" --max-turns 0 > "$OUT/run-badturns.out" 2>&1
[ $? -eq 2 ]
check $? "--run rejects a bad --max-turns"

# --- the desktop app ---
APPHOME="$(mktemp -d)"
mkdir -p "$APPHOME/run"
chmod 700 "$APPHOME/run"
HOME="$APPHOME" XDG_RUNTIME_DIR="$APPHOME/run" "$BENSON" > "$OUT/app-gui.log" 2>&1 &
GUI=$!
found=1
for _ in $(seq 1 60); do
  if xdotool search --name "^Benson$" >/dev/null 2>&1; then found=0; break; fi
  sleep 0.5
done
check $found "desktop app shows its top bar"
sleep 2
BAR="$(xdotool search --onlyvisible --name "^Benson$" 2>/dev/null | head -n 1)"
if [ -n "$BAR" ]; then
  eval "$(xdotool getwindowgeometry --shell "$BAR")"
  center=$((X + WIDTH / 2))
  echo "Top bar at x=$X, width $WIDTH, center $center (screen center 640)"
  [ "$center" -gt 610 ] && [ "$center" -lt 670 ]
  check $? "top bar is centered at the top of the screen"
else
  check 1 "top bar is centered at the top of the screen"
fi
import -window root "$OUT/desktop.png" 2>/dev/null || true
kill -0 "$GUI" 2>/dev/null
check $? "desktop app keeps running"

# The command-bar shortcut is a global X11 grab; the bar takes focus when it opens.
xdotool key --clearmodifiers ctrl+shift+space
sleep 1.5
active="$(xdotool getactivewindow getwindowname 2>/dev/null || true)"
echo "Active window after the shortcut: '$active'"
[ "$active" = "Benson" ]
check $? "Ctrl + Shift + Space opens the command bar"
import -window root "$OUT/command-bar.png" 2>/dev/null || true
xdotool key Escape

# A second launch hands over to the running app instead of starting another.
HOME="$APPHOME" XDG_RUNTIME_DIR="$APPHOME/run" timeout 20 "$BENSON" --settings
check $? "second launch forwards to the running app"
HOME="$APPHOME" XDG_RUNTIME_DIR="$APPHOME/run" timeout 20 "$BENSON" --quit
stopped=1
for _ in $(seq 1 40); do if ! kill -0 "$GUI" 2>/dev/null; then stopped=0; break; fi; sleep 0.25; done
check $stopped "benson --quit stops the app"
kill "$GUI" 2>/dev/null || true
wait "$GUI" 2>/dev/null
echo "Desktop app exit code: $?"
cp "$APPHOME/.local/share/Benson/Logs/events.log" "$OUT/app-events.log" 2>/dev/null || true
if [ -s "$APPHOME/.local/share/Benson/Logs/crash.log" ]; then
  cp "$APPHOME/.local/share/Benson/Logs/crash.log" "$OUT/app-crash.log"
  echo "--- crash.log ---"
  cat "$OUT/app-crash.log"
fi
! grep -q "fatal" "$OUT/app-crash.log" 2>/dev/null
check $? "desktop app quits without an unhandled exception"

exit $fail
