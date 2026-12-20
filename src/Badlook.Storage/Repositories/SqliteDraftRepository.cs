using System.Globalization;
using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqliteDraftRepository : SqliteRepositoryBase, IDraftRepository
{
    public SqliteDraftRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task<Draft?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE id = $id LIMIT 1;";
        AddParameter(command, "$id", ToSqliteId(id));

        var drafts = await ReadDraftsAsync(command, cancellationToken).ConfigureAwait(false);
        return drafts.FirstOrDefault();
    }

    public async Task<Draft?> GetBySourceAsync(Guid folderId, uint uid, uint validity, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE replaces_folder_id = $folder AND replaces_uid = $uid AND replaces_uid_validity = $validity
             LIMIT 1;
            """;
        AddParameter(command, "$folder", ToSqliteId(folderId));
        AddParameter(command, "$uid", (long)uid);
        AddParameter(command, "$validity", (long)validity);
        return (await ReadDraftsAsync(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<Draft>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE is_open = 1 AND is_deleted = 0 ORDER BY created_at;";
        return await ReadDraftsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Draft>> ListClosedByAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE account_id = $account_id AND is_open = 0 AND is_deleted = 0
             ORDER BY updated_at DESC;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        return await ReadDraftsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Draft>> ListPendingByAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE account_id = $account_id AND (is_deleted = 1 OR revision > uploaded_revision)
             ORDER BY updated_at;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        return await ReadDraftsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AttachmentData>> ListAttachmentsAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, file_name, content_type, content
            FROM draft_attachments
            WHERE draft_id = $draft_id
            ORDER BY position;
            """;
        AddParameter(command, "$draft_id", ToSqliteId(draftId));

        var attachments = new List<AttachmentData>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attachments.Add(new AttachmentData(
                GetGuid(reader, "id"),
                reader.GetString(reader.GetOrdinal("file_name")),
                reader.GetString(reader.GetOrdinal("content_type")),
                (byte[])reader["content"]));
        }

        return attachments;
    }

    public async Task SaveContentAsync(DraftContent content, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO drafts (
                id, account_id, to_text, cc_text, bcc_text, subject, body, body_html,
                in_reply_to, references_header, source_key, is_open, revision, updated_at)
            VALUES (
                $id, $account_id, $to_text, $cc_text, $bcc_text, $subject, $body, $body_html,
                $in_reply_to, $references_header, $source_key, 1, 1, $updated_at)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                to_text = excluded.to_text,
                cc_text = excluded.cc_text,
                bcc_text = excluded.bcc_text,
                subject = excluded.subject,
                body = excluded.body,
                body_html = excluded.body_html,
                in_reply_to = excluded.in_reply_to,
                references_header = excluded.references_header,
                source_key = excluded.source_key,
                revision = drafts.revision + 1,
                updated_at = excluded.updated_at
            WHERE drafts.is_deleted = 0;
            """;
        AddParameter(command, "$id", ToSqliteId(content.Id));
        AddParameter(command, "$account_id", content.AccountId is { } accountId ? ToSqliteId(accountId) : null);
        AddParameter(command, "$to_text", content.To);
        AddParameter(command, "$cc_text", content.Cc);
        AddParameter(command, "$bcc_text", content.Bcc);
        AddParameter(command, "$subject", content.Subject);
        AddParameter(command, "$body", content.Body);
        AddParameter(command, "$body_html", content.BodyHtml);
        AddParameter(command, "$in_reply_to", content.InReplyTo);
        AddParameter(command, "$references_header", string.Join(' ', content.References));
        AddParameter(command, "$source_key", content.SourceKey);
        AddParameter(command, "$updated_at", Now());

        // Nothing changes for a deleted draft (a late autosave after sending)
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0 && content.Attachments != null)
        {
            await SyncAttachmentsAsync(connection, transaction, content.Id, content.Attachments, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the draft's stored attachments match <paramref name="attachments"/>. Only new ones
    /// are written, so saving a draft with large attachments again stays cheap.
    /// </summary>
    private static async Task SyncAttachmentsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid draftId,
        IReadOnlyList<AttachmentData> attachments,
        CancellationToken cancellationToken)
    {
        var stored = new HashSet<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id FROM draft_attachments WHERE draft_id = $draft_id;";
            AddParameter(select, "$draft_id", ToSqliteId(draftId));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stored.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        var wanted = attachments.Select(attachment => attachment.Id).ToHashSet();
        foreach (var removed in stored.Where(id => !wanted.Contains(id)))
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM draft_attachments WHERE id = $id;";
            AddParameter(delete, "$id", ToSqliteId(removed));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var position = 0; position < attachments.Count; position++)
        {
            var attachment = attachments[position];
            await using var write = connection.CreateCommand();
            write.Transaction = transaction;
            if (stored.Contains(attachment.Id))
            {
                write.CommandText = "UPDATE draft_attachments SET position = $position WHERE id = $id;";
            }
            else
            {
                write.CommandText = """
                    INSERT INTO draft_attachments (id, draft_id, position, file_name, content_type, size, content)
                    VALUES ($id, $draft_id, $position, $file_name, $content_type, $size, $content);
                    """;
                AddParameter(write, "$draft_id", ToSqliteId(draftId));
                AddParameter(write, "$file_name", attachment.FileName);
                AddParameter(write, "$content_type", attachment.ContentType);
                AddParameter(write, "$size", attachment.Size);
                write.Parameters.Add("$content", SqliteType.Blob).Value = attachment.Content;
            }

            AddParameter(write, "$id", ToSqliteId(attachment.Id));
            AddParameter(write, "$position", position);
            await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task AddAsync(Draft draft, IReadOnlyList<AttachmentData>? attachments = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO drafts (
                id, account_id, to_text, cc_text, bcc_text, subject, body, body_html,
                in_reply_to, references_header, source_key, is_open, revision, uploaded_revision,
                uploaded_folder_id, replaces_folder_id, replaces_uid, replaces_uid_validity, is_deleted, updated_at)
            VALUES (
                $id, $account_id, $to_text, $cc_text, $bcc_text, $subject, $body, $body_html,
                $in_reply_to, $references_header, $source_key, $is_open, $revision, $uploaded_revision,
                $uploaded_folder_id, $replaces_folder_id, $replaces_uid, $replaces_uid_validity, $is_deleted, $updated_at);
            """;
        AddParameter(command, "$id", ToSqliteId(draft.Id));
        AddParameter(command, "$account_id", draft.AccountId is { } accountId ? ToSqliteId(accountId) : null);
        AddParameter(command, "$to_text", draft.To);
        AddParameter(command, "$cc_text", draft.Cc);
        AddParameter(command, "$bcc_text", draft.Bcc);
        AddParameter(command, "$subject", draft.Subject);
        AddParameter(command, "$body", draft.Body);
        AddParameter(command, "$body_html", draft.BodyHtml);
        AddParameter(command, "$in_reply_to", draft.InReplyTo);
        AddParameter(command, "$references_header", string.Join(' ', draft.References));
        AddParameter(command, "$source_key", draft.SourceKey);
        AddParameter(command, "$is_open", draft.IsOpen ? 1 : 0);
        AddParameter(command, "$revision", draft.Revision);
        AddParameter(command, "$uploaded_revision", draft.UploadedRevision);
        AddParameter(command, "$uploaded_folder_id", draft.UploadedFolderId is { } uploaded ? ToSqliteId(uploaded) : null);
        AddParameter(command, "$replaces_folder_id", draft.ReplacesFolderId is { } replaces ? ToSqliteId(replaces) : null);
        AddParameter(command, "$replaces_uid_validity", (long)draft.ReplacesUidValidity);
        AddParameter(command, "$replaces_uid", draft.ReplacesUid is { } uid ? (long)uid : null);
        AddParameter(command, "$is_deleted", draft.IsDeleted ? 1 : 0);
        AddParameter(command, "$updated_at", draft.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (attachments is { Count: > 0 })
        {
            await SyncAttachmentsAsync(connection, transaction, draft.Id, attachments, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SetOpenAsync(Guid id, bool isOpen, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(
            "UPDATE drafts SET is_open = $value WHERE id = $id;",
            id,
            command => AddParameter(command, "$value", isOpen ? 1 : 0),
            cancellationToken);
    }

    public Task MarkUploadedAsync(Guid id, int revision, Guid folderId, uint uid, uint validity, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(
            """
            UPDATE drafts
            SET uploaded_revision = MAX(uploaded_revision, $revision),
                uploaded_folder_id = $folder_id,
                replaces_folder_id = $folder_id,
                replaces_uid = $uid, replaces_uid_validity = $validity
            WHERE id = $id;
            """,
            id,
            command =>
            {
                AddParameter(command, "$uid", (long)uid);
                AddParameter(command, "$validity", (long)validity);
                AddParameter(command, "$revision", revision);
                AddParameter(command, "$folder_id", ToSqliteId(folderId));
            },
            cancellationToken);
    }

    public async Task SetSendAttemptAsync(Guid id, string? messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE drafts SET send_message_id = $message_id WHERE id = $id AND is_deleted = 0;";
        AddParameter(command, "$id", ToSqliteId(id));
        AddParameter(command, "$message_id", messageId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1 && messageId != null)
            throw new InvalidOperationException("The draft is gone.");
    }

    public Task MarkDeletedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync("UPDATE drafts SET is_deleted = 1, is_open = 0 WHERE id = $id;", id, null, cancellationToken);
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync("DELETE FROM drafts WHERE id = $id;", id, null, cancellationToken);
    }

    private async Task ExecuteAsync(
        string sql,
        Guid id,
        Action<SqliteCommand>? addParameters,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameter(command, "$id", ToSqliteId(id));
        addParameters?.Invoke(command);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Now()
    {
        return DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyList<Draft>> ReadDraftsAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var drafts = new List<Draft>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            drafts.Add(new Draft(
                GetGuid(reader, "id"),
                GetNullableGuid(reader, "account_id"),
                reader.GetString(reader.GetOrdinal("to_text")),
                reader.GetString(reader.GetOrdinal("cc_text")),
                reader.GetString(reader.GetOrdinal("bcc_text")),
                reader.GetString(reader.GetOrdinal("subject")),
                reader.GetString(reader.GetOrdinal("body")),
                GetNullableString(reader, "in_reply_to"),
                reader.GetString(reader.GetOrdinal("references_header")).Split(' ', StringSplitOptions.RemoveEmptyEntries),
                GetNullableString(reader, "source_key"),
                GetBoolean(reader, "is_open"),
                reader.GetInt32(reader.GetOrdinal("revision")),
                reader.GetInt32(reader.GetOrdinal("uploaded_revision")),
                GetNullableGuid(reader, "uploaded_folder_id"),
                GetNullableGuid(reader, "replaces_folder_id"),
                reader.IsDBNull(reader.GetOrdinal("replaces_uid")) ? null : checked((uint)reader.GetInt64(reader.GetOrdinal("replaces_uid"))),
                GetBoolean(reader, "is_deleted"),
                DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("updated_at")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                GetNullableString(reader, "body_html"),
                checked((uint)reader.GetInt64(reader.GetOrdinal("replaces_uid_validity"))),
                GetNullableString(reader, "send_message_id"),
                GetBoolean(reader, "has_attachments"),
                reader.GetInt64(reader.GetOrdinal("attachment_bytes"))));
        }

        return drafts;
    }

    private static string? GetNullableString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static Guid? GetNullableGuid(SqliteDataReader reader, string name)
    {
        return GetNullableString(reader, name) is { } value ? Guid.Parse(value) : null;
    }

    private const string SelectSql = """
        SELECT
            id, account_id, to_text, cc_text, bcc_text, subject, body, body_html, in_reply_to, references_header,
            source_key, is_open, revision, uploaded_revision, uploaded_folder_id, replaces_folder_id,
            replaces_uid, replaces_uid_validity, is_deleted, updated_at, send_message_id,
            EXISTS (SELECT 1 FROM draft_attachments WHERE draft_id = drafts.id) AS has_attachments,
            (SELECT COALESCE(SUM(length(content)), 0) FROM draft_attachments WHERE draft_id = drafts.id) AS attachment_bytes
        FROM drafts
        """;
}
