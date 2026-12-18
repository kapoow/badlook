#!/usr/bin/env bash
# A private X display for driving Badlook (xdotool/xwd) without touching the real desktop:
# Xvfb draws into memory, openbox gives it normal focus and window activation.
#   tools/ui/display.sh          start it (does nothing if it's running) and print its DISPLAY
#   tools/ui/display.sh --stop   stop it
# Needs: sudo apt install xvfb openbox xdotool
set -euo pipefail

NUMBER="${BADLOOK_UI_DISPLAY:-99}"
DISPLAY_NAME=":$NUMBER"
STATE="${XDG_RUNTIME_DIR:-/tmp}/badlook-ui-$NUMBER"
mkdir -p "$STATE"

running() { xdpyinfo -display "$DISPLAY_NAME" >/dev/null 2>&1; }

stop_pid() {
    if [ -f "$STATE/$1.pid" ]; then
        kill "$(cat "$STATE/$1.pid")" 2>/dev/null || true
        rm -f "$STATE/$1.pid"
    fi
}

if [ "${1:-}" = "--stop" ]; then
    stop_pid openbox
    stop_pid xvfb
    echo "Stopped display $DISPLAY_NAME"
    exit 0
fi

if ! running; then
    # setsid: keep running after the shell that started it exits
    setsid Xvfb "$DISPLAY_NAME" -screen 0 1600x1000x24 -nolisten tcp >"$STATE/xvfb.log" 2>&1 &
    echo $! >"$STATE/xvfb.pid"
    for _ in $(seq 1 50); do running && break; sleep 0.1; done
    running || { echo "Xvfb didn't start; see $STATE/xvfb.log" >&2; exit 1; }

    DISPLAY="$DISPLAY_NAME" setsid openbox >"$STATE/openbox.log" 2>&1 &
    echo $! >"$STATE/openbox.pid"
    sleep 0.5
fi

echo "DISPLAY=$DISPLAY_NAME"
