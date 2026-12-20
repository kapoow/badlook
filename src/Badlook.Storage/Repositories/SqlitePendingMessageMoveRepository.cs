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
        MessageLocation source,
        MessageMoveKind kind,
        Guid? targetFolderId,
        MailFolderRole targetRole,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pending_message_moves (message_id, kind, target_folder_id, target_role)
            SELECT m.id, $kind, $target_folder_id, $target_role
            FROM messages m JOIN folders f ON m.folder_id = f.id AND f.account_id = m.account_id
            WHERE m.id = $message_id AND m.account_id = $account AND m.folder_id = $source
              AND m.imap_uid = $uid AND m.uid_validity = $validity AND f.is_missing = 0
              AND ($permanent = 0 OR (f.role = $trash AND f.uid_validity = $validity AND $validity > 0))
              AND ($target_folder_id IS NULL OR EXISTS (
                  SELECT 1 FROM folders t WHERE t.id = $target_folder_id AND t.account_id = m.account_id
                    AND t.role = $target_role AND t.id <> m.folder_id AND t.is_missing = 0))
            ON CONFLICT(message_id) DO NOTHING;
            """;
        AddParameter(command, "$message_id", ToSqliteId(source.Id));
        AddParameter(command, "$account", ToSqliteId(source.AccountId));
        AddParameter(command, "$source", ToSqliteId(source.FolderId));
        AddParameter(command, "$uid", (long)source.ImapUid);
        AddParameter(command, "$validity", (long)source.UidValidity);
        AddParameter(command, "$permanent", kind == MessageMoveKind.DeletePermanently ? 1 : 0);
        AddParameter(command, "$trash", (int)MailFolderRole.Trash);
        AddParameter(command, "$kind", (int)kind);
        AddParameter(command, "$target_folder_id", targetFolderId is { } folderId ? ToSqliteId(folderId) : null);
        AddParameter(command, "$target_role", (int)targetRole);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The message or folder changed. Refresh and try again.");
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

    // A stale dialog or late server failure must never change a replacement move.
    private const string ExpectedMove = """
        WHERE message_id = $id AND kind = $old_kind AND target_folder_id IS $old_target
          AND target_role = $old_role AND attempts = $attempts
          AND EXISTS (SELECT 1 FROM messages m WHERE m.id = $id AND m.account_id = $account
                      AND m.folder_id = $source AND m.imap_uid = $uid AND m.uid_validity = $validity)
        """;

    private static void AddExpected(SqliteCommand command, PendingMessageMove move)
    {
        AddParameter(command, "$id", ToSqliteId(move.MessageId));
        AddParameter(command, "$old_kind", (int)move.Kind);
        AddParameter(command, "$old_target", move.TargetFolderId is { } id ? ToSqliteId(id) : null);
        AddParameter(command, "$old_role", (int)move.TargetRole);
        AddParameter(command, "$attempts", move.Attempts);
        AddParameter(command, "$account", ToSqliteId(move.AccountId));
        AddParameter(command, "$source", ToSqliteId(move.FolderId));
        AddParameter(command, "$uid", (long)move.ImapUid);
        AddParameter(command, "$validity", (long)move.UidValidity);
    }

    public async Task<bool> ReviseAsync(PendingMessageMove expected, MailFolder? target, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        AddExpected(command, expected);
        if (target == null)
            command.CommandText = "DELETE FROM pending_message_moves " + ExpectedMove;
        else
        {
            if (expected.Kind == MessageMoveKind.DeletePermanently)
                return false;
            command.CommandText = """
                UPDATE pending_message_moves SET kind = $kind, target_folder_id = $target,
                    target_role = $role, attempts = 0, last_error = NULL
                """ + " " + ExpectedMove + """
                 AND EXISTS (SELECT 1 FROM folders WHERE id = $target AND id <> $source
                             AND account_id = $account AND role = $role AND is_missing = 0)
                """;
            AddParameter(command, "$kind", (int)MessageMoveKind.ToFolder);
            AddParameter(command, "$target", ToSqliteId(target.Id));
            AddParameter(command, "$role", (int)target.Role);
        }
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task RecordFailureAsync(PendingMessageMove expected, string error, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE pending_message_moves
            SET attempts = attempts + 1, last_error = $last_error
            """ + " " + ExpectedMove;
        AddExpected(command, expected);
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
            checked((uint)reader.GetInt64(reader.GetOrdinal("uid_validity"))),
            reader.GetString(reader.GetOrdinal("subject")));
    }

    // The message's current location comes from the messages table
    private const string SelectSql = """
        SELECT
            pending_message_moves.message_id,
            messages.account_id,
            messages.folder_id,
            messages.imap_uid,
            messages.uid_validity,
            messages.subject,
            pending_message_moves.kind,
            pending_message_moves.target_folder_id,
            pending_message_moves.target_role,
            pending_message_moves.attempts,
            pending_message_moves.last_error
        FROM pending_message_moves
        INNER JOIN messages ON messages.id = pending_message_moves.message_id
        """;
}
