using Badlook.Storage.Database.Migrations;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Database;

/// <summary>Copies persisted profile data without starting sync or accessing credentials.</summary>
public sealed record ProfileSnapshot(long Drafts, long PendingFlags, long PendingMoves, bool HasSettings)
{
    public static ProfileSnapshot Create(string databasePath, string settingsPath, string destination)
    {
        var target = new DirectoryInfo(destination);
        if (target.Parent is not { Exists: true } parent || Path.Exists(target.FullName))
            throw new IOException("Choose a new directory under an existing parent.");

        // Publish only after SQLite has closed the complete, verified copy.
        var staging = Path.Combine(parent.FullName, $".badlook-{Guid.NewGuid():N}");
        ProfileDirectory.EnsureExists(staging);
        try
        {
            if (OperatingSystem.IsWindows() && !new DirectoryInfo(staging).GetAccessControl().AreAccessRulesProtected)
                throw new UnauthorizedAccessException("The destination does not support private directories.");

            var snapshot = CopyDatabase(databasePath, Path.Combine(staging, "badlook.sqlite"));
            if (HasRegularFile(settingsPath))
            {
                using var input = File.OpenRead(settingsPath);
                using var output = ProfileDirectory.CreateFile(Path.Combine(staging, "settings.json"));
                input.CopyTo(output);
                snapshot = snapshot with { HasSettings = true };
            }
            Directory.Move(staging, target.FullName);
            return snapshot;
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static bool HasRegularFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Profile files must not be links or directories.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static ProfileSnapshot CopyDatabase(string databasePath, string destination)
    {
        if (!HasRegularFile(databasePath))
            throw new FileNotFoundException("Missing profile database.");
        using var source = Connection(databasePath, SqliteOpenMode.ReadOnly);
        source.Open();
        ProfileDirectory.CreateFile(destination).Dispose();
        using var copy = Connection(destination, SqliteOpenMode.ReadWrite);
        copy.Open();
        source.BackupDatabase(copy);

        using var command = copy.CreateCommand();
        object? Scalar(string sql)
        {
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        if (Scalar("PRAGMA journal_mode = DELETE") is not "delete" ||
            Scalar("PRAGMA user_version") is not long version || version != SqliteMigrations.LatestVersion ||
            Scalar("PRAGMA integrity_check") is not "ok" || Scalar("PRAGMA foreign_key_check") != null)
            throw new InvalidDataException("Profile verification failed.");

        return new ProfileSnapshot(
            (long)Scalar("SELECT count(*) FROM drafts WHERE is_deleted = 0")!,
            (long)Scalar("SELECT count(*) FROM pending_flag_changes")!,
            (long)Scalar("SELECT count(*) FROM pending_message_moves")!, false);
    }

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Mode = mode, Pooling = false }.ToString());
}
