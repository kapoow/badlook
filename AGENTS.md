# AGENTS.md

## Project

Badlook is a cross-platform desktop email and calendar client built with Avalonia and .NET.

It is built for personal use and for small teams. Every user runs their own
copy of the app with their own local database. There is no Badlook server, no shared
backend and no SaaS: the app talks directly to standard IMAP/SMTP (mail) and CalDAV
(calendar) servers.

See `ROADMAP.md` for goals, phases and open decisions.

## Tech Stack

- C# / .NET 10
- Avalonia UI 12 (Fluent theme, CommunityToolkit.Mvvm)
- SQLite via Microsoft.Data.Sqlite
- MailKit / MimeKit for IMAP and SMTP
- Avalonia.HtmlRenderer for HTML mail (no script execution), behind HtmlSanitizer (allowlist cleaning, in Core)
- Compose editor: Squire + DOMPurify in a NativeWebView (WebView2 on Windows, WebKitGTK 4.1 on Linux)
- Planned: CalDAV over `HttpClient` + Ical.Net for iCalendar parsing

## Solution Layout

Project references:

```text
Badlook.UI          → Sync, Mail, Storage, Credentials, Core   (composition root)
Badlook.Sync        → Core                                     (only Core interfaces)
Badlook.Credentials → Core
Badlook.Mail        → Core
Badlook.Storage     → Core
Badlook.Core        → (nothing)
```

- `src/Badlook.Core`
  - Domain models (`MailAccount`, `MailFolder`, `MailMessage`, `EmailAddress`)
  - Interfaces: repositories, `ICredentialStore`, `IMailServerConnector`, `IMailSender`, `IAppSettingsStore`
  - Pure mail logic: `EmailAddressList` (parse/format address lists), `MailComposer` (reply/forward drafts),
    `MailHtml` (HTML ↔ plain text, the editable body of an HTML mail, the document a message is sent as),
    `FolderRoles` (which folder is Sent/Drafts/Trash/Archive/Spam),
    `NewMessageSender` (which account a new message starts from),
    `RemoteContent` (what HTML mail may load or open: only inline `data:` images, only http/https/mailto links;
    `PrepareForDisplay` cleans mail HTML with HtmlSanitizer against an allowlist before the reader sees it;
    remote images only when the reader asks, and `IsPublicAddress` decides what mail may make Badlook connect to),
    `MailingList` (List-Unsubscribe / List-Unsubscribe-Post: one-click, web page or mailto)
  - `AppSettings`: app-wide user preferences
  - No dependencies on Avalonia, MailKit or SQLite (HtmlSanitizer/AngleSharp, pure .NET, is the one package)

- `src/Badlook.Mail`
  - The only project that references MailKit/MimeKit
  - Implements `IMailServerConnector` / `IMailServerConnection` (IMAP) and `IMailSender` (SMTP)
  - Maps MailKit/MimeKit objects into Core models (`RemoteMailFolder`, `RemoteMailMessage`)
  - `ServerCertificatePolicy`: normal TLS validation, plus (dev only) one exact trusted test-server certificate

- `src/Badlook.Storage`
  - The only project that references SQLite
  - Schema migrations (`Database/Migrations/SqliteMigrations.cs`), repositories, local cache persistence
  - `JsonAppSettingsStore`: user settings as a JSON file, kept apart from the mail database
  - SQLite FTS5 indexes synced mail for search. The parser lives in Core (MailSearch).

- `src/Badlook.Credentials`
  - `SystemCredentialStore` (`ICredentialStore`): passwords in Windows Credential Manager (`advapi32` Cred*)
    or the Linux Secret Service keyring (`libsecret` P/Invoke), keyed by email address and cached in memory
  - No third-party packages; tested with a fake backend in `tests/Badlook.Credentials.Tests`

- `src/Badlook.Sync`
  - Sync orchestration between servers and the local store
  - Works only against Core interfaces (repositories, `IMailServerConnector`, `ICredentialStore`), so it is testable with fakes
  - `MailSyncService` (server → local), `MailFlagService` (local flag changes → offline queue → server),
    `MailSendService` (SMTP send + copy to the Sent folder), `MailMoveService` (archive/delete/move with an
    offline queue), `FolderRoleService` (user-chosen special folders), `MailDraftService` (drafts saved locally, then
    to the Drafts folder), `MailAttachmentService` (stored attachments, fetched from the server for older
    messages), `AccountSetupService` (test connection, add/edit/remove accounts, one-time .env import),
    `BackgroundSyncWorker` (interval + on-demand
    sync while the app is open; never two syncs at once)
  - HTTP for addresses that come from mail, always through `PublicWebClient` (public addresses only, no cookies,
    no proxy): `RemoteImageService` (images the reader chose to show) and `UnsubscribeService` (one-click POST)
  - Must not reference MailKit or SQLite

- `src/Badlook.UI`
  - Avalonia views and viewmodels
  - Composition root: wires Storage, Mail and Sync together in `ApplicationBootstrapper`
  - Viewmodels use Sync services and repositories, never `Badlook.Mail` types
  - `Views/MailHtmlView`: the only way to show mail HTML (blocks images, stylesheets, frames and unsafe links)
  - `Views/Editor/HtmlEditor`: the compose editor, its page in `Editor/` (copied next to the app).
    `LinuxWebKit` does what NativeWebView leaves out on Linux (focus for the caret, spell checking)
  - `.env` is only read for dev flags and the one-time import of old `.env` accounts (`EnvironmentAccountReader`)

- `tests/Badlook.Core.Tests`
  - xUnit tests for pure Core logic (address lists, reply/forward drafts)

- `tests/Badlook.Storage.Tests`
  - xUnit tests for the SQLite layer and migrations

- `tests/Badlook.Credentials.Tests`
  - xUnit tests for the credential store's caching, against an in-memory backend

- `tests/Badlook.Sync.Tests`
  - xUnit tests for sync logic against an in-memory fake mail server (`FakeMailServer`) and a real temp SQLite database

- `tests/Badlook.UI.Tests`
  - Headless (Avalonia.Headless + Skia) tests of UI pieces; `MailHtmlViewTests` renders hostile HTML against a
    local HTTP server and asserts nothing is requested

Planned: `src/Badlook.Calendar` for CalDAV, the calendar counterpart of `Badlook.Mail`.

## Architecture Rules

- The UI reads and writes the local SQLite store. It never talks to IMAP, SMTP or CalDAV directly.
- Remote servers are sync sources, not live UI backends. All mail and calendar data goes through SQLite.
- MailKit/MimeKit references stay inside `Badlook.Mail`.
- SQLite references stay inside `Badlook.Storage`.
- `Badlook.Core` stays free of infrastructure dependencies.
- Credentials are always resolved through `ICredentialStore`, never read ad hoc from the environment,
  and never stored in SQLite, settings.json or logs.
- Local changes (e.g. read state) are applied locally first, then pushed to the server; a failed push must not lose the local change.
- Never execute remote content: no scripts in HTML mail, no automatic remote image loading (only after the
  reader clicks "Show images", downloaded by `RemoteImageService`, never by the renderer).
  Show mail HTML only through `MailHtmlView`, never a bare `HtmlLabel`/`HtmlPanel`: HtmlRenderer on its own
  downloads images and stylesheets, fetches `<iframe>` addresses (oEmbed), reads local files and network shares,
  and opens any link with the system launcher.
  The compose editor runs only its own bundled scripts (CSP), and DOMPurify cleans all HTML it is given.
- Prefer small, testable services with constructor-injected dependencies.
- Schema changes are always a new entry in `SqliteMigrations.All` (next version number). Never edit a committed migration.
- App-wide user preferences go in `AppSettings` (JSON file), not in SQLite, so deleting the mail cache
  doesn't reset them. Settings refer to accounts by email address, not by database id.
  Per-account settings that belong to an account row (and go away with it) can live in SQLite.

## Development

```bash
dotnet build                          # build everything
dotnet test                           # run tests
dotnet run --project src/Badlook.UI   # run the app (from the repo root, so .env is found)
```

- To check UI changes visually, render the window off-screen and look at the PNGs:
  `dotnet run --project tools/Badlook.Screenshots -- --unread unified folder compose reply` (writes to `screenshots/`, gitignored).
  States: `unified`, `folder`, `search`, `compose`, `reply`, `drafts`, `expanded`, `discard`, `draftsfolder`, `attachments`, `settings`, `account`, `accountfolders`, `welcome`, `actions`. It uses a copy of the local database (SQLite backup, so it includes changes still in the WAL), reads but
  never writes `settings.json` (with automatic sync forced off), has no passwords (never asks the keyring),
  and never syncs or contacts a mail server. The compose editor can't render headless, so drafts show
  the plain-text fallback there.
- To test against a real IMAP/SMTP server without touching real mailboxes, use the local test server:
  `tools/testmail/reset.sh` (Docker; accounts `alice@badlook.test` / `bob@badlook.test`, password `badlook-test`,
  localhost only, never delivers outside `badlook.test`). The app trusts its self-signed certificate only with
  `BADLOOK_DEV_TRUSTED_CERT` in `.env`; see `tools/testmail/README.md`. Never test sending, moving or deleting on real accounts.
- `BADLOOK_DATA_DIR=<dir>` (dev flag) puts the database and `settings.json` in that directory instead of the real ones,
  and skips the `.env` account import, so test runs never touch the real mail cache or settings
  (passwords still go to the system credential store). Variables set in the shell override `.env`, so it works per run:
  `BADLOOK_DATA_DIR=tools/testmail/docker-data/badlook dotnet run --project src/Badlook.UI`. The screenshot tool honours it too.
- To drive the real app (e.g. the compose editor, which can't render headless), use the private X display, never
  the user's WSLg desktop (`:0`), so the user can keep working: `tools/ui/run-app.sh` (run in the background) starts
  `tools/ui/display.sh` (Xvfb + openbox on `:99`) and runs the app there on the test profile against tools/testmail.
  Then `source tools/ui/ui.sh` for `wait_for_badlook`, `shot NAME` (to `screenshots/ui/`), `click X Y`, `typetext`
  and `key`; coordinates are window-relative, read off the screenshots. `tools/ui/display.sh --stop` when done.
  `xdotool type` lowercases letters outside the US keymap (Å comes out as å); that is xdotool, not the app.
  Don't stop the app with `pkill -f Badlook.UI.dll`: it also matches the shell running the command.
- Accounts are added in the app (welcome screen, or Settings > Accounts); see `SYNC_SETUP.md`. Under WSL a
  keyring has to be installed once (`gnome-keyring`), as described there.
- On Linux the compose editor needs WebKitGTK 4.1 (Arch: `webkit2gtk-4.1`, Ubuntu: `libwebkit2gtk-4.1-0`),
  and spell checking hunspell dictionaries for Swedish and English (Arch: `hunspell-en_us`, Swedish from the
  AUR; Ubuntu: `hunspell-sv hunspell-en-us`). Without WebKitGTK drafts are written as plain text.
  Windows has what it needs (WebView2).
- `.env` (gitignored) only holds dev flags like `BADLOOK_SYNC_ON_STARTUP`; never commit it.
- The local database lives at `~/.local/share/Badlook/badlook.sqlite` on Linux (LocalApplicationData on Windows). Delete it to start fresh.
- User settings live at `~/.config/Badlook/settings.json` on Linux (`%APPDATA%\Badlook\settings.json` on Windows),
  edited through the Settings page (menu next to Badlook). Deleting the database keeps them; delete the file to reset them.
- Windows-specific parts (WebView2 editor, Credential Manager, paths) are checked with `SMOKE_TEST_WINDOWS.md`
  after platform-specific changes and before giving the team a build.
- Development happens on Windows and on Linux under WSL2/WSLg. Under WSLg the window frame is drawn by WSLg's Weston compositor and is not part of the app.

## Current State

Working:
- SQLite schema (accounts, folders, messages) with versioned migrations (`PRAGMA user_version`), and repositories
- Three-pane UI with folder icons, resizable panes, plain-text/HTML message view
- Account setup in the app: a welcome screen with "Add account" when there are none, and Settings > Accounts
  to add/edit/remove. The dialog has provider presets (Loopia, Gmail, Other), server/port/security
  (SSL/TLS or STARTTLS, never unencrypted), and tests IMAP+SMTP login before saving ("Save anyway" when it
  fails). Connection errors are `MailServerException`s with readable messages. Passwords are in the system
  credential store; an account without one fails its sync with "No password saved ...". Accounts from the
  old `.env` setup are imported once (`AppSettings.EnvironmentAccountsImported`)
- Sidebar with "All inboxes" (unified inbox, shown with 2+ accounts) and each account's folders;
  account colour markers in the unified list; compose has a From picker, replies default to the receiving account
- Each account syncs independently; one failing account doesn't stop the others
- Mail search across synced accounts and folders, including older mail. Enter runs a search, F3 finds
  text in the displayed list, Esc returns to the previous folder. See `SEARCH.md` for operators.
  When a regular sync reports a backlog, search offers to download the remaining history in batches.
- Incremental IMAP sync (manual "Sync" button and optional sync on startup): downloads only new
  messages (newest first, max 200 per folder per run), pulls read/flagged changes (CONDSTORE when
  the server supports it, full flag list otherwise), removes messages deleted on the server, and
  rebuilds a folder when its UIDVALIDITY changes
- Drafts (`drafts` table) saved locally 1.5 s after typing stops, then uploaded to the account's Drafts folder.
  Each server copy carries an `X-Badlook-Draft-Id` header; a save appends the new copy and removes older
  ones with the same id, so nothing tracks old UIDs and the other computer replaces the same copy.
  Open drafts reopen (minimized) on startup. X closes and keeps the draft, the trash icon deletes it (asks
  first), sending deletes it. Drafts not yet uploaded show in the Drafts folder from the local copy; failed
  uploads/removals are retried by the next sync. "Edit draft" continues a draft from the Drafts folder,
  including one written in webmail (replaced on the server once saved).
- Attachments: stored in SQLite (`attachments`, content as BLOBs) when sync downloads a message, so they
  work offline and go away with the message; messages synced before that fetch theirs from the server when
  first opened. The reader shows them as chips: click opens a temp copy with the default app (program files
  like .exe/.sh/.desktop are only saved, never opened), the arrow saves with a file picker. Composers attach
  files with the paperclip (copied in, kept in `draft_attachments`, uploaded with the draft; drafts with over
  1 MB of attachments upload after 30 s idle instead of every pause); a warning shows above 25 MB.
  Forward and "Edit draft" carry attachments over.
- Folder roles: the user's choice (account dialog > Server settings > Folders), else the role the server
  announces (SPECIAL-USE), else common names in English and Swedish (Sent Items, Papperskorg, ...);
  re-resolved on every sync. `folders.role` is the effective role, `server_role` what the server says,
  `role_source` where the role came from
- Archive, delete and move (reader toolbar, message context menu, Delete key): queued in
  `pending_message_moves` and pushed right away or by the next sync (after flag changes). The message
  stays stored in its old folder but hidden from lists and counts until the server confirms, then keeps
  its id/content/attachments under the new folder and UID (UIDPLUS) or is picked up by the target's sync.
  Archive creates and subscribes an "Archive" folder when the account has none; delete moves to Trash,
  and from Trash deletes for good after asking
- Read/unread changes saved locally, queued in `pending_flag_changes`, pushed immediately when possible
  and otherwise by the next sync (before server flags are pulled, which skip queued messages)
- Background sync every 5 minutes while the app is open (changeable in Settings, applied immediately); startup no
  longer waits for a sync, and the UI reloads only when a sync changed something
- Rich-text compose (bold, italic, underline, lists, quotes, links), sent as HTML with a plain-text
  alternative; replies and forwards keep the original's HTML (quoted, without its styles or inline images).
  Drafts keep the HTML (`drafts.body_html`, NULL for older plain-text drafts)
- Compose, reply, reply all and forward in floating drafts (Proton Mail style): several can be
  open at once along the bottom of the window, minimized to their title bar, or expanded; older drafts
  minimize when space runs out, replying to the same message again reopens its draft, and closing a
  changed draft asks first. Ctrl+Enter sends, Esc shrinks an expanded draft. Sent over SMTP with
  In-Reply-To/References threading headers, and a copy appended to the Sent folder over IMAP
- Inline Settings page (menu next to Badlook), stored in `settings.json`: which account a new message in
  All inboxes sends from (selected message's account by default, last used, a fixed account, or ask),
  and the sync interval

Known gaps:
- Folders deleted on the server stay listed locally. Synced subfolders appear in a flat list.
- One message at a time: no multi-select for archive/delete/move yet
- A message moved while offline shows up in its new folder only once the server has done the move
- No drag-and-drop of files onto a draft yet; no images, fonts or colours in the compose editor
- The editor's spell checking follows the system on Windows (add Swedish in Windows' language settings)
- Inline images in HTML mail (cid: parts) are not shown; they are not listed as attachments either
- Remote images are never shown (no "load images" button yet); forwarding keeps the original's remote `<img>` tags
- A draft edited on two computers at once: the last save wins
- Sent copies are always appended to Sent; providers that do this themselves (Gmail) would get duplicates
- Messages cached before schema version 3 have no stored To/Cc/Reply-To, so reply all only reaches the sender for them
- Logging is `Console.WriteLine`
- No push notifications: new mail appears on the next interval sync (IMAP IDLE would make it instant)

## Current Focus

See Phase 1 in `ROADMAP.md`.

## UI Direction

Modern but restrained: quiet surfaces, one accent colour, no decoration for its own sake.

- Colours come from the palette in `App.axaml` (`TextPrimaryBrush`, `DividerBrush`, `AccentBrush`, ...). Don't hard-code hex values in views.
- Reusable style classes in `App.axaml`: `Button.subtle` (toolbar buttons), `Button.accent` (primary action),
  `ListBox.quiet` (soft hover/selection), `ListBox.sidebar`, `TextBox.bare` (borderless compose fields),
  `Border.chip` (attachment chips), `Border.floating` (floating panel with shadow), `Border.panelHeader` (+ `.active`), `Button.onAccent` (icon buttons on an accent header),
  `Button.subtle.on` (a formatting button whose format is on).
- The compose editor is a native window on top of Avalonia's: nothing Avalonia draws in the window may
  overlap it (popups, menus and flyouts are separate windows and are fine). Hide the editor instead, as
  minimized drafts and drafts behind an expanded one do.
- Light theme only for now (`RequestedThemeVariant="Light"`); a dark palette is a later step.
- Show raw server names only as a fallback: standard folders are displayed as Inbox, Sent, Drafts, ...

Proton Mail / classic desktop mail style. A narrow app rail on the far left will switch
between Mail and Calendar once calendar work starts.

```text
┌──┬────────────┬──────────────────┬──────────────────────┐
│  │ Sidebar    │ Message List     │ Message View         │
│▣ │ accounts   │ search/filters   │ reading/composing    │
│▤ │ folders    │ inbox/threading  │                      │
└──┴────────────┴──────────────────┴──────────────────────┘
 app rail (Mail / Calendar)
```
