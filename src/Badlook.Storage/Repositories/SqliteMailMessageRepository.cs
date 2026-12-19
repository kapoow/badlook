using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed partial class SqliteMailMessageRepository : SqliteRepositoryBase, IMailMessageRepository
{
    public SqliteMailMessageRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task<MailMessage?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = MessageSelectSql + " WHERE id = $id LIMIT 1;";
        AddParameter(command, "$id", ToSqliteId(id));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadMessage(reader)
            : null;
    }

    public async Task<MailMessage?> GetDraftCopyAsync(Guid folderId, Guid draftId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = MessageSelectSql + """
             WHERE messages.folder_id = $folder_id AND messages.draft_id = $draft_id
             ORDER BY messages.imap_uid DESC
             LIMIT 1;
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        AddParameter(command, "$draft_id", ToSqliteId(draftId));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadMessage(reader)
            : null;
    }

    public async Task<MailMessage?> GetByImapUidAsync(
        Guid accountId,
        Guid folderId,
        uint imapUid,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = MessageSelectSql + """
             WHERE account_id = $account_id
               AND folder_id = $folder_id
               AND imap_uid = $imap_uid
             LIMIT 1;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        AddParameter(command, "$imap_uid", checked((long)imapUid));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadMessage(reader)
            : null;
    }

    public async Task<IReadOnlyList<MailMessage>> ListByFolderAsync(
        Guid accountId,
        Guid folderId,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(limit, offset);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = MessageSelectSql + """
             WHERE account_id = $account_id
               AND folder_id = $folder_id
               AND NOT EXISTS (SELECT 1 FROM pending_message_moves WHERE pending_message_moves.message_id = messages.id)
             ORDER BY date DESC
             LIMIT $limit OFFSET $offset;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$offset", offset);

        return await ReadMessagesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MailMessage>> ListUnifiedInboxAsync(
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(limit, offset);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = MessageSelectSql + """
             INNER JOIN folders ON folders.id = messages.folder_id
             WHERE folders.role = $inbox_role
               AND NOT EXISTS (SELECT 1 FROM pending_message_moves WHERE pending_message_moves.message_id = messages.id)
             ORDER BY messages.date DESC
             LIMIT $limit OFFSET $offset;
            """;
        AddParameter(command, "$inbox_role", (int)MailFolderRole.Inbox);
        AddParameter(command, "$limit", limit);
        AddParameter(command, "$offset", offset);

        return await ReadMessagesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = InsertMessageSql;
        AddMessageParameters(command, message);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Never resurrect a moved/deleted message or overwrite locally queued flag changes.
    public async Task<bool> CompleteDownloadAsync(MailMessage message, IReadOnlyList<AttachmentData> attachments,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE messages SET download_state = 0, message_id = $message_id,
                has_attachments = $has_attachments, preview_text = $preview_text,
                body_text = $body_text, body_html = $body_html, to_addresses = $to_addresses,
                cc_addresses = $cc_addresses, reply_to_addresses = $reply_to_addresses,
                references_header = $references_header, bcc_addresses = $bcc_addresses,
                in_reply_to = $in_reply_to, draft_id = $draft_id,
                list_unsubscribe = $list_unsubscribe, list_unsubscribe_post = $list_unsubscribe_post,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id AND folder_id = $folder_id AND imap_uid = $imap_uid
              AND uid_validity = $uid_validity AND download_state = 1;
            """;
        AddMessageParameters(command, message);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            return false;
        await SqliteMailAttachmentRepository.ReplaceAsync(connection, transaction, message.Id, attachments, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task UpsertAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = UpsertMessageSql;
        AddMessageParameters(command, message);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertRangeAsync(
        IEnumerable<MailMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages.ToList();
        if (messageList.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();

        foreach (var message in messageList)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = UpsertMessageSql;
            AddMessageParameters(command, message);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<uint>> GetUidsByFolderAsync(
        Guid folderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT imap_uid
            FROM messages
            WHERE folder_id = $folder_id
            ORDER BY imap_uid;
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));

        var uids = new List<uint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            uids.Add(checked((uint)reader.GetInt64(0)));
        }

        return uids;
    }

    public async Task<IReadOnlyList<uint>> GetUidsWithoutListHeadersAsync(
        Guid folderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT imap_uid
            FROM messages
            WHERE folder_id = $folder_id
              AND list_unsubscribe IS NULL
            ORDER BY imap_uid DESC;
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));

        var uids = new List<uint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            uids.Add(checked((uint)reader.GetInt64(0)));
        }

        return uids;
    }

    public async Task SetListHeadersAsync(
        Guid folderId,
        IReadOnlyCollection<MailingListHeaders> headers,
        CancellationToken cancellationToken = default)
    {
        if (headers.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE messages
            SET list_unsubscribe = $list_unsubscribe,
                list_unsubscribe_post = $list_unsubscribe_post
            WHERE folder_id = $folder_id
              AND imap_uid = $imap_uid;
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        var uidParameter = command.Parameters.Add("$imap_uid", SqliteType.Integer);
        var unsubscribeParameter = command.Parameters.Add("$list_unsubscribe", SqliteType.Text);
        var postParameter = command.Parameters.Add("$list_unsubscribe_post", SqliteType.Text);

        foreach (var header in headers)
        {
            uidParameter.Value = (long)header.Uid;
            unsubscribeParameter.Value = header.ListUnsubscribe;
            postParameter.Value = header.ListUnsubscribePost;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetUnreadCountByFolderAsync(
        Guid folderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM messages
            WHERE folder_id = $folder_id
              AND is_read = 0
              AND NOT EXISTS (SELECT 1 FROM pending_message_moves WHERE pending_message_moves.message_id = messages.id);
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result != null ? Convert.ToInt32(result) : 0;
    }

    public async Task SetReadStateAsync(Guid id, bool isRead, CancellationToken cancellationToken = default)
    {
        await SetBooleanStateAsync(id, "is_read", isRead, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFlaggedStateAsync(Guid id, bool isFlagged, CancellationToken cancellationToken = default)
    {
        await SetBooleanStateAsync(id, "is_flagged", isFlagged, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> UpdateFlagsAsync(
        Guid folderId,
        IReadOnlyCollection<MessageFlagState> flags,
        CancellationToken cancellationToken = default)
    {
        if (flags.Count == 0)
        {
            return 0;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A flag waiting to go to the server keeps its local value; the message's other flag still follows
        // the server, so a checkpoint past this point can't hide it
        command.CommandText = """
            UPDATE messages
            SET is_read = CASE WHEN EXISTS (SELECT 1 FROM pending_flag_changes p
                                            WHERE p.message_id = messages.id AND p.flag = $seen)
                               THEN is_read ELSE $is_read END,
                is_flagged = CASE WHEN EXISTS (SELECT 1 FROM pending_flag_changes p
                                               WHERE p.message_id = messages.id AND p.flag = $flagged)
                                  THEN is_flagged ELSE $is_flagged END,
                updated_at = CURRENT_TIMESTAMP
            WHERE folder_id = $folder_id
              AND imap_uid = $imap_uid
              AND ((is_read <> $is_read AND NOT EXISTS (SELECT 1 FROM pending_flag_changes p
                                                        WHERE p.message_id = messages.id AND p.flag = $seen))
                OR (is_flagged <> $is_flagged AND NOT EXISTS (SELECT 1 FROM pending_flag_changes p
                                                              WHERE p.message_id = messages.id AND p.flag = $flagged)));
            """;
        AddParameter(command, "$seen", (int)MessageFlagKind.Seen);
        AddParameter(command, "$flagged", (int)MessageFlagKind.Flagged);
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        var uidParameter = command.Parameters.Add("$imap_uid", SqliteType.Integer);
        var isReadParameter = command.Parameters.Add("$is_read", SqliteType.Integer);
        var isFlaggedParameter = command.Parameters.Add("$is_flagged", SqliteType.Integer);

        var changed = 0;
        foreach (var flag in flags)
        {
            uidParameter.Value = (long)flag.Uid;
            isReadParameter.Value = flag.IsRead ? 1 : 0;
            isFlaggedParameter.Value = flag.IsFlagged ? 1 : 0;
            changed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    public async Task DeleteByUidsAsync(
        Guid folderId,
        IReadOnlyCollection<uint> uids,
        CancellationToken cancellationToken = default)
    {
        if (uids.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM messages
            WHERE folder_id = $folder_id
              AND imap_uid = $imap_uid;
            """;
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        var uidParameter = command.Parameters.Add("$imap_uid", SqliteType.Integer);

        foreach (var uid in uids)
        {
            uidParameter.Value = (long)uid;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM messages WHERE id = $id;";
        AddParameter(command, "$id", ToSqliteId(id));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteMoveAsync(Guid id, Guid folderId, uint? imapUid, uint uidValidity, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        AddParameter(command, "$id", ToSqliteId(id));
        command.CommandText = "DELETE FROM pending_message_moves WHERE message_id = $id;";
        await command.ExecuteNonQueryAsync(cancellationToken);

        var moved = false;
        if (imapUid is > 0 && uidValidity != 0)
        {
            // Moving the row keeps pending flags attached to its new server identity.
            command.CommandText = """
                UPDATE messages
                SET folder_id = $folder_id, imap_uid = $imap_uid, uid_validity = $uid_validity,
                    updated_at = CURRENT_TIMESTAMP
                WHERE id = $id AND NOT EXISTS (
                    SELECT 1 FROM messages AS existing
                    WHERE existing.folder_id = $folder_id AND existing.imap_uid = $imap_uid AND existing.id <> $id);
                """;
            AddParameter(command, "$folder_id", ToSqliteId(folderId));
            AddParameter(command, "$uid_validity", (long)uidValidity);
            AddParameter(command, "$imap_uid", (long)imapUid.Value);
            moved = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        if (!moved)
        {
            // The target may already have been fetched. Never silently cascade away a pending flag.
            command.CommandText = """
                INSERT INTO sync_conflicts(folder_id, uid_validity, imap_uid, message_id, subject, flag, value)
                SELECT m.folder_id, m.uid_validity, m.imap_uid, m.message_id, m.subject, f.flag, f.value
                FROM messages m JOIN pending_flag_changes f ON f.message_id = m.id WHERE m.id = $id;
                DELETE FROM messages WHERE id = $id;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteByFolderAsync(Guid folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM messages WHERE folder_id = $folder_id;";
        AddParameter(command, "$folder_id", ToSqliteId(folderId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<MailMessage>> ReadMessagesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            messages.Add(ReadMessage(reader));
        }

        return messages;
    }

    private async Task SetBooleanStateAsync(
        Guid id,
        string columnName,
        bool value,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE messages
            SET {columnName} = $value,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id;
            """;
        AddParameter(command, "$id", ToSqliteId(id));
        AddParameter(command, "$value", value ? 1 : 0);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddMessageParameters(SqliteCommand command, MailMessage message)
    {
        AddParameter(command, "$id", ToSqliteId(message.Id));
        AddParameter(command, "$account_id", ToSqliteId(message.AccountId));
        AddParameter(command, "$folder_id", ToSqliteId(message.FolderId));
        AddParameter(command, "$imap_uid", checked((long)message.ImapUid));
        AddParameter(command, "$message_id", message.MessageId);
        AddParameter(command, "$subject", message.Subject);
        AddParameter(command, "$from_display_name", message.From.DisplayName);
        AddParameter(command, "$from_address", message.From.Address);
        AddParameter(command, "$from_normalized_address", message.From.NormalizedAddress);
        AddParameter(command, "$date", message.Date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$is_read", message.IsRead ? 1 : 0);
        AddParameter(command, "$is_flagged", message.IsFlagged ? 1 : 0);
        AddParameter(command, "$has_attachments", message.HasAttachments ? 1 : 0);
        AddParameter(command, "$preview_text", message.PreviewText);
        AddParameter(command, "$body_text", message.BodyText);
        AddParameter(command, "$body_html", message.BodyHtml);
        AddParameter(command, "$to_addresses", SerializeAddresses(message.To));
        AddParameter(command, "$cc_addresses", SerializeAddresses(message.Cc));
        AddParameter(command, "$reply_to_addresses", SerializeAddresses(message.ReplyTo));
        AddParameter(command, "$references_header", message.References is null ? null : string.Join(' ', message.References));
        AddParameter(command, "$bcc_addresses", SerializeAddresses(message.Bcc));
        AddParameter(command, "$in_reply_to", message.InReplyTo);
        AddParameter(command, "$draft_id", message.DraftId is { } draftId ? ToSqliteId(draftId) : null);
        AddParameter(command, "$list_unsubscribe", message.ListUnsubscribe);
        AddParameter(command, "$list_unsubscribe_post", message.ListUnsubscribePost);
        AddParameter(command, "$uid_validity", (long)message.UidValidity);
        AddParameter(command, "$download_state", (int)message.Download);
    }

    private static string? SerializeAddresses(IReadOnlyList<EmailAddress>? addresses)
    {
        return addresses is null
            ? null
            : JsonSerializer.Serialize(addresses.Select(address => new StoredAddress(address.Address, address.DisplayName)));
    }

    private static IReadOnlyList<EmailAddress>? ReadAddresses(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var stored = JsonSerializer.Deserialize<List<StoredAddress>>(reader.GetString(ordinal)) ?? [];
        return stored.Select(address => new EmailAddress(address.Address, address.Name)).ToList();
    }

    private static IReadOnlyList<string>? ReadReferences(SqliteDataReader reader)
    {
        var ordinal = reader.GetOrdinal("references_header");
        return reader.IsDBNull(ordinal)
            ? null
            : reader.GetString(ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? ReadNullableString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private sealed record StoredAddress(
        [property: JsonPropertyName("address")] string Address,
        [property: JsonPropertyName("name")] string? Name);

    private static MailMessage ReadMessage(SqliteDataReader reader)
    {
        var displayNameOrdinal = reader.GetOrdinal("from_display_name");
        var displayName = reader.IsDBNull(displayNameOrdinal)
            ? null
            : reader.GetString(displayNameOrdinal);

        var bodyTextOrdinal = reader.GetOrdinal("body_text");
        var bodyText = reader.IsDBNull(bodyTextOrdinal)
            ? null
            : reader.GetString(bodyTextOrdinal);

        var bodyHtmlOrdinal = reader.GetOrdinal("body_html");
        var bodyHtml = reader.IsDBNull(bodyHtmlOrdinal)
            ? null
            : reader.GetString(bodyHtmlOrdinal);

        return new MailMessage(
            GetGuid(reader, "id"),
            GetGuid(reader, "account_id"),
            GetGuid(reader, "folder_id"),
            checked((uint)reader.GetInt64(reader.GetOrdinal("imap_uid"))),
            reader.GetString(reader.GetOrdinal("message_id")),
            reader.GetString(reader.GetOrdinal("subject")),
            new EmailAddress(reader.GetString(reader.GetOrdinal("from_address")), displayName),
            DateTimeOffset.Parse(
                reader.GetString(reader.GetOrdinal("date")),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            GetBoolean(reader, "is_read"),
            GetBoolean(reader, "is_flagged"),
            GetBoolean(reader, "has_attachments"),
            reader.GetString(reader.GetOrdinal("preview_text")),
            bodyText,
            bodyHtml,
            ReadAddresses(reader, "to_addresses"),
            ReadAddresses(reader, "cc_addresses"),
            ReadAddresses(reader, "reply_to_addresses"),
            ReadReferences(reader),
            ReadAddresses(reader, "bcc_addresses"),
            ReadNullableString(reader, "in_reply_to"),
            ReadNullableString(reader, "draft_id") is { } draftId ? Guid.Parse(draftId) : null,
            ReadNullableString(reader, "list_unsubscribe"),
            ReadNullableString(reader, "list_unsubscribe_post"),
            (MessageDownload)reader.GetInt32(reader.GetOrdinal("download_state")),
            checked((uint)reader.GetInt64(reader.GetOrdinal("uid_validity"))));
    }

    private static void ValidatePage(int limit, int offset)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be greater than zero.");
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");
        }
    }

    private const string MessageSelectSql = """
        SELECT
            messages.id,
            messages.account_id,
            messages.folder_id,
            messages.imap_uid,
            messages.message_id,
            messages.subject,
            messages.from_display_name,
            messages.from_address,
            messages.from_normalized_address,
            messages.date,
            messages.is_read,
            messages.is_flagged,
            messages.has_attachments,
            messages.preview_text,
            messages.body_text,
            messages.body_html,
            messages.to_addresses,
            messages.cc_addresses,
            messages.reply_to_addresses,
            messages.references_header,
            messages.bcc_addresses,
            messages.in_reply_to,
            messages.draft_id,
            messages.list_unsubscribe,
            messages.list_unsubscribe_post,
            messages.download_state,
            messages.uid_validity
        FROM messages
        """;

    private const string InsertMessageSql = """
        INSERT INTO messages (
            id,
            account_id,
            folder_id,
            imap_uid,
            message_id,
            subject,
            from_display_name,
            from_address,
            from_normalized_address,
            date,
            is_read,
            is_flagged,
            has_attachments,
            preview_text,
            body_text,
            body_html,
            to_addresses,
            cc_addresses,
            reply_to_addresses,
            references_header,
            bcc_addresses,
            in_reply_to,
            draft_id,
            list_unsubscribe,
            list_unsubscribe_post,
            download_state,
            uid_validity
        )
        VALUES (
            $id,
            $account_id,
            $folder_id,
            $imap_uid,
            $message_id,
            $subject,
            $from_display_name,
            $from_address,
            $from_normalized_address,
            $date,
            $is_read,
            $is_flagged,
            $has_attachments,
            $preview_text,
            $body_text,
            $body_html,
            $to_addresses,
            $cc_addresses,
            $reply_to_addresses,
            $references_header,
            $bcc_addresses,
            $in_reply_to,
            $draft_id,
            $list_unsubscribe,
            $list_unsubscribe_post,
            $download_state,
            $uid_validity
        );
        """;

    private const string UpsertMessageSql = """
        INSERT INTO messages (
            id,
            account_id,
            folder_id,
            imap_uid,
            message_id,
            subject,
            from_display_name,
            from_address,
            from_normalized_address,
            date,
            is_read,
            is_flagged,
            has_attachments,
            preview_text,
            body_text,
            body_html,
            to_addresses,
            cc_addresses,
            reply_to_addresses,
            references_header,
            bcc_addresses,
            in_reply_to,
            draft_id,
            list_unsubscribe,
            list_unsubscribe_post,
            download_state,
            uid_validity
        )
        VALUES (
            $id,
            $account_id,
            $folder_id,
            $imap_uid,
            $message_id,
            $subject,
            $from_display_name,
            $from_address,
            $from_normalized_address,
            $date,
            $is_read,
            $is_flagged,
            $has_attachments,
            $preview_text,
            $body_text,
            $body_html,
            $to_addresses,
            $cc_addresses,
            $reply_to_addresses,
            $references_header,
            $bcc_addresses,
            $in_reply_to,
            $draft_id,
            $list_unsubscribe,
            $list_unsubscribe_post,
            $download_state,
            $uid_validity
        )
        ON CONFLICT(account_id, folder_id, imap_uid) DO UPDATE SET
            id = excluded.id,
            message_id = excluded.message_id,
            subject = excluded.subject,
            from_display_name = excluded.from_display_name,
            from_address = excluded.from_address,
            from_normalized_address = excluded.from_normalized_address,
            date = excluded.date,
            is_read = excluded.is_read,
            is_flagged = excluded.is_flagged,
            has_attachments = excluded.has_attachments,
            preview_text = excluded.preview_text,
            body_text = excluded.body_text,
            body_html = excluded.body_html,
            to_addresses = excluded.to_addresses,
            cc_addresses = excluded.cc_addresses,
            reply_to_addresses = excluded.reply_to_addresses,
            references_header = excluded.references_header,
            bcc_addresses = excluded.bcc_addresses,
            in_reply_to = excluded.in_reply_to,
            draft_id = excluded.draft_id,
            list_unsubscribe = COALESCE(excluded.list_unsubscribe, messages.list_unsubscribe),
            download_state = excluded.download_state,
            uid_validity = excluded.uid_validity,
            list_unsubscribe_post = COALESCE(excluded.list_unsubscribe_post, messages.list_unsubscribe_post),
            updated_at = CURRENT_TIMESTAMP;
        """;
}
