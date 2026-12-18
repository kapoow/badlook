# Helpers for driving Badlook on the private display. Source it: `source tools/ui/ui.sh`
#   shot NAME          capture the Badlook window to screenshots/ui/NAME.png (prints the path)
#   click X Y [WAIT]   click at window-relative X,Y, then wait (default 0.6 s)
#   typetext TEXT      type into whatever has focus
#   key KEYS...        press keys (xdotool names: Return, ctrl+b, shift+Home, ...)
# Coordinates come from the screenshots: the window is captured at its real size.

export DISPLAY="${DISPLAY_OVERRIDE:-:${BADLOOK_UI_DISPLAY:-99}}"
UI_SHOTS="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/screenshots/ui"
mkdir -p "$UI_SHOTS"

badlook_window() { xdotool search --name '^Badlook$' 2>/dev/null | head -1; }

wait_for_badlook() {
    for _ in $(seq 1 60); do
        W="$(badlook_window)"
        [ -n "$W" ] && { sleep 3; echo "Badlook window: $W"; return 0; }
        sleep 1
    done
    echo "No Badlook window on $DISPLAY" >&2
    return 1
}

shot() {
    W="$(badlook_window)"
    xwd -id "$W" -silent | convert xwd:- "$UI_SHOTS/$1.png" && echo "$UI_SHOTS/$1.png"
}

click() {
    W="$(badlook_window)"
    xdotool windowactivate --sync "$W" 2>/dev/null || true
    xdotool mousemove --window "$W" "$1" "$2" click 1
    sleep "${3:-0.6}"
}

typetext() { xdotool type --delay 40 "$1"; }

key() { xdotool key "$@"; }

W="$(badlook_window)"
