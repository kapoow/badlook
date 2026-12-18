#!/usr/bin/env bash
# Wipes the test mail server and starts it fresh, with the test accounts and seed messages.
#   ./reset.sh            reset and seed
#   ./reset.sh --empty    reset without seed messages
#   ./reset.sh --down     stop it and delete all its data
# The TLS certificate is kept across resets (so the app keeps trusting it); delete docker-data/ssl to renew it.
set -euo pipefail
cd "$(dirname "$0")"

PASSWORD="badlook-test"
ACCOUNTS=(alice@badlook.test bob@badlook.test)
DATA=docker-data

docker compose down --volumes --remove-orphans >/dev/null 2>&1 || true
# Mail files are owned by the container's users, so remove them from inside a container
if [ -d "$DATA" ]; then
    docker run --rm -v "$PWD/$DATA:/data" alpine:3.20 sh -c 'rm -rf /data/config /data/mail /data/state'
fi
if [ "${1:-}" = "--down" ]; then
    echo "Stopped and removed the test mail server"
    exit 0
fi

mkdir -p "$DATA/config" "$DATA/mail" "$DATA/state" "$DATA/ssl"

if [ ! -f "$DATA/ssl/cert.pem" ]; then
    openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=localhost" \
        -addext "subjectAltName=DNS:localhost,IP:127.0.0.1" \
        -keyout "$DATA/ssl/key.pem" -out "$DATA/ssl/cert.pem" 2>/dev/null
    chmod 644 "$DATA/ssl/key.pem"
    echo "Created a new TLS certificate: $PWD/$DATA/ssl/cert.pem"
fi

: > "$DATA/config/postfix-accounts.cf"
for account in "${ACCOUNTS[@]}"; do
    echo "$account|{SHA512-CRYPT}$(openssl passwd -6 "$PASSWORD")" >> "$DATA/config/postfix-accounts.cf"
done

# Never deliver to the internet: anything not for badlook.test bounces
cat > "$DATA/config/postfix-main.cf" <<'EOF'
default_transport = error:the Badlook test server only delivers to badlook.test
relay_transport = error:the Badlook test server only delivers to badlook.test
EOF

docker compose up -d --quiet-pull

printf "Waiting for the server"
for _ in $(seq 1 90); do
    if python3 -I - <<'EOF' 2>/dev/null
import socket, ssl
ctx = ssl.create_default_context(cafile="docker-data/ssl/cert.pem")
for port in (3993, 3465):
    with socket.create_connection(("localhost", port), timeout=2) as s, ctx.wrap_socket(s, server_hostname="localhost") as t:
        t.recv(64)
EOF
    then
        echo " ready"
        break
    fi
    printf "."
    sleep 1
done

if [ "${1:-}" != "--empty" ]; then
    python3 -I seed.py
fi

cat <<EOF

Test mail server is running on localhost:
  IMAP  3993 (SSL/TLS) or 3143 (STARTTLS)
  SMTP  3465 (SSL/TLS) or 3587 (STARTTLS)
  Accounts: ${ACCOUNTS[*]}  (password: $PASSWORD)
To let Badlook trust its certificate, add to .env:
  BADLOOK_DEV_TRUSTED_CERT=$PWD/$DATA/ssl/cert.pem
EOF
