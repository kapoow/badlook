# Account and Sync Setup

## Adding an account

Start Badlook and click **Add account** (or open the menu next to Badlook > Settings > Accounts > Add account).

1. Enter your name, email address and password.
2. Pick the provider. **Loopia (web hotel)** fills in `mailcluster.loopia.se` (IMAP 993, SMTP 465, SSL/TLS);
   **Gmail** fills in Google's servers. For anything else choose **Other** and enter the servers under
   **Server settings** (a first guess is `imap.<domain>` / `smtp.<domain>`).
3. Click **Save**. Badlook logs in to both servers first; if that fails it shows why
   (wrong password, server not found, ...) and offers **Save anyway**, e.g. when you are offline.

Accounts can be edited or removed later under Settings > Accounts. Removing an account deletes its
mail from this computer only; nothing changes on the server.

Gmail needs an app password (Google account > Security > 2-Step Verification > App passwords).
Outlook.com / Microsoft 365 are not supported: they only allow OAuth sign-in for IMAP/SMTP.

## Where passwords are kept

Never in Badlook's files. They go to the operating system's credential store:

- **Windows**: Windows Credential Manager (Control Panel > Credential Manager > Windows Credentials,
  entries named `Badlook:you@example.com`).
- **Linux**: the Secret Service keyring (gnome-keyring, KWallet), in the default "login" collection.
  A desktop session unlocks it at login.

### WSL (WSLg)

WSL has no keyring running by default. Install one once:

```bash
sudo apt install -y gnome-keyring libsecret-tools
```

With systemd enabled in WSL, the keyring starts on demand. The first time a password is saved, a
window asks you to create a password for the "login" keyring; after each WSL restart the first
access shows a prompt to unlock it. Check that it works with:

```bash
printf 'test' | secret-tool store --label=test service badlook-test && secret-tool lookup service badlook-test && secret-tool clear service badlook-test
```

Without a keyring, Badlook can't save passwords: the account dialog and sync say so.

## Moving from the old .env setup

Accounts used to be configured in `.env`. The first start of a version with account setup imports
them (accounts into the database, passwords into the credential store) and remembers that in
`settings.json`. After that `.env` is not read for accounts, and the `BADLOOK_ACCOUNT_*` and
`BADLOOK_..._USERNAME/_PASSWORD` lines can be deleted. If a password couldn't be stored (no keyring
yet), the import is tried again on the next start.

## Sync

- Badlook syncs every 5 minutes while it is open; change it under Settings > Sync, or click **Sync**.
- `BADLOOK_SYNC_ON_STARTUP=true` in `.env` (or the environment) syncs right after startup.
  The window shows local mail immediately; the sync runs in the background.

Read/unread changes and drafts are saved locally first and sent to the server right away when
possible; otherwise the next sync sends them before pulling server changes, so nothing is lost offline.

## Troubleshooting

- "No password saved for ...": edit the account in Settings > Accounts and enter the password.
- "The keyring refused the request ...": the keyring isn't running or stayed locked (see WSL above).
- "The keyring is locked ...": the passwords are saved, but the keyring stayed locked (the unlock prompt
  was dismissed or never showed). Unlock it, e.g. with `secret-tool lookup account <address>`, and sync again.
- Check that IMAP is enabled for the mailbox, and watch the console output for details.
