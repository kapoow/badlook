using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqlitePendingFlagChangeRepository : SqliteRepositoryBase, IPendingFlagChangeRepository
{
    public SqlitePendingFlagChangeRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task QueueAsync(
        MailMessage message,
        MessageFlagKind flag,
        bool value,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = QueueSql;
        AddParameter(command, "$message_id", ToSqliteId(message.Id));
        AddParameter(command, "$flag", (int)flag);
        AddParameter(command, "$value", value ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAndQueueAsync(Guid messageId, MessageFlagKind flag, bool value, CancellationToken cancellationToken = default)
    {
        var column = flag switch
        {
            MessageFlagKind.Seen => "is_read",
            MessageFlagKind.Flagged => "is_flagged",
            _ => throw new ArgumentOutOfRangeException(nameof(flag)),
        };

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = $"UPDATE messages SET {column} = $value, updated_at = CURRENT_TIMESTAMP WHERE id = $message_id;";
        AddParameter(update, "$message_id", ToSqliteId(messageId));
        AddParameter(update, "$value", value ? 1 : 0);
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The message is gone.");

        await using var queue = connection.CreateCommand();
        queue.Transaction = transaction;
        queue.CommandText = QueueSql;
        AddParameter(queue, "$message_id", ToSqliteId(messageId));
        AddParameter(queue, "$flag", (int)flag);
        AddParameter(queue, "$value", value ? 1 : 0);
        await queue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string QueueSql = """
        INSERT INTO pending_flag_changes (message_id, flag, value)
        VALUES ($message_id, $flag, $value)
        ON CONFLICT(message_id, flag) DO UPDATE SET
            value = excluded.value,
            attempts = 0,
            last_error = NULL,
            updated_at = CURRENT_TIMESTAMP;
        """;

    public async Task<PendingFlagChange?> GetAsync(
        Guid messageId,
        MessageFlagKind flag,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE pending_flag_changes.message_id = $message_id
               AND pending_flag_changes.flag = $flag
             LIMIT 1;
            """;
        AddParameter(command, "$message_id", ToSqliteId(messageId));
        AddParameter(command, "$flag", (int)flag);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadChange(reader)
            : null;
    }

    public async Task<IReadOnlyList<PendingFlagChange>> ListByAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE messages.account_id = $account_id
             ORDER BY pending_flag_changes.created_at;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));

        var changes = new List<PendingFlagChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            changes.Add(ReadChange(reader));
        }

        return changes;
    }

    public async Task CompleteAsync(PendingFlagChange change, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_flag_changes
            WHERE message_id = $message_id
              AND flag = $flag
              AND value = $value;
            """;
        AddKeyParameters(command, change);
        AddParameter(command, "$value", change.Value ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordFailureAsync(
        PendingFlagChange change,
        string error,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_flag_changes
            SET attempts = attempts + 1,
                last_error = $last_error,
                updated_at = CURRENT_TIMESTAMP
            WHERE message_id = $message_id
              AND flag = $flag AND value = $value;
            """;
        AddKeyParameters(command, change);
        AddParameter(command, "$value", change.Value ? 1 : 0);
        AddParameter(command, "$last_error", error);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(PendingFlagChange change, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM pending_flag_changes
            WHERE message_id = $message_id
              AND flag = $flag;
            """;
        AddKeyParameters(command, change);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddKeyParameters(SqliteCommand command, PendingFlagChange change)
    {
        AddParameter(command, "$message_id", ToSqliteId(change.MessageId));
        AddParameter(command, "$flag", (int)change.Flag);
    }

    private static PendingFlagChange ReadChange(SqliteDataReader reader)
    {
        var lastErrorOrdinal = reader.GetOrdinal("last_error");
        return new PendingFlagChange(
            GetGuid(reader, "message_id"),
            GetGuid(reader, "account_id"),
            GetGuid(reader, "folder_id"),
            checked((uint)reader.GetInt64(reader.GetOrdinal("imap_uid"))),
            (MessageFlagKind)reader.GetInt32(reader.GetOrdinal("flag")),
            GetBoolean(reader, "value"),
            reader.GetInt32(reader.GetOrdinal("attempts")),
            reader.IsDBNull(lastErrorOrdinal) ? null : reader.GetString(lastErrorOrdinal),
            checked((uint)reader.GetInt64(reader.GetOrdinal("uid_validity"))),
            reader.GetString(reader.GetOrdinal("subject")));
    }

    // Message location comes from the messages table, so it stays current
    private const string SelectSql = """
        SELECT
            pending_flag_changes.message_id,
            messages.account_id,
            messages.folder_id,
            messages.imap_uid,
            messages.uid_validity,
            messages.subject,
            pending_flag_changes.flag,
            pending_flag_changes.value,
            pending_flag_changes.attempts,
            pending_flag_changes.last_error
        FROM pending_flag_changes
        INNER JOIN messages ON messages.id = pending_flag_changes.message_id
        """;
}
