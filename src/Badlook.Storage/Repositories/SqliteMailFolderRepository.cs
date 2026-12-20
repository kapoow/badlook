using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqliteMailFolderRepository : SqliteRepositoryBase, IMailFolderRepository
{
    public SqliteMailFolderRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task<IReadOnlyList<MailFolder>> ListByAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = FolderSelectSql + " WHERE account_id = $account_id ORDER BY role, name;";
        AddParameter(command, "$account_id", ToSqliteId(accountId));

        var folders = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            folders.Add(ReadFolder(reader));
        }

        return folders;
    }

    public async Task<MailFolder?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = FolderSelectSql + " WHERE id = $id LIMIT 1;";
        AddParameter(command, "$id", ToSqliteId(id));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadFolder(reader)
            : null;
    }

    public async Task<MailFolder?> GetByFullNameAsync(
        Guid accountId,
        string fullName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = FolderSelectSql + """
             WHERE account_id = $account_id
               AND full_name = $full_name
             LIMIT 1;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        AddParameter(command, "$full_name", fullName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadFolder(reader)
            : null;
    }

    public async Task<MailFolder?> GetByRoleAsync(
        Guid accountId,
        MailFolderRole role,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = FolderSelectSql + """
             WHERE account_id = $account_id
               AND role = $role
               AND is_missing = 0
             LIMIT 1;
            """;
        AddParameter(command, "$account_id", ToSqliteId(accountId));
        AddParameter(command, "$role", (int)role);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadFolder(reader)
            : null;
    }

    public async Task AddAsync(MailFolder folder, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO folders (
                id,
                account_id,
                name,
                full_name,
                role,
                server_role,
                role_source,
                is_missing
            )
            VALUES (
                $id,
                $account_id,
                $name,
                $full_name,
                $role,
                $server_role,
                $role_source,
                $is_missing
            );
            """;

        AddFolderParameters(command, folder);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertAsync(MailFolder folder, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO folders (
                id,
                account_id,
                name,
                full_name,
                role,
                server_role,
                role_source,
                is_missing
            )
            VALUES (
                $id,
                $account_id,
                $name,
                $full_name,
                $role,
                $server_role,
                $role_source,
                $is_missing
            )
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                name = excluded.name,
                full_name = excluded.full_name,
                role = excluded.role,
                server_role = excluded.server_role,
                role_source = excluded.role_source,
                is_missing = excluded.is_missing,
                updated_at = CURRENT_TIMESTAMP;
            """;

        AddFolderParameters(command, folder);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SaveChangesAsync(
        IReadOnlyList<MailFolder> before,
        IReadOnlyList<MailFolder> after,
        Core.Accounts.MailAccount? fromServer = null,
        CancellationToken cancellationToken = default)
    {
        var previous = before.ToDictionary(folder => folder.Id);
        var changes = after.Where(folder => !previous.TryGetValue(folder.Id, out var old) || old != folder).ToList();
        if (changes.Count == 0)
            return true;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();

        // Checked in the same transaction, so a sync still talking to an account's old mailbox can't add to the new one
        if (fromServer != null)
        {
            await using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM accounts WHERE id = $account_id AND mailbox_id = $mailbox_id;";
            AddParameter(check, "$account_id", ToSqliteId(fromServer.Id));
            AddParameter(check, "$mailbox_id", ToSqliteId(fromServer.MailboxId));
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) == null
                || changes.Any(folder => folder.AccountId != fromServer.Id))
                throw new MailboxChangedException();
        }

        foreach (var folder in changes)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            AddFolderParameters(command, folder);
            if (previous.TryGetValue(folder.Id, out var old))
            {
                // Only if the stored folder is still the one the change was worked out from
                command.CommandText = """
                    UPDATE folders SET name = $name, full_name = $full_name, role = $role, server_role = $server_role,
                        role_source = $role_source, is_missing = $is_missing, updated_at = CURRENT_TIMESTAMP
                    WHERE id = $id AND account_id = $account_id AND name = $old_name AND full_name = $old_full_name
                      AND role = $old_role AND server_role = $old_server_role AND role_source = $old_role_source
                      AND is_missing = $old_is_missing;
                    """;
                AddParameter(command, "$old_name", old.Name);
                AddParameter(command, "$old_full_name", old.FullName);
                AddParameter(command, "$old_role", (int)old.Role);
                AddParameter(command, "$old_server_role", (int)old.ServerRole);
                AddParameter(command, "$old_role_source", (int)old.RoleSource);
                AddParameter(command, "$old_is_missing", old.IsMissing ? 1 : 0);
            }
            else
            {
                command.CommandText = """
                    INSERT INTO folders (id, account_id, name, full_name, role, server_role, role_source, is_missing)
                    SELECT $id, $account_id, $name, $full_name, $role, $server_role, $role_source, $is_missing
                    WHERE NOT EXISTS (SELECT 1 FROM folders WHERE id = $id OR (account_id = $account_id AND full_name = $full_name));
                    """;
            }

            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<MailFolderSyncState?> GetSyncStateAsync(
        Guid folderId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT uid_validity, highest_mod_seq
            FROM folders
            WHERE id = $id
            LIMIT 1;
            """;
        AddParameter(command, "$id", ToSqliteId(folderId));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
            return null;

        return new MailFolderSyncState(
            checked((uint)reader.GetInt64(0)),
            reader.IsDBNull(1) ? null : checked((ulong)reader.GetInt64(1)));
    }

    public async Task SetSyncStateAsync(
        Guid folderId,
        MailFolderSyncState? state,
        CancellationToken cancellationToken = default,
        DateTimeOffset? successfulAt = null)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE folders
            SET uid_validity = $uid_validity,
                highest_mod_seq = $highest_mod_seq,
                last_sync = COALESCE($success, last_sync),
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id;
            """;
        AddParameter(command, "$id", ToSqliteId(folderId));
        AddParameter(command, "$success", successfulAt?.ToUnixTimeMilliseconds());
        AddParameter(command, "$uid_validity", state is null ? null : (long)state.UidValidity);
        AddParameter(command, "$highest_mod_seq", state?.HighestModSeq is { } modSeq ? checked((long)modSeq) : null);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddFolderParameters(SqliteCommand command, MailFolder folder)
    {
        AddParameter(command, "$id", ToSqliteId(folder.Id));
        AddParameter(command, "$account_id", ToSqliteId(folder.AccountId));
        AddParameter(command, "$name", folder.Name);
        AddParameter(command, "$full_name", folder.FullName);
        AddParameter(command, "$role", (int)folder.Role);
        AddParameter(command, "$server_role", (int)folder.ServerRole);
        AddParameter(command, "$role_source", (int)folder.RoleSource);
        AddParameter(command, "$is_missing", folder.IsMissing ? 1 : 0);
    }

    private static MailFolder ReadFolder(SqliteDataReader reader)
    {
        return new MailFolder(
            GetGuid(reader, "id"),
            GetGuid(reader, "account_id"),
            reader.GetString(reader.GetOrdinal("name")),
            reader.GetString(reader.GetOrdinal("full_name")),
            (MailFolderRole)reader.GetInt32(reader.GetOrdinal("role")),
            (MailFolderRole)reader.GetInt32(reader.GetOrdinal("server_role")),
            (MailFolderRoleSource)reader.GetInt32(reader.GetOrdinal("role_source")),
            GetBoolean(reader, "is_missing"),
            reader["last_sync"] is long time ? DateTimeOffset.FromUnixTimeMilliseconds(time) : null);
    }

    private const string FolderSelectSql = """
        SELECT
            id,
            account_id,
            name,
            full_name,
            role,
            server_role,
            role_source,
            is_missing,
            last_sync
        FROM folders
        """;
}
