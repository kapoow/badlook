# Badlook Roadmap

Cross-platform desktop email and calendar client for personal use and a small office team.

## Goals

- Fast, lightweight, keyboard-friendly desktop app
- Multiple accounts with a unified inbox
- Local-first: everything cached in SQLite, usable offline
- IMAP/SMTP mail
- CalDAV calendar
- Windows + Linux

## Target Setup

```text
┌──────────────────────────┐        ┌─────────────────────────────┐
│ Badlook (each user's PC) │──IMAP──► Web hotel mail (shared host) │
│  local SQLite store      │──SMTP──►                             │
│                          │        └─────────────────────────────┘
│                          │        ┌─────────────────────────────┐
│                          │─CalDAV─► Nextcloud on a small VPS    │
└──────────────────────────┘        │ (Hetzner or similar)        │
                                    └─────────────────────────────┘
```

- Mail stays with the configured IMAP and SMTP provider.
- Calendars come from a self-hosted Nextcloud (CalDAV), shared calendars set up in Nextcloud.
- Badlook has no server component. Each team member installs the app and adds their own accounts.
- Development uses the local test server in `tools/testmail`.

## Architecture

```text
IMAP/SMTP servers        CalDAV server
       │                       │
  Badlook.Mail          Badlook.Calendar (planned)
       └───────┬───────────────┘
          Badlook.Sync
               │
        Badlook.Storage (SQLite)
               │
     ViewModels / Badlook.UI
```

The UI only ever reads and writes the local store. Sync services move data between the
store and the servers. Layer rules live in `AGENTS.md`.

## Done

- Solution structure, Core models, SQLite schema and repositories
- Three-pane Avalonia UI with folder icons and resizable panes
- HTML/plain-text message rendering (Avalonia.HtmlRenderer, no scripts)
- IMAP folder and message sync, including nested personal folders, manual and on startup
- [Local mail search](SEARCH.md) with SQLite FTS5, filters, paged results and optional history download
- Read/unread state pushed back to IMAP
- Dev account configuration via `.env`
- Versioned schema migrations (`PRAGMA user_version` + ordered migration steps)
- Incremental IMAP sync: UIDVALIDITY + CONDSTORE checkpoints per folder, server flag changes
  and deletions pulled into the local store
- SMTP sending with plain-text compose, reply, reply all and forward; copy saved to Sent
- Multiple accounts and a unified inbox (accounts from `.env` for now)
- Background sync worker (interval while the app is open) and an offline queue for read/unread changes
- Inline Settings page backed by a JSON settings file: default sender for new messages in All inboxes, sync interval
- Floating compose drafts: several at once, minimize to a bar, expand, confirm before discarding changes
- Drafts saved locally and to the server's Drafts folder (autosave, reopen at startup, continue from Drafts)
- Attachments: stored with synced mail (offline), open/save from the reader, attach when composing, kept with drafts and forwards
- Account setup dialog (provider presets, host/port/security, test connection), passwords in Windows
  Credential Manager or the Linux Secret Service keyring; old .env accounts imported once
- Folder roles from the server (SPECIAL-USE), common names, or the user's choice per account
- Archive, delete and move between folders (offline queue; Archive folder created when missing)
- Rich-text compose (Squire in a native web view), HTML sending with a plain-text alternative, replies
  and forwards that keep the original's formatting
- Remote images on request ("Show images", per message, public internet addresses only) and unsubscribe from
  mailing lists (one-click RFC 8058 POST, the list's web page, or a prepared mailto draft)

## Phase 1: Solid mail foundation

- IMAP IDLE for instant new-mail updates while the app is open
- Replace `Console.WriteLine` with real logging

## Phase 2: Sending and acting on mail

- Per-account setting for whether the server saves sent mail itself (Gmail) to avoid duplicates

## Phase 3: Team readiness

- Installer/packaging for Windows and Linux, plus a simple update story for the team

## Phase 4: Calendar (CalDAV)

- `Badlook.Calendar` project: CalDAV discovery, calendar listing, event sync
  (ctag/ETag, or sync-token per RFC 6578 where Nextcloud supports it)
- iCalendar parsing/generation with Ical.Net
- Calendar tables in SQLite, same local-first rules as mail
- Calendar UI: app rail switch, day/week/month views, create/edit events
- Meeting invitations in mail (`text/calendar` / iMIP): show accept/decline/tentative in the message view

## Phase 5: Search and polish

- Threading/conversations
- Keyboard shortcuts throughout
- Virtualized message list and lazy-loaded bodies for large mailboxes
- Edge cases, stability, performance

## Security

- Never execute remote email content or scripts
- Sanitize HTML; block remote images by default
- Credentials only through `ICredentialStore`; `.env` is for development only
- TLS for IMAP, SMTP and CalDAV

## Open Decisions

- Contacts (CardDAV from Nextcloud): useful for address autocomplete, not planned yet
- OAuth (Gmail/Microsoft 365): not needed for the web hotel + Nextcloud setup, revisit if needed
- Tasks (CalDAV VTODO): possible later, not a goal for now

## Non-Goals

- Hosted/SaaS or browser-based version
- A Badlook server or shared backend
- Exchange/EWS/Graph support
- Plugin ecosystem
- Replacing Outlook for everyone
