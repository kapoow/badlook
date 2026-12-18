# Badlook roadmap

## 1. Mail reliability

- Add IMAP IDLE for faster updates while the app is open.
- Replace console output with structured logging that protects private mail and credentials.
- Check remote image loading and one-click unsubscribe against controlled test senders.

## 2. Sending and reading

- Allow accounts to skip appending Sent copies when the provider already saves them.
- Display inline images referenced by `cid:` without loading remote content.

## 3. Desktop integration and distribution

- Package Windows and Linux builds and define how users receive updates.
- Add a Linux desktop entry and support opening `mailto:` links.
- Check fractional scaling on Wayland, live theme changes with WebKit open,
  native compose focus and shortcuts on a Swedish keyboard.

## 4. Calendar

- Add `Badlook.Calendar` for CalDAV discovery and incremental sync with Nextcloud.
  Use Ical.Net for iCalendar and keep events in the local SQLite store.
- Add a Mail/Calendar switch, day/week/month views and event editing.
- Support meeting invitations and responses from the reader.

## 5. Large mailboxes and navigation

- Group conversations, extend keyboard navigation and support multi-select actions.
- Virtualize message lists and load bodies on demand.

## Open decisions

- CardDAV for address completion, OAuth for Gmail and Microsoft 365, and CalDAV tasks.
- Optional Hyprland shortcut registration with an undo option.
