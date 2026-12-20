# Test mail server

A throwaway Postfix + Dovecot server ([docker-mailserver](https://github.com/docker-mailserver/docker-mailserver))
for testing Badlook against a real IMAP/SMTP server without touching real mailboxes.

```bash
tools/testmail/reset.sh           # wipe, start and seed (also the first-time setup)
tools/testmail/reset.sh --empty   # wipe and start without seed messages
tools/testmail/reset.sh --down    # stop and delete its mail
```

Needs Docker (Docker Engine in WSL, or Docker Desktop), `openssl` and `python3`.

The container has no restart policy, so it stops when Docker restarts (e.g. after a Docker update).
`docker start badlook-testmail` brings it back with its mail; `reset.sh` starts over.

| | |
|---|---|
| Accounts | `alice@badlook.test`, `bob@badlook.test`, password `badlook-test` |
| IMAP | `localhost` 3993 (SSL/TLS) or 3143 (STARTTLS) |
| SMTP | `localhost` 3465 (SSL/TLS) or 3587 (STARTTLS) |
| Capabilities | CONDSTORE, QRESYNC, UIDPLUS, MOVE, SPECIAL-USE, IDLE |

- It listens on `127.0.0.1` only, and Postfix bounces anything not addressed to `badlook.test`, so
  nothing can reach the internet. Mail between Alice and Bob is delivered normally.
- Seed messages (`seed.py`): Swedish text, an HTML newsletter with a remote image and a script (neither
  may run), a message with attachments, read/unread/flagged states, and `Projekt` with a subfolder `Projekt.2026`.
  `seed.py` also has helpers (`imap`, `append`, `send`) for scripting changes "from another computer".
- The server uses a self-signed certificate (`docker-data/ssl/cert.pem`, kept across resets). Badlook only
  trusts it with a dev flag in `.env`: `BADLOOK_DEV_TRUSTED_CERT=<absolute path to cert.pem>`. Only that exact
  certificate is accepted, and the host name is still checked.
- Everything it stores is under `docker-data/` (gitignored).

## Running Badlook against it

Use a separate data directory, so the test accounts never mix with your real mail cache and settings:

```bash
BADLOOK_DATA_DIR=tools/testmail/docker-data/badlook BADLOOK_DEV_TRUSTED_CERT=$PWD/tools/testmail/docker-data/ssl/cert.pem dotnet run --project src/Badlook.UI
```

Each profile path uses separate system keyring entries. After moving a profile or upgrading
from shared keys, re-enter test passwords or rerun the helper below.

To add Alice and Bob to that profile without the dialog (connection test, password to the system keyring,
account row to the profile's database, the same steps as the dialog):

```bash
dotnet run tools/testmail/AddTestAccounts.cs
```

Or add them in the app with the "Other" preset: IMAP `localhost` 3993 SSL/TLS, SMTP `localhost` 3465 SSL/TLS.
Screenshots of the test profile: `BADLOOK_DATA_DIR=tools/testmail/docker-data/badlook dotnet run --project tools/Badlook.Screenshots -- unified`.
The profile survives `reset.sh`; after a reset the server's UIDVALIDITY changes and Badlook rebuilds its folders.
Delete `docker-data/badlook` to start the profile over.
