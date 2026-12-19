using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqlitePendingMessageMoveRepository : SqliteRepositoryBase, IPendingMessageMoveRepository
{
    public SqlitePendingMessageMoveRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task QueueAsync(
        Guid messageId,
        MessageMoveKind kind,
        Guid? targetFolderId,
        MailFolderRole targetRole,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pending_message_moves (message_id, kind, target_folder_id, target_role)
            VALUES ($message_id, $kind, $target_folder_id, $target_role)
            ON CONFLICT(message_id) DO UPDATE SET
                kind = excluded.kind,
                target_folder_id = excluded.target_folder_id,
                target_role = excluded.target_role,
                attempts = 0,
                last_error = NULL;
            """;
        AddParameter(command, "$message_id", ToSqliteId(messageId));
        AddParameter(command, "$kind", (int)kind);
        AddParameter(command, "$target_folder_id", targetFolderId is { } folderId ? ToSqliteId(folderId) : null);
        AddParameter(command, "$target_role", (int)targetRole);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PendingMessageMove?> GetAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE pending_message_moves.message_id = $message_id LIMIT 1;";
        AddParameter(command, "$message_id", ToSqliteId(messageId));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadMove(reader) : null;
    }

    public async Task<IReadOnlyList<PendingMessageMove>> ListByAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectSql + """
             WHERE messages.account_id = $account_id
             ORDER BY pending_message_moves.created_at;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));

        var moves = new List<PendingMessageMove>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            moves.Add(ReadMove(reader));
        }

        return moves;
    }

    public async Task RecordFailureAsync(Guid messageId, string error, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_message_moves
            SET attempts = attempts + 1, last_error = $last_error
            WHERE message_id = $message_id;
            """;
        AddParameter(command, "$message_id", ToSqliteId(messageId));
        AddParameter(command, "$last_error", error);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_message_moves WHERE message_id = $message_id;";
        AddParameter(command, "$message_id", ToSqliteId(messageId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static PendingMessageMove ReadMove(SqliteDataReader reader)
    {
        var targetOrdinal = reader.GetOrdinal("target_folder_id");
        var errorOrdinal = reader.GetOrdinal("last_error");
        return new PendingMessageMove(
            GetGuid(reader, "message_id"),
            GetGuid(reader, "account_id"),
            GetGuid(reader, "folder_id"),
            checked((uint)reader.GetInt64(reader.GetOrdinal("imap_uid"))),
            (MessageMoveKind)reader.GetInt32(reader.GetOrdinal("kind")),
            reader.IsDBNull(targetOrdinal) ? null : Guid.Parse(reader.GetString(targetOrdinal)),
            (MailFolderRole)reader.GetInt32(reader.GetOrdinal("target_role")),
            reader.GetInt32(reader.GetOrdinal("attempts")),
            reader.IsDBNull(errorOrdinal) ? null : reader.GetString(errorOrdinal),
            checked((uint)reader.GetInt64(reader.GetOrdinal("uid_validity"))));
    }

    // The message's current location comes from the messages table
    private const string SelectSql = """
        SELECT
            pending_message_moves.message_id,
            messages.account_id,
            messages.folder_id,
            messages.imap_uid,
            messages.uid_validity,
            pending_message_moves.kind,
            pending_message_moves.target_folder_id,
            pending_message_moves.target_role,
            pending_message_moves.attempts,
            pending_message_moves.last_error
        FROM pending_message_moves
        INNER JOIN messages ON messages.id = pending_message_moves.message_id
        """;
}
