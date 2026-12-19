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
                role_source
            )
            VALUES (
                $id,
                $account_id,
                $name,
                $full_name,
                $role,
                $server_role,
                $role_source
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
                role_source
            )
            VALUES (
                $id,
                $account_id,
                $name,
                $full_name,
                $role,
                $server_role,
                $role_source
            )
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                name = excluded.name,
                full_name = excluded.full_name,
                role = excluded.role,
                server_role = excluded.server_role,
                role_source = excluded.role_source,
                updated_at = CURRENT_TIMESTAMP;
            """;

        AddFolderParameters(command, folder);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertFromServerAsync(MailFolder folder, Core.Accounts.MailAccount account, CancellationToken cancellationToken = default)
    {
        if (folder.AccountId != account.Id)
            throw new ArgumentException("The folder belongs to another account.", nameof(folder));

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Checked in the same statement, so a sync still talking to an account's old mailbox can't add to the new one
        command.CommandText = """
            INSERT INTO folders (id, account_id, name, full_name, role, server_role, role_source)
            SELECT $id, $account_id, $name, $full_name, $role, $server_role, $role_source
            WHERE EXISTS (SELECT 1 FROM accounts WHERE id = $account_id AND mailbox_id = $mailbox_id)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                full_name = excluded.full_name,
                role = excluded.role,
                server_role = excluded.server_role,
                role_source = excluded.role_source,
                updated_at = CURRENT_TIMESTAMP
            WHERE folders.account_id = excluded.account_id;
            """;

        AddFolderParameters(command, folder);
        AddParameter(command, "$mailbox_id", ToSqliteId(account.MailboxId));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new MailboxChangedException();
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
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE folders
            SET uid_validity = $uid_validity,
                highest_mod_seq = $highest_mod_seq,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id;
            """;
        AddParameter(command, "$id", ToSqliteId(folderId));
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
            (MailFolderRoleSource)reader.GetInt32(reader.GetOrdinal("role_source")));
    }

    private const string FolderSelectSql = """
        SELECT
            id,
            account_id,
            name,
            full_name,
            role,
            server_role,
            role_source
        FROM folders
        """;
}
