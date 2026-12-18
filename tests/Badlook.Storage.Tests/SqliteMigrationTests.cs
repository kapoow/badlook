using Badlook.Storage.Database;
using Badlook.Storage.Database.Migrations;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Tests;

public sealed class SqliteMigrationTests
{
    private static readonly SqliteMigration Baseline = new(1, "Baseline", "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);");

    [Fact]
    public async Task NewDatabase_IsMigratedToLatestVersion()
    {
        var databasePath = CreateDatabasePath();

        await new SqliteDatabaseInitializer(databasePath).InitializeAsync();

        Assert.Equal(SqliteMigrations.LatestVersion, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
        Assert.True(await TableExistsAsync(databasePath, "accounts"));
        Assert.True(await TableExistsAsync(databasePath, "folders"));
        Assert.True(await TableExistsAsync(databasePath, "messages"));
    }

    [Fact]
    public async Task UnversionedDatabase_AdoptsBaselineAndKeepsData()
    {
        var databasePath = CreateDatabasePath();

        // A database created before versioning: the version 1 tables exist, user_version is 0
        await new SqliteDatabaseInitializer(databasePath, SqliteMigrations.All.Take(1).ToList()).InitializeAsync();
        await ExecuteAsync(databasePath, """
            INSERT INTO accounts (id, display_name, email_address, normalized_email_address,
                imap_host, imap_port, imap_use_ssl, smtp_host, smtp_port, smtp_use_ssl)
            VALUES ('a1', 'Me', 'me@example.com', 'me@example.com', 'imap', 993, 1, 'smtp', 465, 1);
            PRAGMA user_version = 0;
            """);

        await new SqliteDatabaseInitializer(databasePath).InitializeAsync();

        Assert.Equal(SqliteMigrations.LatestVersion, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
        Assert.Equal(1L, await ScalarAsync(databasePath, "SELECT COUNT(*) FROM accounts;"));
    }

    [Fact]
    public async Task CachedDates_ConvertToUtcAcrossMidnightWithoutRounding()
    {
        var path = CreateDatabasePath();
        await new SqliteDatabaseInitializer(path, SqliteMigrations.All.Take(10).ToList()).InitializeAsync();
        await ExecuteAsync(path, """
            INSERT INTO accounts (id, display_name, email_address, normalized_email_address,
                imap_host, imap_port, imap_use_ssl, smtp_host, smtp_port, smtp_use_ssl)
            VALUES ('a', 'Me', 'me@example.com', 'me@example.com', 'imap', 993, 1, 'smtp', 465, 1);
            INSERT INTO folders (id, account_id, name, full_name, role)
            VALUES ('f', 'a', 'Inbox', 'INBOX', 1);
            INSERT INTO messages (id, account_id, folder_id, imap_uid, message_id, subject, from_address,
                from_normalized_address, date, is_read, is_flagged, has_attachments, preview_text)
            VALUES ('m', 'a', 'f', 1, 'id', 'Hello', 'me@example.com', 'me@example.com',
                '2026-12-14T01:15:59.9999999+05:30', 0, 0, 0, '');
            """);

        await new SqliteDatabaseInitializer(path).InitializeAsync();

        Assert.Equal("2026-12-13T19:45:59.9999999+00:00", await ScalarAsync(path, "SELECT date FROM messages;"));
    }

    [Fact]
    public async Task PendingMigrations_AreAppliedOnceInOrder()
    {
        var databasePath = CreateDatabasePath();
        await new SqliteDatabaseInitializer(databasePath, [Baseline]).InitializeAsync();
        await ExecuteAsync(databasePath, "INSERT INTO items (name) VALUES ('kept');");

        var migrations = new[]
        {
            Baseline,
            new SqliteMigration(2, "Add color", "ALTER TABLE items ADD COLUMN color TEXT NULL;"),
            new SqliteMigration(3, "Default color", "UPDATE items SET color = 'blue';"),
        };

        await new SqliteDatabaseInitializer(databasePath, migrations).InitializeAsync();
        await new SqliteDatabaseInitializer(databasePath, migrations).InitializeAsync();

        Assert.Equal(3, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
        Assert.Equal("blue", await ScalarAsync(databasePath, "SELECT color FROM items WHERE name = 'kept';"));
    }

    [Fact]
    public async Task FailingMigration_IsRolledBackAndKeepsPreviousVersion()
    {
        var databasePath = CreateDatabasePath();
        await new SqliteDatabaseInitializer(databasePath, [Baseline]).InitializeAsync();

        var migrations = new[]
        {
            Baseline,
            new SqliteMigration(2, "Broken", "CREATE TABLE half_done (id INTEGER); THIS IS NOT SQL;"),
        };

        await Assert.ThrowsAsync<SqliteException>(
            () => new SqliteDatabaseInitializer(databasePath, migrations).InitializeAsync());

        Assert.Equal(1, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
        Assert.False(await TableExistsAsync(databasePath, "half_done"));
    }

    [Fact]
    public async Task MigrationLeavingForeignKeyViolation_IsRolledBack()
    {
        var databasePath = CreateDatabasePath();
        await new SqliteDatabaseInitializer(databasePath, [Baseline]).InitializeAsync();

        var migrations = new[]
        {
            Baseline,
            new SqliteMigration(2, "Orphan", """
                CREATE TABLE tags (id INTEGER PRIMARY KEY, item_id INTEGER NOT NULL REFERENCES items (id));
                INSERT INTO tags (item_id) VALUES (999);
                """),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SqliteDatabaseInitializer(databasePath, migrations).InitializeAsync());

        Assert.Equal(1, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
        Assert.False(await TableExistsAsync(databasePath, "tags"));
    }

    [Fact]
    public async Task DatabaseFromNewerAppVersion_IsRejected()
    {
        var databasePath = CreateDatabasePath();
        await new SqliteDatabaseInitializer(databasePath, [Baseline]).InitializeAsync();
        await ExecuteAsync(databasePath, "PRAGMA user_version = 5;");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SqliteDatabaseInitializer(databasePath, [Baseline]).InitializeAsync());

        Assert.Contains("newer", exception.Message);
        Assert.Equal(5, await SqliteDatabaseInitializer.GetSchemaVersionAsync(databasePath));
    }

    [Fact]
    public void MigrationVersionsWithGaps_AreRejected()
    {
        var migrations = new[] { Baseline, new SqliteMigration(3, "Gap", "SELECT 1;") };

        Assert.Throws<ArgumentException>(() => new SqliteDatabaseInitializer(CreateDatabasePath(), migrations));
    }

    [Fact]
    public void BuiltInMigrations_AreNumberedSequentially()
    {
        var versions = SqliteMigrations.All.Select(migration => migration.Version);

        Assert.Equal(Enumerable.Range(1, SqliteMigrations.All.Count), versions);
    }

    private static string CreateDatabasePath()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-storage-tests");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite");
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<bool> TableExistsAsync(string databasePath, string tableName)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }
}
