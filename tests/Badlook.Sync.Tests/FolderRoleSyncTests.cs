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

    [Fact]
    public async Task AFolderGoneFromTheServer_GivesUpItsRoleAndQueuedMoves_UntilItComesBack()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("Old", "Old", MailFolderRole.Unknown));
        _server.Inbox.Add(1);
        await SyncAsync();
        var old = (await _database.Folders.GetByFullNameAsync(_account.Id, "Old"))!;
        await new FolderRoleService(_database.Folders).ChooseAsync(_account.Id, MailFolderRole.Archive, old.Id);
        var inbox = (await RoleFolderAsync(MailFolderRole.Inbox))!;
        var message = (await _database.Messages.GetByImapUidAsync(_account.Id, inbox.Id, 1))!;
        var moves = new MailMoveService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingMoves, _server, new FakeCredentialStore());
        await moves.ArchiveAsync(message.Id);

        // On the server Old is gone and an Archive folder appeared; the move to Old fails there
        _server.ExtraFolders.Clear();
        _server.ExtraFolders.Add(new RemoteMailFolder("Archive", "Archive", MailFolderRole.Archive));
        _server.FailMoves = true;
        await SyncAsync();
        _server.FailMoves = false;
        await SyncAsync();

        // The move is called off and the message shows in the inbox again; Archive is the server's now
        Assert.Null(await _database.PendingMoves.GetAsync(message.Id));
        Assert.Contains(await _database.Messages.ListByFolderAsync(_account.Id, inbox.Id), stored => stored.Id == message.Id);
        Assert.True((await _database.Folders.GetByIdAsync(old.Id))!.IsMissing);
        Assert.Equal("Archive", (await RoleFolderAsync(MailFolderRole.Archive))!.FullName);
        await moves.ArchiveAsync(message.Id);
        Assert.True(await moves.TryPushAsync(message.Id));
        Assert.Equal("Archive", Assert.Single(_server.Moved).Target);

        // Old comes back: the user's choice holds again
        _server.ExtraFolders.Add(new RemoteMailFolder("Old", "Old", MailFolderRole.Unknown));
        await SyncAsync();
        Assert.Equal("Old", (await RoleFolderAsync(MailFolderRole.Archive))!.FullName);
    }

    [Fact]
    public async Task AFolderListWithoutTheInbox_MarksNothingMissing()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("Old", "Old", MailFolderRole.Unknown));
        await SyncAsync();

        _server.ListWithoutInbox = true;
        _server.ExtraFolders.Clear();
        await SyncAsync();

        Assert.False((await _database.Folders.GetByFullNameAsync(_account.Id, "Old"))!.IsMissing);
        Assert.NotNull(await RoleFolderAsync(MailFolderRole.Inbox));
    }

    [Fact]
    public async Task FolderChanges_AreSavedAllOrNothing()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("A", "A", MailFolderRole.Unknown));
        _server.ExtraFolders.Add(new RemoteMailFolder("B", "B", MailFolderRole.Unknown));
        await SyncAsync();
        var a = (await _database.Folders.GetByFullNameAsync(_account.Id, "A"))!;
        await new FolderRoleService(_database.Folders).ChooseAsync(_account.Id, MailFolderRole.Trash, a.Id);
        var before = await _database.Folders.ListByAccountAsync(_account.Id);
        var storedA = before.Single(folder => folder.Id == a.Id);
        var storedB = before.Single(folder => folder.FullName == "B");

        // B changes in the store after the change below was worked out from it
        await _database.Folders.UpsertAsync(storedB with { Role = MailFolderRole.Spam, RoleSource = MailFolderRoleSource.User });
        var moveTrashToB = new[]
        {
            storedA with { Role = MailFolderRole.Unknown, RoleSource = MailFolderRoleSource.Server },
            storedB with { Role = MailFolderRole.Trash, RoleSource = MailFolderRoleSource.User },
        };
        Assert.False(await _database.Folders.SaveChangesAsync(before, moveTrashToB));

        // A kept Trash: the half that could be written wasn't
        Assert.Equal("A", (await RoleFolderAsync(MailFolderRole.Trash))!.FullName);
        Assert.Equal("B", (await RoleFolderAsync(MailFolderRole.Spam))!.FullName);
    }

    private Task<MailFolder?> RoleFolderAsync(MailFolderRole role) => _database.Folders.GetByRoleAsync(_account.Id, role);

    private Task<MailSyncResult> SyncAsync()
    {
        var credentials = new FakeCredentialStore();
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, credentials);
        var moves = new MailMoveService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingMoves, _server, credentials);
        return new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, credentials, flags, moveService: moves).SyncAllAccountsAsync();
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
