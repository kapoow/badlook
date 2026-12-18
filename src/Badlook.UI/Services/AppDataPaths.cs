using System;
using System.IO;
using Badlook.Storage.Database;
using Badlook.Storage.Settings;

namespace Badlook.UI.Services;

/// <summary>
/// Where the mail database and settings.json live. Normally the user's data and config directories;
/// with BADLOOK_DATA_DIR set (dev flag), both go in that directory instead, so test runs (e.g. against
/// tools/testmail) never touch the real mail cache or settings. Passwords stay in the system credential store.
/// </summary>
public static class AppDataPaths
{
    public const string DataDirectoryVariable = "BADLOOK_DATA_DIR";

    /// <summary>The BADLOOK_DATA_DIR directory as a full path, or null when the default locations are used.</summary>
    public static string? DataDirectory
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(DataDirectoryVariable);
            return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
        }
    }

    public static string DatabasePath =>
        DataDirectory is { } directory ? Path.Combine(directory, "badlook.sqlite") : LocalMailDatabase.GetDefaultDatabasePath();

    public static string SettingsPath =>
        DataDirectory is { } directory ? Path.Combine(directory, "settings.json") : JsonAppSettingsStore.GetDefaultSettingsPath();
}
