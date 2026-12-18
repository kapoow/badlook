#!/usr/bin/env bash
# Builds Badlook and runs it on the private display (tools/ui/display.sh), on the test profile
# against the local test mail server (tools/testmail). Runs in the foreground; Ctrl+C stops it.
#   tools/ui/run-app.sh                  test profile, no sync on startup
#   BADLOOK_SYNC_ON_STARTUP=true tools/ui/run-app.sh
set -euo pipefail
cd "$(dirname "$0")/../.."

DISPLAY_NAME="$(tools/ui/display.sh | sed -n 's/^DISPLAY=//p')"
dotnet build src/Badlook.UI -v quiet -nologo | grep -E " error |warning CS" || true

# Only X11 on the private display: without this GTK (the compose editor) would pick WSLg's Wayland
# and show up on the real desktop
export DISPLAY="$DISPLAY_NAME"
unset WAYLAND_DISPLAY
export GDK_BACKEND=x11
export BADLOOK_DATA_DIR="${BADLOOK_DATA_DIR:-$PWD/tools/testmail/docker-data/badlook}"
export BADLOOK_DEV_TRUSTED_CERT="${BADLOOK_DEV_TRUSTED_CERT:-$PWD/tools/testmail/docker-data/ssl/cert.pem}"
export BADLOOK_SYNC_ON_STARTUP="${BADLOOK_SYNC_ON_STARTUP:-false}"

exec dotnet src/Badlook.UI/bin/Debug/net10.0/Badlook.UI.dll
