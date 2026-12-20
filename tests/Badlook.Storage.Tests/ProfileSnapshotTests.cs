using System.Security.Principal;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Core.Settings;
using Badlook.Storage.Database;
using Badlook.Storage.Settings;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Tests;

public sealed class ProfileSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("badlook-snapshot-");
    private readonly List<SqliteConnection> _pools = [];

    private async Task<LocalMailDatabase> OpenAsync(string name)
    {
        var path = Path.Combine(_root.FullName, name, "badlook.sqlite");
        _pools.Add(new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString()));
        var database = new LocalMailDatabase(path);
        await database.InitializeAsync();
        return database;
    }

    [Fact]
    public async Task OfflineRestore_PreservesCommittedWalDataWithoutCredentialsOrCacheFiles()
    {
        var db = await OpenAsync("live");
        var settings = new JsonAppSettingsStore(Path.Combine(_root.FullName, "config", "settings.json"));
        var preferences = new AppSettings { SyncIntervalMinutes = 0, LastSentFromAddress = "me@example.invalid" };
        await settings.SaveAsync(preferences);
        var account = new MailAccount(Guid.NewGuid(), "Test", new EmailAddress("me@example.invalid"),
            "imap.invalid", 993, true, "smtp.invalid", 465, true);
        await db.Accounts.UpsertAsync(account);
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await db.Folders.AddAsync(inbox);
        var message = new MailMessage(Guid.NewGuid(), account.Id, inbox.Id, 1, "<test@example.invalid>", "Test",
            account.EmailAddress, DateTimeOffset.UtcNow, false, false, false, "Preview", "Body", null, UidValidity: 3);
        await db.Messages.AddAsync(message);
        await db.PendingFlagChanges.SetAndQueueAsync(message.Id, MessageFlagKind.Seen, true);
        await db.PendingMoves.QueueAsync(MessageLocation.From(message), MessageMoveKind.ToRole, null, MailFolderRole.Archive);

        var attachment = new AttachmentData(Guid.NewGuid(), "file.bin", "application/octet-stream", [1, 2, 3]);
        var draft = new DraftContent(Guid.NewGuid(), account.Id, "", "", "", "Offline", "Text", null, [], null,
            [attachment], "<b>Text</b>");
        var backup = Path.Combine(_root.FullName, "backup");
        var recovery = Path.Combine(_root.FullName, "recovery");
        CheckPrivate(Path.Combine(_root.FullName, "live"));
        CheckPrivate(Path.Combine(_root.FullName, "config"));
        File.WriteAllText(Path.Combine(_root.FullName, "live", ".env"), "excluded");
        Directory.CreateDirectory(Path.Combine(_root.FullName, "live", "EditorWebView"));
        Directory.CreateDirectory(Path.Combine(_root.FullName, "live", "OpenedAttachments"));

        using (var held = new SqliteConnection($"Data Source={db.DatabasePath};Pooling=False"))
        {
            held.Open();
            using var command = held.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
            await db.Drafts.SaveContentAsync(draft);
            await db.Drafts.SetSendAttemptAsync(draft.Id, "uncertain@example.invalid");
            Assert.True(new FileInfo(db.DatabasePath + "-wal").Length > 0);
            Assert.Equal(new ProfileSnapshot(1, 1, 1, true), ProfileSnapshot.Create(db.DatabasePath, settings.SettingsPath, backup));
        }

        await db.Drafts.DeleteAsync(draft.Id);
        Assert.Equal(["badlook.sqlite", "settings.json"], Directory.GetFileSystemEntries(backup).Select(Path.GetFileName).Order());
        ProfileSnapshot.Create(Path.Combine(backup, "badlook.sqlite"), Path.Combine(backup, "settings.json"), recovery);
        CheckPrivate(backup);
        CheckPrivate(recovery);
        var restored = await OpenAsync("recovery");
        var saved = Assert.Single(await restored.Drafts.ListOpenAsync());
        Assert.Equal(draft.BodyHtml, saved.BodyHtml);
        Assert.Equal("uncertain@example.invalid", saved.SendMessageId);
        Assert.True(saved.NeedsUpload);
        Assert.Equal(attachment.Content, Assert.Single(await restored.Drafts.ListAttachmentsAsync(saved.Id)).Content);
        Assert.True(Assert.Single(await restored.PendingFlagChanges.ListByAccountAsync(account.Id)).Value);
        Assert.Equal(MailFolderRole.Archive, Assert.Single(await restored.PendingMoves.ListByAccountAsync(account.Id)).TargetRole);
        Assert.Equal(preferences, await new JsonAppSettingsStore(Path.Combine(recovery, "settings.json")).LoadAsync());
    }

    private static void CheckPrivate(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            var acl = new DirectoryInfo(directory).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            foreach (var file in new DirectoryInfo(directory).GetFiles())
            {
                var rules = file.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
                Assert.Equal(user.User, Assert.Single(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>()).IdentityReference);
            }
        }
        else
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            foreach (var file in Directory.GetFiles(directory))
                Assert.Equal(owner, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public async Task CopyNeverOverwritesOrPublishesAnInvalidDatabase()
    {
        var source = await OpenAsync("source");
        var destination = Path.Combine(_root.FullName, "snapshot");
        var missing = Path.Combine(_root.FullName, "missing");
        Assert.False(ProfileSnapshot.Create(source.DatabasePath, missing, destination).HasSettings);
        Assert.Throws<IOException>(() => ProfileSnapshot.Create(source.DatabasePath, missing, destination));
        var bad = Path.Combine(_root.FullName, "empty.sqlite");
        File.WriteAllBytes(bad, []);
        Assert.Throws<InvalidDataException>(() => ProfileSnapshot.Create(bad, missing, missing));
        Assert.False(Directory.Exists(missing));
        Assert.Empty(_root.GetDirectories(".badlook-*"));
        Assert.True(File.Exists(Path.Combine(destination, "badlook.sqlite")));
    }

    public void Dispose()
    {
        foreach (var connection in _pools)
        {
            SqliteConnection.ClearPool(connection);
            connection.Dispose();
        }
        _root.Delete(recursive: true);
    }
}
