# Badlook

A desktop email client for Windows and Linux, built with Avalonia and .NET 10.
Badlook connects directly to your IMAP and SMTP servers and keeps a local copy of
your mail, so you can read and search it offline.

> **Work in progress.** Badlook is under active development. Expect rough edges as features and the interface evolve.

![Badlook in dark mode showing a unified inbox, two fictional accounts and an open message with a PDF attachment](docs/images/unified.png)

## Features

- Manage multiple accounts in one inbox or browse their folders separately.
- Search synced mail by sender, subject, date, attachment and more.
- Write rich-text messages, attach files and keep several drafts open with autosave.
- Block remote images until you choose to load them.
- Navigate with keyboard shortcuts and follow your Omarchy theme on Linux.

## Getting started

Install the .NET 10 SDK. On Windows, rich-text editing uses WebView2. On Linux,
install libsecret and a Secret Service keyring for passwords, plus WebKitGTK 4.1
for rich-text editing. Without WebKitGTK, the editor falls back to plain text.

On Ubuntu, including WSLg, install the Linux dependencies with this command.

```bash
sudo apt install gnome-keyring libsecret-tools libwebkit2gtk-4.1-0
```

From the repository root, run the app.

```bash
dotnet run --project src/Badlook.UI
```

Choose **Add account**, select a provider or enter your server settings, then click
**Save** to test both connections. Gmail requires an app password. Badlook stores
passwords in Windows Credential Manager or your Linux keyring. OAuth is not yet supported.

Press **?** in the inbox for keyboard shortcuts.

## Back up and recover a profile

Mail, attachments, drafts and settings are unencrypted on disk. Use a separate
OS login, screen lock and encrypted storage. Check permissions on existing profile
directories and backups, including roaming settings on Windows. Set a retention
period and remove expired copies. Removing an account does not erase backups.

Close Badlook and run these commands from the repository root. Choose new directory
names under an existing private directory on encrypted storage.

```sh
dotnet run --project tools/Badlook.Profile -- --default /private/backup
dotnet run --project tools/Badlook.Profile -- /private/backup /private/recovery
```

`--default` reads the standard OS locations. For a test profile, pass its directory
instead. The tool ignores `.env` and `BADLOOK_DATA_DIR`. It checks the SQLite copy
using the matching schema version and copies settings if present. Passwords, open
attachment copies and browser data are excluded. Both commands work offline.

Keep the original and backup intact. Disconnect the network before opening the
recovery copy with `BADLOOK_DATA_DIR` set to its full path. Review drafts, uncertain
sends and pending moves or deletions before reconnecting or entering credentials.
Sync can replay queued changes. Use only backups you trust.

## License

Badlook is licensed under the [GNU General Public License, version 3 only](LICENSE)
(`GPL-3.0-only`). Third-party components retain their own licenses. See the
[editor notices](src/Badlook.UI/Editor/THIRD-PARTY-NOTICES.txt) for Squire and DOMPurify.
