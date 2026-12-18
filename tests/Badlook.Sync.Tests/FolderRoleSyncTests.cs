using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class FolderRoleSyncTests
{
    private readonly FakeMailServer _server = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;

    [Fact]
    public async Task Sync_GuessesRolesWhenTheServerAnnouncesNone()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("Sent Items", "Sent Items", MailFolderRole.Unknown));
        _server.ExtraFolders.Add(new RemoteMailFolder("Deleted Items", "Deleted Items", MailFolderRole.Unknown));

        await SyncAsync();

        Assert.Equal("Sent Items", (await RoleFolderAsync(MailFolderRole.Sent))!.Name);
        var trash = (await RoleFolderAsync(MailFolderRole.Trash))!;
        Assert.Equal(("Deleted Items", MailFolderRoleSource.Name), (trash.Name, trash.RoleSource));
    }

    [Fact]
    public async Task Sync_KeepsUserChoicesAndPicksUpNewServerRoles()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("Trash", "Trash", MailFolderRole.Unknown));
        _server.ExtraFolders.Add(new RemoteMailFolder("Old", "Old", MailFolderRole.Unknown));
        _server.ExtraFolders.Add(new RemoteMailFolder("Outbox", "Outbox", MailFolderRole.Unknown));
        await SyncAsync();

        var old = (await _database.Folders.GetByFullNameAsync(_account.Id, "Old"))!;
        await new FolderRoleService(_database.Folders).ChooseAsync(_account.Id, MailFolderRole.Trash, old.Id);

        // The server starts announcing roles (e.g. after an upgrade)
        _server.ExtraFolders.Clear();
        _server.ExtraFolders.Add(new RemoteMailFolder("Trash", "Trash", MailFolderRole.Trash));
        _server.ExtraFolders.Add(new RemoteMailFolder("Old", "Old", MailFolderRole.Unknown));
        _server.ExtraFolders.Add(new RemoteMailFolder("Outbox", "Outbox", MailFolderRole.Sent));
        await SyncAsync();

        Assert.Equal("Old", (await RoleFolderAsync(MailFolderRole.Trash))!.Name);
        var sent = (await RoleFolderAsync(MailFolderRole.Sent))!;
        Assert.Equal(("Outbox", MailFolderRoleSource.Server), (sent.Name, sent.RoleSource));
    }

    private Task<MailFolder?> RoleFolderAsync(MailFolderRole role) => _database.Folders.GetByRoleAsync(_account.Id, role);

    private Task<MailSyncResult> SyncAsync()
    {
        var credentials = new FakeCredentialStore();
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, credentials);
        return new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, credentials, flags).SyncAllAccountsAsync();
    }

    private async Task InitializeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();
        _account = new MailAccount(Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap", 993, true, "smtp", 465, true);
        await _database.Accounts.UpsertAsync(_account);
    }
}
