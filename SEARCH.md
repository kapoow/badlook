# Search mail

Press **Ctrl+F** or **/**, type a query and press **Enter**. The sliders button inserts filters.
Search covers all synced accounts and folders, including Sent, Drafts, Spam and Trash.
Use the arrows below the results for older or newer pages of 100 messages.
**Esc** or **Close** returns to the previous folder and message.

To find text only in the displayed list, type it in the search bar and press **F3**.
**Shift+F3** goes to the previous match.

## Examples

| Find | Search |
| --- | --- |
| Invoices from Alex with a PDF | `from:alex subject:invoice filename:pdf` |
| Unread messages in Inbox with files | `in:inbox is:unread has:attachment` |
| A phrase in the message body | `body:"project update"` |
| Messages you sent in March 2026 | `from:me after:2026-03-01 before:2026-04-01` |
| Flagged work mail outside Trash | `account:work is:flagged -in:trash` |
| Mail to a specific person | `to:"Åsa Berg"` |
| Recent messages without files | `newer_than:7d -has:attachment` |

## Filters

All terms must match. Use double quotes around a phrase and a leading minus sign to exclude a term.
Plain text searches senders, recipients, subjects, previews and body text. Matching ignores case
and allows partial words. For HTML-only messages Badlook extracts text locally.

- `from:`, `to:`, `cc:` and `bcc:` match names and addresses. `me` means the address of the account holding the message.
- `subject:` and `body:` restrict a term to the subject or message text.
- `account:` matches the account name or address. `in:` (also `folder:` or `label:`) accepts a folder name,
  full server path or standard role such as `in:archive`.
- `is:read`, `is:unread`, `is:flagged` (also `is:starred`), `is:unflagged` and `is:draft` match message state.
- `has:attachment` checks the message flag. `filename:` checks locally stored attachment names.
  Attachment contents are outside the search index.
- `on:2026-03-01`, `after:2026-03-01` and `before:2026-03-01` use local dates.
  After includes that day. Before excludes it. Relative dates such as `older_than:6m` and
  `newer_than:1y` accept days (`d`), months (`m`) or years (`y`).

## Older mail

Search works offline. The normal list shows up to 200 messages, but the index covers every synced
message. A regular **Sync** downloads up to 200 missing messages per folder, newest first. Further
syncs continue with older mail. When a sync reports more mail waiting, the button below the search
results lets you download the rest across all accounts, including attachments. This can take time
and disk space. Search refreshes after sync.

Server-only messages and drafts waiting for their first upload are outside the index. Older cached
messages may lack recipient or attachment metadata. Mail providers that store a message in multiple
folders can produce a result for each copy.
