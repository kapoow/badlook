using Badlook.Core.Settings;
using Badlook.Storage.Settings;

namespace Badlook.Storage.Tests;

public sealed class JsonAppSettingsStoreTests
{
    [Fact]
    public async Task NewProfileFilesRemainPrivateAcrossSettingsReplacement()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = CreateSettingsPath();
        var directory = Path.GetDirectoryName(path)!;
        var settings = new JsonAppSettingsStore(path);
        await settings.SaveAsync(new AppSettings());
        await settings.SaveAsync(new AppSettings { LastSentFromAddress = "sender@example.test" });
        var database = new Database.LocalMailDatabase(Path.Combine(directory, "badlook.sqlite"));
        await database.InitializeAsync();

        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        Assert.Equal(owner, File.GetUnixFileMode(path));
        Assert.Equal(owner, File.GetUnixFileMode(database.DatabasePath));
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(database.DatabasePath + suffix))
                Assert.Equal(owner, File.GetUnixFileMode(database.DatabasePath + suffix));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task Load_WithoutFile_ReturnsDefaults()
    {
        var store = new JsonAppSettingsStore(CreateSettingsPath());

        var settings = await store.LoadAsync();

        Assert.Equal(new AppSettings(), settings);
        Assert.Equal(NewMessageSenderMode.SelectedMessage, settings.NewMessageSender);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.SyncInterval);
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsAndCreatesTheDirectory()
    {
        var path = CreateSettingsPath();
        var saved = new AppSettings
        {
            NewMessageSender = NewMessageSenderMode.FixedAccount,
            NewMessageSenderAddress = "work@example.com",
            SyncIntervalMinutes = 0,
            LastSentFromAddress = "home@example.com",
        };

        await new JsonAppSettingsStore(path).SaveAsync(saved);
        var loaded = await new JsonAppSettingsStore(path).LoadAsync();

        Assert.Equal(saved, loaded);
        Assert.Null(loaded.SyncInterval);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Save_WritesReadableJson()
    {
        var path = CreateSettingsPath();

        await new JsonAppSettingsStore(path).SaveAsync(new AppSettings { NewMessageSender = NewMessageSenderMode.LastUsed });

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"newMessageSender\": \"lastUsed\"", json);
        Assert.Contains("\"syncIntervalMinutes\": 5", json);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{ \"newMessageSender\": \"sometimes\" }")]
    public async Task Load_UnreadableFile_ReturnsDefaults(string content)
    {
        var path = CreateSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);

        Assert.Equal(new AppSettings(), await new JsonAppSettingsStore(path).LoadAsync());
    }

    [Fact]
    public async Task Load_FixesInvalidValuesAndKeepsTheRest()
    {
        var path = CreateSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {
              "newMessageSender": 42,
              "syncIntervalMinutes": -3,
              "lastSentFromAddress": "home@example.com",
              "somethingFromANewerVersion": true
            }
            """);

        var settings = await new JsonAppSettingsStore(path).LoadAsync();

        Assert.Equal(NewMessageSenderMode.SelectedMessage, settings.NewMessageSender);
        Assert.Equal(AppSettings.DefaultSyncIntervalMinutes, settings.SyncIntervalMinutes);
        Assert.Equal("home@example.com", settings.LastSentFromAddress);
    }

    private static string CreateSettingsPath()
    {
        return Path.Combine(Path.GetTempPath(), "badlook-storage-tests", Guid.NewGuid().ToString("N"), "settings.json");
    }
}
