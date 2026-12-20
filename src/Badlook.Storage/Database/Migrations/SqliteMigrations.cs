namespace Badlook.Storage.Database.Migrations;

/// <summary>
/// All schema migrations, in order. Rules:
/// - Never edit or reorder a migration that has been committed; add a new one instead.
/// - Versions start at 1 and increase by exactly 1.
/// - Each migration runs in its own transaction with foreign keys disabled, so table
///   rebuilds (create new table, copy, drop old, rename) are safe. Foreign keys are
///   checked before commit.
/// </summary>
public static class SqliteMigrations
{
    public static IReadOnlyList<SqliteMigration> All { get; } =
    [
        new(1, "Initial schema", InitialSchemaSql),
        new(2, "Folder sync state", FolderSyncStateSql),
        new(3, "Message recipients and references", MessageRecipientsSql),
        new(4, "Pending flag changes", PendingFlagChangesSql),
        new(5, "Drafts", DraftsSql),
        new(6, "Attachments", AttachmentsSql),
        new(7, "Folder role sources", FolderRoleSourcesSql),
        new(8, "Pending message moves", PendingMessageMovesSql),
        new(9, "Draft HTML bodies", DraftHtmlBodySql),
        new(10, "Mailing list headers", MailingListHeadersSql),
        new(11, "Store message dates in UTC", MessageDatesUtcSql),
        new(12, "Index cached mail for search", MailSearchSql),
        new(13, "Deferred message downloads", "ALTER TABLE messages ADD COLUMN download_state INTEGER NOT NULL DEFAULT 0;"),
        new(14, "Bind cached UIDs to folder generations", """
            ALTER TABLE messages ADD COLUMN uid_validity INTEGER NOT NULL DEFAULT 0;
            UPDATE messages SET uid_validity = COALESCE(
                (SELECT uid_validity FROM folders WHERE id = messages.folder_id), 0);
            -- A foreign draft may predate the current folder generation. Never infer its generation.
            ALTER TABLE drafts ADD COLUMN replaces_uid_validity INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE sync_conflicts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                uid_validity INTEGER NOT NULL, imap_uid INTEGER NOT NULL,
                message_id TEXT NOT NULL, subject TEXT NOT NULL,
                flag INTEGER, value INTEGER, kind INTEGER, target_folder_id TEXT, target_role INTEGER,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            """),
        // Cached data belongs to one mailbox. Pointing an account at another one issues a new id.
        new(15, "Mailbox identity", """
            ALTER TABLE accounts ADD COLUMN mailbox_id TEXT NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';
            """),
        // The Message-Id a draft was being sent under, until the outcome is known
        new(16, "Draft send attempts", "ALTER TABLE drafts ADD COLUMN send_message_id TEXT NULL;"),
        new(17, "Folders missing on the server", "ALTER TABLE folders ADD COLUMN is_missing INTEGER NOT NULL DEFAULT 0;"),
        new(18, "Folder sync times and pending login cleanup", """
            ALTER TABLE folders ADD COLUMN last_sync INTEGER NULL;

            CREATE TABLE pending_login_cleanup (
                cleanup_id INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT, display_name TEXT, email_address TEXT, mailbox_id TEXT,
                imap_host TEXT, imap_port INTEGER, imap_use_ssl INTEGER,
                smtp_host TEXT, smtp_port INTEGER, smtp_use_ssl INTEGER
            );

            CREATE TRIGGER remember_old_login AFTER UPDATE ON accounts
            WHEN OLD.normalized_email_address <> NEW.normalized_email_address
              OR OLD.imap_host <> NEW.imap_host OR OLD.imap_port <> NEW.imap_port
              OR OLD.imap_use_ssl <> NEW.imap_use_ssl OR OLD.smtp_host <> NEW.smtp_host
              OR OLD.smtp_port <> NEW.smtp_port OR OLD.smtp_use_ssl <> NEW.smtp_use_ssl
            BEGIN
                INSERT INTO pending_login_cleanup VALUES (
                    NULL, OLD.id, OLD.display_name, OLD.email_address, OLD.mailbox_id,
                    OLD.imap_host, OLD.imap_port, OLD.imap_use_ssl,
                    OLD.smtp_host, OLD.smtp_port, OLD.smtp_use_ssl);
            END;
            """),
    ];

    public static int LatestVersion => All[^1].Version;

    // Uses IF NOT EXISTS so databases created before versioning (user_version 0)
    // adopt this baseline without changes. Later migrations should not need it.
    private const string InitialSchemaSql = """
        CREATE TABLE IF NOT EXISTS accounts (
            id TEXT PRIMARY KEY NOT NULL,
            display_name TEXT NOT NULL,
            email_address TEXT NOT NULL,
            normalized_email_address TEXT NOT NULL,
            imap_host TEXT NOT NULL,
            imap_port INTEGER NOT NULL,
            imap_use_ssl INTEGER NOT NULL CHECK (imap_use_ssl IN (0, 1)),
            smtp_host TEXT NOT NULL,
            smtp_port INTEGER NOT NULL,
            smtp_use_ssl INTEGER NOT NULL CHECK (smtp_use_ssl IN (0, 1)),
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            UNIQUE (normalized_email_address)
        );

        CREATE TABLE IF NOT EXISTS folders (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL,
            name TEXT NOT NULL,
            full_name TEXT NOT NULL,
            role INTEGER NOT NULL,
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            FOREIGN KEY (account_id) REFERENCES accounts (id) ON DELETE CASCADE,
            UNIQUE (account_id, full_name)
        );

        CREATE TABLE IF NOT EXISTS messages (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL,
            folder_id TEXT NOT NULL,
            imap_uid INTEGER NOT NULL,
            message_id TEXT NOT NULL,
            subject TEXT NOT NULL,
            from_display_name TEXT NULL,
            from_address TEXT NOT NULL,
            from_normalized_address TEXT NOT NULL,
            date TEXT NOT NULL,
            is_read INTEGER NOT NULL CHECK (is_read IN (0, 1)),
            is_flagged INTEGER NOT NULL CHECK (is_flagged IN (0, 1)),
            has_attachments INTEGER NOT NULL CHECK (has_attachments IN (0, 1)),
            preview_text TEXT NOT NULL,
            body_text TEXT NULL,
            body_html TEXT NULL,
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            FOREIGN KEY (account_id) REFERENCES accounts (id) ON DELETE CASCADE,
            FOREIGN KEY (folder_id) REFERENCES folders (id) ON DELETE CASCADE,
            UNIQUE (account_id, folder_id, imap_uid)
        );

        CREATE INDEX IF NOT EXISTS idx_folders_account_role
            ON folders (account_id, role);

        CREATE INDEX IF NOT EXISTS idx_messages_folder_date
            ON messages (account_id, folder_id, date DESC);

        CREATE INDEX IF NOT EXISTS idx_messages_unified_date
            ON messages (date DESC);
        """;

    // UIDVALIDITY and CONDSTORE HIGHESTMODSEQ per folder, for incremental IMAP sync.
    // NULL uid_validity means the folder has not been synced yet.
    private const string FolderSyncStateSql = """
        ALTER TABLE folders ADD COLUMN uid_validity INTEGER NULL;
        ALTER TABLE folders ADD COLUMN highest_mod_seq INTEGER NULL;
        """;

    // Needed for reply-all and threading. Address columns hold JSON arrays of
    // {"address","name"}; references_header holds space-separated message ids.
    // NULL means unknown (messages cached before this migration).
    private const string MessageRecipientsSql = """
        ALTER TABLE messages ADD COLUMN to_addresses TEXT NULL;
        ALTER TABLE messages ADD COLUMN cc_addresses TEXT NULL;
        ALTER TABLE messages ADD COLUMN reply_to_addresses TEXT NULL;
        ALTER TABLE messages ADD COLUMN references_header TEXT NULL;
        """;

    // Local flag changes not yet confirmed by the server (offline queue).
    // One row per message and flag; deleting the message drops its pending changes.
    private const string PendingFlagChangesSql = """
        CREATE TABLE pending_flag_changes (
            message_id TEXT NOT NULL,
            flag INTEGER NOT NULL,
            value INTEGER NOT NULL CHECK (value IN (0, 1)),
            attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT NULL,
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            PRIMARY KEY (message_id, flag),
            FOREIGN KEY (message_id) REFERENCES messages (id) ON DELETE CASCADE
        );
        """;

    // Drafts being written, saved locally before they reach the server's Drafts folder.
    // Recipients are stored as typed. revision counts local saves, uploaded_revision the last
    // one on the server. Deleted (sent/discarded) drafts stay until their server copy is gone.
    // Messages get the fields needed to continue a draft from its server copy.
    private const string DraftsSql = """
        CREATE TABLE drafts (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NULL,
            to_text TEXT NOT NULL,
            cc_text TEXT NOT NULL,
            bcc_text TEXT NOT NULL,
            subject TEXT NOT NULL,
            body TEXT NOT NULL,
            in_reply_to TEXT NULL,
            references_header TEXT NOT NULL,
            source_key TEXT NULL,
            is_open INTEGER NOT NULL CHECK (is_open IN (0, 1)),
            revision INTEGER NOT NULL,
            uploaded_revision INTEGER NOT NULL DEFAULT 0,
            uploaded_folder_id TEXT NULL,
            replaces_folder_id TEXT NULL,
            replaces_uid INTEGER NULL,
            is_deleted INTEGER NOT NULL DEFAULT 0 CHECK (is_deleted IN (0, 1)),
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            updated_at TEXT NOT NULL,
            FOREIGN KEY (account_id) REFERENCES accounts (id) ON DELETE SET NULL,
            FOREIGN KEY (uploaded_folder_id) REFERENCES folders (id) ON DELETE SET NULL,
            FOREIGN KEY (replaces_folder_id) REFERENCES folders (id) ON DELETE SET NULL
        );

        ALTER TABLE messages ADD COLUMN bcc_addresses TEXT NULL;
        ALTER TABLE messages ADD COLUMN in_reply_to TEXT NULL;
        ALTER TABLE messages ADD COLUMN draft_id TEXT NULL;
        """;

    // Attachment content is kept in the database, so it is there offline and goes away
    // with its message or draft. Messages synced before this have none stored; theirs are
    // fetched from the server when first needed.
    private const string AttachmentsSql = """
        CREATE TABLE attachments (
            id TEXT PRIMARY KEY NOT NULL,
            message_id TEXT NOT NULL,
            position INTEGER NOT NULL,
            file_name TEXT NOT NULL,
            content_type TEXT NOT NULL,
            size INTEGER NOT NULL,
            content BLOB NOT NULL,
            FOREIGN KEY (message_id) REFERENCES messages (id) ON DELETE CASCADE
        );

        CREATE INDEX idx_attachments_message ON attachments (message_id, position);

        CREATE TABLE draft_attachments (
            id TEXT PRIMARY KEY NOT NULL,
            draft_id TEXT NOT NULL,
            position INTEGER NOT NULL,
            file_name TEXT NOT NULL,
            content_type TEXT NOT NULL,
            size INTEGER NOT NULL,
            content BLOB NOT NULL,
            FOREIGN KEY (draft_id) REFERENCES drafts (id) ON DELETE CASCADE
        );

        CREATE INDEX idx_draft_attachments_draft ON draft_attachments (draft_id, position);
        """;

    // role is the folder's effective role; server_role is what the server announces and
    // role_source says where role came from (0 server, 1 guessed from the name, 2 the user).
    // Roles stored so far all came from the server.
    private const string FolderRoleSourcesSql = """
        ALTER TABLE folders ADD COLUMN server_role INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE folders ADD COLUMN role_source INTEGER NOT NULL DEFAULT 0;
        UPDATE folders SET server_role = role;
        """;

    // Moves (archive, delete, move to folder) done locally but not yet on the server (offline queue).
    // kind: 1 to a folder, 2 to the folder with target_role (created if missing), 3 delete for good.
    // The message stays in its old folder, hidden from lists, until the server confirms.
    private const string PendingMessageMovesSql = """
        CREATE TABLE pending_message_moves (
            message_id TEXT PRIMARY KEY NOT NULL,
            kind INTEGER NOT NULL,
            target_folder_id TEXT NULL,
            target_role INTEGER NOT NULL DEFAULT 0,
            attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT NULL,
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            FOREIGN KEY (message_id) REFERENCES messages (id) ON DELETE CASCADE,
            FOREIGN KEY (target_folder_id) REFERENCES folders (id) ON DELETE CASCADE
        );
        """;

    // The editor's HTML; body stays the plain-text version. NULL for drafts written as plain text.
    private const string DraftHtmlBodySql = """
        ALTER TABLE drafts ADD COLUMN body_html TEXT NULL;
        """;

    // List-Unsubscribe and List-Unsubscribe-Post as received. NULL: not fetched yet (sync fills these in for
    // messages cached before this version); empty: the message has no such header.
    private const string MailingListHeadersSql = """
        ALTER TABLE messages ADD COLUMN list_unsubscribe TEXT NULL;
        ALTER TABLE messages ADD COLUMN list_unsubscribe_post TEXT NULL;
        """;

    // Both inbox indexes sort the round-trip date as text. Convert whole seconds with
    // the original offset and copy the seven fractional digits without SQLite rounding.
    private const string MessageDatesUtcSql = """
        UPDATE messages
        SET date = strftime('%Y-%m-%dT%H:%M:%S', substr(date, 1, 19) || substr(date, -6))
                   || substr(date, 20, 8) || '+00:00'
        WHERE length(date) = 33 AND substr(date, -6) <> '+00:00';
        """;

    // An explicit integer key stays stable across VACUUM, unlike messages.rowid.
    // Updating flags or moving a message need not reindex the body.
    private const string MailSearchSql = """
        CREATE TABLE search_keys (
            id INTEGER PRIMARY KEY,
            message_id TEXT NOT NULL UNIQUE REFERENCES messages(id) ON DELETE CASCADE
        );
        CREATE VIRTUAL TABLE mail_search USING fts5(
            sender, recipients, copied, blind, subject, body, tokenize='trigram'
        );
        CREATE TRIGGER search_index AFTER INSERT ON search_keys BEGIN
            INSERT INTO mail_search(rowid, sender, recipients, copied, blind, subject, body)
            SELECT NEW.id, coalesce(from_display_name, '') || ' ' || from_address,
                (SELECT group_concat(value, ' ') FROM json_tree(to_addresses) WHERE type='text'),
                (SELECT group_concat(value, ' ') FROM json_tree(cc_addresses) WHERE type='text'),
                (SELECT group_concat(value, ' ') FROM json_tree(bcc_addresses) WHERE type='text'),
                subject, preview_text || char(10) || mail_body(body_text, body_html)
            FROM messages WHERE id = NEW.message_id;
        END;
        CREATE TRIGGER search_remove AFTER DELETE ON search_keys BEGIN
            DELETE FROM mail_search WHERE rowid = OLD.id;
        END;
        CREATE TRIGGER search_add AFTER INSERT ON messages BEGIN
            INSERT INTO search_keys(message_id) VALUES (NEW.id);
        END;
        CREATE TRIGGER search_update AFTER UPDATE OF from_display_name, from_address, to_addresses,
                cc_addresses, bcc_addresses, subject, preview_text, body_text, body_html ON messages BEGIN
            DELETE FROM search_keys WHERE message_id = OLD.id;
            INSERT INTO search_keys(message_id) VALUES (NEW.id);
        END;
        INSERT INTO search_keys(message_id) SELECT id FROM messages;
        """;
}
