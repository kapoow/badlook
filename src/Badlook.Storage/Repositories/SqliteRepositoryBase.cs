using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public abstract class SqliteRepositoryBase
{
    private readonly string _connectionString;

    protected SqliteRepositoryBase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var connectionStringBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };

        _connectionString = connectionStringBuilder.ToString();
    }

    protected async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        Database.SqliteDatabaseInitializer.RegisterSearchFunctions(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    protected static void AddParameter(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    protected static string ToSqliteId(Guid id)
    {
        return id.ToString("D");
    }

    protected static Guid GetGuid(SqliteDataReader reader, string name)
    {
        return Guid.Parse(reader.GetString(reader.GetOrdinal(name)));
    }

    protected static bool GetBoolean(SqliteDataReader reader, string name)
    {
        return reader.GetInt64(reader.GetOrdinal(name)) != 0;
    }
}
