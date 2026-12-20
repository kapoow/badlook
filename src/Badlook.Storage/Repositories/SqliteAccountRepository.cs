using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqliteAccountRepository : SqliteRepositoryBase, IAccountRepository
{
    public SqliteAccountRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task<MailAccount?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = AccountSelectSql + " WHERE id = $id LIMIT 1;";
        AddParameter(command, "$id", ToSqliteId(id));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadAccount(reader)
            : null;
    }

    public async Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = AccountSelectSql + " ORDER BY display_name, email_address;";

        var accounts = new List<MailAccount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            accounts.Add(ReadAccount(reader));
        }

        return accounts;
    }

    public async Task<IReadOnlyList<PendingLoginCleanup>> ListLoginCleanupAsync()
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM pending_login_cleanup ORDER BY cleanup_id;";
        var pending = new List<PendingLoginCleanup>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            pending.Add(new(reader.GetInt64(0), ReadAccount(reader)));
        return pending;
    }

    public async Task CompleteLoginCleanupAsync(long id)
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_login_cleanup WHERE cleanup_id = $id;";
        AddParameter(command, "$id", id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task UpsertAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accounts (
                id,
                display_name,
                email_address,
                normalized_email_address,
                imap_host,
                imap_port,
                imap_use_ssl,
                smtp_host,
                smtp_port,
                smtp_use_ssl,
                mailbox_id
            )
            VALUES (
                $id,
                $display_name,
                $email_address,
                $normalized_email_address,
                $imap_host,
                $imap_port,
                $imap_use_ssl,
                $smtp_host,
                $smtp_port,
                $smtp_use_ssl,
                $mailbox_id
            )
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                email_address = excluded.email_address,
                normalized_email_address = excluded.normalized_email_address,
                imap_host = excluded.imap_host,
                imap_port = excluded.imap_port,
                imap_use_ssl = excluded.imap_use_ssl,
                smtp_host = excluded.smtp_host,
                smtp_port = excluded.smtp_port,
                smtp_use_ssl = excluded.smtp_use_ssl,
                updated_at = CURRENT_TIMESTAMP;
            """;

        AddAccountParameters(command, account);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Delete drafts before the account foreign key can set their account_id to NULL.
        command.CommandText = """
            DELETE FROM drafts WHERE account_id = $id;
            DELETE FROM accounts WHERE id = $id;
            """;
        AddParameter(command, "$id", ToSqliteId(id));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MailAccount> ReplaceMailboxAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        var replaced = account with { MailboxId = Guid.NewGuid() };
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Folders take their mail, queued moves and flag changes, conflicts and search keys with them.
        // A draft keeps its text and attachments; a later save uploads it to the new mailbox.
        command.CommandText = """
            DELETE FROM drafts WHERE account_id = $id AND is_deleted = 1;
            UPDATE drafts SET uploaded_revision = 0, uploaded_folder_id = NULL,
                replaces_folder_id = NULL, replaces_uid = NULL, replaces_uid_validity = 0
            WHERE account_id = $id;
            DELETE FROM folders WHERE account_id = $id;
            DELETE FROM messages WHERE account_id = $id;
            UPDATE accounts SET
                display_name = $display_name,
                email_address = $email_address,
                normalized_email_address = $normalized_email_address,
                imap_host = $imap_host,
                imap_port = $imap_port,
                imap_use_ssl = $imap_use_ssl,
                smtp_host = $smtp_host,
                smtp_port = $smtp_port,
                smtp_use_ssl = $smtp_use_ssl,
                mailbox_id = $mailbox_id,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = $id;
            SELECT changes();
            """;
        AddAccountParameters(command, replaced);
        var updated = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        if (updated != 1)
            throw new InvalidOperationException("The account is gone.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return replaced;
    }

    private static void AddAccountParameters(SqliteCommand command, MailAccount account)
    {
        AddParameter(command, "$id", ToSqliteId(account.Id));
        AddParameter(command, "$display_name", account.DisplayName);
        AddParameter(command, "$email_address", account.EmailAddress.Address);
        AddParameter(command, "$normalized_email_address", account.EmailAddress.NormalizedAddress);
        AddParameter(command, "$imap_host", account.ImapHost);
        AddParameter(command, "$imap_port", account.ImapPort);
        AddParameter(command, "$imap_use_ssl", account.ImapUseSsl ? 1 : 0);
        AddParameter(command, "$smtp_host", account.SmtpHost);
        AddParameter(command, "$smtp_port", account.SmtpPort);
        AddParameter(command, "$smtp_use_ssl", account.SmtpUseSsl ? 1 : 0);
        AddParameter(command, "$mailbox_id", ToSqliteId(account.MailboxId));
    }

    private static MailAccount ReadAccount(SqliteDataReader reader)
    {
        return new MailAccount(
            GetGuid(reader, "id"),
            reader.GetString(reader.GetOrdinal("display_name")),
            new EmailAddress(reader.GetString(reader.GetOrdinal("email_address"))),
            reader.GetString(reader.GetOrdinal("imap_host")),
            reader.GetInt32(reader.GetOrdinal("imap_port")),
            GetBoolean(reader, "imap_use_ssl"),
            reader.GetString(reader.GetOrdinal("smtp_host")),
            reader.GetInt32(reader.GetOrdinal("smtp_port")),
            GetBoolean(reader, "smtp_use_ssl"),
            GetGuid(reader, "mailbox_id"));
    }

    private const string AccountSelectSql = """
        SELECT
            id,
            display_name,
            email_address,
            normalized_email_address,
            imap_host,
            imap_port,
            imap_use_ssl,
            smtp_host,
            smtp_port,
            smtp_use_ssl,
            mailbox_id
        FROM accounts
        """;
}
