using Badlook.Storage.Database;
using Badlook.Storage.Settings;
using Microsoft.Data.Sqlite;

if (args is not [var source, var destination])
{
    Console.Error.WriteLine("Usage: Badlook.Profile <source-directory|--default> <new-directory>");
    return 2;
}

try
{
    var database = source == "--default" ? LocalMailDatabase.GetDefaultDatabasePath() : Path.Combine(source, "badlook.sqlite");
    var settings = source == "--default" ? JsonAppSettingsStore.GetDefaultSettingsPath() : Path.Combine(source, "settings.json");
    var result = ProfileSnapshot.Create(database, settings, destination);
    Console.WriteLine($"Verified offline copy. Drafts {result.Drafts}, queued flag changes {result.PendingFlags}, queued moves or deletions {result.PendingMoves}.");
    Console.WriteLine(result.HasSettings ? "Settings copied." : "No settings file found.");
    Console.WriteLine("Contains unencrypted mail. Keep offline until pending changes have been reviewed.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or ArgumentException)
{
    Console.Error.WriteLine(error switch
    {
        FileNotFoundException => "Source database not found.",
        InvalidDataException => "Database failed verification. Check integrity and use the matching Badlook version.",
        UnauthorizedAccessException => "Check access permissions and use a drive that supports private directories.",
        _ => "Copy failed. Check source, free space and permissions. The destination must be new under an existing directory."
    });
    return 1;
}
