using Badlook.Core.Mail;

namespace Badlook.Storage.Repositories;

public sealed partial class SqliteMailMessageRepository
{
    public async Task ReconcileGenerationAsync(Guid folderId, uint validity, CancellationToken cancellationToken = default)
    {
        if (validity == 0)
            throw new ArgumentOutOfRangeException(nameof(validity));
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Deleting a cached message cascades into both queues. Preserve the intent first.
        command.CommandText = """
            INSERT INTO sync_conflicts(folder_id, uid_validity, imap_uid, message_id, subject,
                                       flag, value, kind, target_folder_id, target_role)
            SELECT m.folder_id, m.uid_validity, m.imap_uid, m.message_id, m.subject,
                   f.flag, f.value, v.kind, v.target_folder_id, v.target_role
            FROM messages m
            LEFT JOIN pending_flag_changes f ON f.message_id = m.id
            LEFT JOIN pending_message_moves v ON v.message_id = m.id
            WHERE m.folder_id = $id AND m.uid_validity <> $validity
              AND (f.flag IS NOT NULL OR v.kind IS NOT NULL);
            DELETE FROM messages WHERE folder_id = $id AND uid_validity <> $validity;
            UPDATE folders SET uid_validity = $validity, highest_mod_seq = NULL
            WHERE id = $id AND (uid_validity IS NULL OR uid_validity <> $validity);
            """;
        AddParameter(command, "$id", ToSqliteId(folderId));
        AddParameter(command, "$validity", (long)validity);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SyncConflict>> ListConflictsAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, f.name, c.subject, c.flag, c.value, c.kind, t.name, c.target_role
            FROM sync_conflicts c JOIN folders f ON f.id = c.folder_id
            LEFT JOIN folders t ON t.id = c.target_folder_id
            WHERE f.account_id = $account ORDER BY c.id;
            """;
        AddParameter(command, "$account", ToSqliteId(accountId));
        var result = new List<SyncConflict>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new SyncConflict(reader.GetInt64(0), accountId, reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : (MessageFlagKind)reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : (MessageMoveKind)reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : (MailFolderRole)reader.GetInt32(7)));
        return result;
    }

    public async Task DismissConflictAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sync_conflicts WHERE id = $id";
        AddParameter(command, "$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
