#!/usr/bin/env bash
# Linux only. Requires dbus-run-session, gdbus, gnome-keyring-daemon and libsecret.
set -euo pipefail
cd "$(dirname "$0")"
umask 077
root=$(mktemp -d /tmp/badlook-keyring.XXXXXXXX)
trap 'rm -rf -- "$root"' EXIT
dotnet build CheckKeyring.cs --artifacts-path "$root/build" -o "$root/app"
cd "$root"
mkdir home data config cache runtime
# No service directories: D-Bus must not auto-start the desktop's Secret Service.
cat >bus.conf <<'EOF'
<busconfig>
  <type>session</type><listen>unix:tmpdir=/tmp</listen>
  <policy context="default">
    <allow send_destination="*"/><allow receive_sender="*"/><allow own="*"/>
  </policy>
</busconfig>
EOF

for phase in first restart; do
    env -i PATH="$PATH" USER="$(id -un)" HOME="$root/home" LANG=C.UTF-8 BADLOOK_TEST_KEYRING="$root" \
        XDG_DATA_HOME="$root/data" XDG_CONFIG_HOME="$root/config" XDG_CACHE_HOME="$root/cache" \
        XDG_RUNTIME_DIR="$root/runtime" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        dbus-run-session --config-file="$root/bus.conf" -- bash -se -- "$phase" <<'EOF'
probe() { timeout 15 dotnet app/CheckKeyring.dll "$1"; }
if [[ $1 == first ]]; then probe missing; fi
printf '%s' test-only | gnome-keyring-daemon --foreground --unlock --components=secrets \
    --control-directory="$XDG_RUNTIME_DIR/keyring" &
daemon=$!
trap 'kill "$daemon" 2>/dev/null || true; wait "$daemon" || true' EXIT
gdbus wait --session --timeout 10 org.freedesktop.secrets
if [[ $1 == first ]]; then
    probe save
    gdbus call --session --dest org.freedesktop.secrets --object-path /org/freedesktop/secrets \
        --method org.freedesktop.Secret.Service.Lock "['/org/freedesktop/secrets/collection/login']"
    probe locked
else
    probe retry
fi
EOF
done
