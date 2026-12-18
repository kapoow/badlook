using Badlook.Storage.Database.Migrations;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Database;

public sealed class SqliteDatabaseInitializer
{
    private readonly string _connectionString;
    private readonly IReadOnlyList<SqliteMigration> _migrations;

    public SqliteDatabaseInitializer(string databasePath)
        : this(databasePath, SqliteMigrations.All)
    {
    }

    public SqliteDatabaseInitializer(string databasePath, IReadOnlyList<SqliteMigration> migrations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ValidateMigrations(migrations);

        var connectionStringBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };

        _connectionString = connectionStringBuilder.ToString();
        _migrations = migrations;
    }

    internal static void RegisterSearchFunctions(SqliteConnection connection)
    {
        connection.CreateFunction<string?, string?, string>("mail_body", (text, html) =>
            !string.IsNullOrWhiteSpace(text) ? text : html == null ? "" : Core.Mail.MailHtml.ToText(html));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        RegisterSearchFunctions(connection);
        await ExecuteNonQueryAsync(connection, null, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);

        // foreign_keys can't be changed inside a transaction, and must be off while
        // migrations rebuild tables. Repositories turn it back on per connection.
        await ExecuteNonQueryAsync(connection, null, "PRAGMA foreign_keys = OFF;", cancellationToken).ConfigureAwait(false);

        try
        {
            await MigrateAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ExecuteNonQueryAsync(connection, null, "PRAGMA foreign_keys = ON;", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var latestVersion = _migrations.Count == 0 ? 0 : _migrations[^1].Version;

        var startVersion = await GetUserVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
        if (startVersion == latestVersion)
            return;

        foreach (var migration in _migrations)
        {
            // BEGIN IMMEDIATE takes the write lock up front, so if two app instances start
            // at once the second waits and then sees the version the first one wrote.
            await using var transaction = connection.BeginTransaction(deferred: false);

            var currentVersion = await GetUserVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (currentVersion > latestVersion)
            {
                throw new InvalidOperationException(
                    $"Database schema version {currentVersion} is newer than this version of Badlook supports ({latestVersion}). Update Badlook.");
            }

            if (currentVersion >= migration.Version)
                continue;

            await ExecuteNonQueryAsync(connection, transaction, migration.Sql, cancellationToken).ConfigureAwait(false);
            await EnsureForeignKeysValidAsync(connection, transaction, migration, cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, transaction, $"PRAGMA user_version = {migration.Version};", cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<int> GetSchemaVersionAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await GetUserVersionAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> GetUserVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    private static async Task EnsureForeignKeysValidAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SqliteMigration migration,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Migration {migration.Version} ({migration.Name}) left a foreign key violation in table '{reader.GetString(0)}'.");
        }
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string commandText,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateMigrations(IReadOnlyList<SqliteMigration> migrations)
    {
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].Version != i + 1)
            {
                throw new ArgumentException(
                    $"Migration versions must start at 1 and increase by 1; found {migrations[i].Version} at position {i + 1}.",
                    nameof(migrations));
            }
        }
    }
}
