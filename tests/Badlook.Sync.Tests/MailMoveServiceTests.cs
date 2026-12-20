using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class MailMoveServiceTests
{
    private readonly FakeMailServer _server = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;

    [Fact]
    public async Task PausedMoveCanBeRedirectedOrCancelledWithoutApplyingStaleActions()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        await service.ArchiveAsync(message.Id);
        for (var i = 0; i < PendingPushResult.AttemptLimit; i++)
            await _database.PendingMoves.RecordFailureAsync((await _database.PendingMoves.GetAsync(message.Id))!, "offline");

        _database = new LocalMailDatabase(_database.DatabasePath);
        service = CreateService();
        var paused = Assert.Single(await service.ListPendingAsync(_account.Id));
        Assert.Equal(PendingPushResult.AttemptLimit, paused.Attempts);
        Assert.Equal(message.Subject, paused.Subject);
        Assert.False(await service.ReviseAsync(paused, await _database.Folders.GetByIdAsync(message.FolderId)));
        var trash = await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Trash);
        Assert.True(await service.ReviseAsync(paused, trash));
        Assert.False(await service.ReviseAsync(paused, null));
        Assert.False(await service.RetryAsync(paused));
        await _database.PendingMoves.RecordFailureAsync(paused, "late failure");
        var revised = Assert.Single(await service.ListPendingAsync(_account.Id));
        Assert.Equal(trash!.Id, revised.TargetFolderId);
        Assert.Equal(0, revised.Attempts);
        Assert.Null(revised.LastError);
        Assert.True(await service.ReviseAsync(revised, null));
        Assert.Contains(await ListAsync(MailFolderRole.Inbox), item => item.Id == message.Id);
        Assert.Empty(_server.Moved);
    }

    [Fact]
    public async Task Archive_HidesTheMessageAtOnceAndMovesItOnTheServer()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();

        await service.ArchiveAsync(message.Id);

        Assert.DoesNotContain(await ListAsync(MailFolderRole.Inbox), stored => stored.Id == message.Id);
        Assert.Equal(1, await _database.Messages.GetUnreadCountByFolderAsync(message.FolderId));

        Assert.True(await service.TryPushAsync(message.Id));

        Assert.Equal(("INBOX.Archive", 1u, 500u), Assert.Single(_server.Moved));
        var archived = Assert.Single(await ListAsync(MailFolderRole.Archive));
        Assert.Equal((message.Id, 500u, message.Subject), (archived.Id, archived.ImapUid, archived.Subject));
        Assert.Null(await _database.PendingMoves.GetAsync(message.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archive_WithoutArchiveFolder_CreatesOne(bool serverMarksRole)
    {
        await InitializeAsync(withArchive: false);
        _server.SupportsCreateSpecialUse = serverMarksRole;
        var message = await InboxMessageAsync(1);
        var service = CreateService();

        await service.ArchiveAsync(message.Id);
        await service.TryPushAsync(message.Id);

        Assert.Equal("INBOX.Archive", Assert.Single(_server.CreatedFolders));
        var archive = await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Archive);
        Assert.Equal("INBOX.Archive", archive!.FullName);
        Assert.Equal(serverMarksRole ? MailFolderRoleSource.Server : MailFolderRoleSource.Name, archive.RoleSource);
        Assert.Single(await ListAsync(MailFolderRole.Archive));
    }

    [Fact]
    public async Task OfflineArchive_IsPushedByTheNextSyncWithoutComingBack()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        _server.Offline = true;

        await service.ArchiveAsync(message.Id);
        Assert.False(await service.TryPushAsync(message.Id));

        _server.Offline = false;
        var result = await SyncAsync();

        Assert.Equal(0, result.QueuedFlagChanges);
        Assert.Single(_server.Moved);
        Assert.Equal([2u], (await ListAsync(MailFolderRole.Inbox)).Select(stored => stored.ImapUid));
        Assert.Single(await ListAsync(MailFolderRole.Archive));
    }

    [Fact]
    public async Task FailingMove_StaysQueuedAndTheMessageHidden()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        await CreateService().ArchiveAsync(message.Id);
        _server.FailMoves = true;

        var result = await SyncAsync();

        Assert.Equal(1, result.QueuedFlagChanges);
        Assert.Equal([2u], (await ListAsync(MailFolderRole.Inbox)).Select(stored => stored.ImapUid));
        Assert.Equal(1, (await _database.PendingMoves.GetAsync(message.Id))!.Attempts);
        Assert.NotNull(await _database.Messages.GetByIdAsync(message.Id));
    }

    [Fact]
    public async Task TwoPushesOfOneMove_MoveItOnceAndKeepTheMessage()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        await service.ArchiveAsync(message.Id);

        // The sync picks the move up while the app's own push of it is on its way
        Task<bool>? second = null;
        _server.BeforeMove = async () =>
        {
            if (second != null)
                return;
            second = Task.Run(() => service.TryPushAsync(message.Id));
            await Task.Delay(100);
        };
        Assert.True(await service.TryPushAsync(message.Id));
        Assert.True(await second!);

        Assert.Single(_server.Moved);
        Assert.Equal(message.Id, Assert.Single(await ListAsync(MailFolderRole.Archive)).Id);
    }

    [Fact]
    public async Task LateReadPush_CantUndoANewerUnread()
    {
        await InitializeAsync(withArchive: false);
        var message = await InboxMessageAsync(1);
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, new FakeCredentialStore());
        await flags.SetReadStateAsync(message.Id, true);

        // Marked unread again, and pushed, while the push of "read" is on its way
        Task<bool>? newer = null;
        _server.BeforeSetRead = async _ =>
        {
            if (newer != null)
                return;
            await flags.SetReadStateAsync(message.Id, false);
            newer = Task.Run(() => flags.TryPushAsync(message.Id, MessageFlagKind.Seen));
            await Task.Delay(100);
        };
        Assert.True(await flags.TryPushAsync(message.Id, MessageFlagKind.Seen));
        Assert.True(await newer!);

        Assert.Equal([true, false], _server.StoredReadStates);
        Assert.False(_server.Inbox.Messages[1].IsRead);
        Assert.Null(await _database.PendingFlagChanges.GetAsync(message.Id, MessageFlagKind.Seen));
        Assert.False((await _database.Messages.GetByIdAsync(message.Id))!.IsRead);
    }

    [Fact]
    public async Task Delete_MovesToTrash_AndFromTrashDeletesForGood()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();

        await service.MoveToTrashAsync(MessageLocation.From(message));
        await service.TryPushAsync(message.Id);
        Assert.Equal("INBOX.Trash", Assert.Single(_server.Moved).Target);

        // Deleting it again from Trash removes it for good
        _server.Inbox.Add(500); // the fake keeps every folder's messages in one place
        await service.DeletePermanentlyAsync(MessageLocation.From((await _database.Messages.GetByIdAsync(message.Id))!));
        await service.TryPushAsync(message.Id);

        Assert.Equal([500u], _server.DeletedForGood);
        Assert.Null(await _database.Messages.GetByIdAsync(message.Id));
    }

    [Fact]
    public async Task StaleViewCannotEscalateTrashToPermanentDeletion()
    {
        await InitializeAsync(withArchive: true);
        var original = MessageLocation.From(await InboxMessageAsync(1));
        var service = CreateService();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeletePermanentlyAsync(original));
        await service.MoveToTrashAsync(original);
        Assert.True(await service.TryPushAsync(original.Id));
        var current = MessageLocation.From((await _database.Messages.GetByIdAsync(original.Id))!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveToTrashAsync(original));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveToTrashAsync(current));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeletePermanentlyAsync(current with { UidValidity = 42 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeletePermanentlyAsync(current with { ImapUid = 42 }));
        Assert.Null(await _database.PendingMoves.GetAsync(original.Id));
        Assert.Empty(_server.DeletedForGood);
    }

    [Fact]
    public async Task Delete_WithoutTrash_SaysSo()
    {
        await InitializeAsync(withArchive: false, withTrash: false);
        var message = await InboxMessageAsync(1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().MoveToTrashAsync(MessageLocation.From(message)));
        Assert.Contains("no Trash folder", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingFlagSurvivesMoveCompletionWhenTargetIsKnown(bool alreadyCached)
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var target = (await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Archive))!;
        await _database.PendingFlagChanges.QueueAsync(message, MessageFlagKind.Seen, true);
        if (alreadyCached)
            await _database.Messages.AddAsync(message with { Id = Guid.NewGuid(), FolderId = target.Id, ImapUid = 500 });

        var service = CreateService();
        await service.ArchiveAsync(message.Id);
        Assert.True(await service.TryPushAsync(message.Id));
        Assert.Null(await _database.PendingMoves.GetAsync(message.Id));
        Assert.Single(await ListAsync(MailFolderRole.Archive));
        if (alreadyCached)
            Assert.Equal(MessageFlagKind.Seen, Assert.Single(await _database.Messages.ListConflictsAsync(_account.Id)).Flag);
        else
        {
            var pending = Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
            Assert.Equal(target.Id, pending.FolderId);
            Assert.Equal(500u, pending.ImapUid);
        }
    }

    [Theory]
    [InlineData(false, 1u)]
    [InlineData(true, 0u)]
    public async Task IncompleteMoveIdentityPreservesFailedReadChangeAsConflict(bool returnsUid, uint validity)
    {
        await InitializeAsync(withArchive: true);
        _server.SupportsUidPlus = returnsUid;
        _server.MoveTargetValidity = validity;
        _server.FailSetFlags = true;
        var message = await InboxMessageAsync(1);
        await _database.PendingFlagChanges.QueueAsync(message, MessageFlagKind.Seen, true);
        await CreateService().ArchiveAsync(message.Id);

        var result = await SyncAsync();

        Assert.Single(_server.Moved);
        Assert.Null(await _database.PendingMoves.GetAsync(message.Id));
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(MessageFlagKind.Seen, conflict.Flag);
        Assert.True(conflict.Value);
        Assert.Null(conflict.Move);
        Assert.False(result.Succeeded);
        Assert.Single((await SyncAsync()).Conflicts);
    }

    [Fact]
    public async Task WithoutUidPlus_TheTargetSyncPicksTheMessageUp()
    {
        await InitializeAsync(withArchive: true);
        _server.SupportsUidPlus = false;
        var message = await InboxMessageAsync(1);
        var service = CreateService();

        await service.ArchiveAsync(message.Id);
        await service.TryPushAsync(message.Id);

        Assert.Null(await _database.Messages.GetByIdAsync(message.Id));
        Assert.Single(_server.Moved);
    }

    [Fact]
    public async Task MessageAlreadyGoneFromTheServer_IsDroppedLocally()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        await service.ArchiveAsync(message.Id);
        _server.Inbox.Delete(1);

        Assert.True(await service.TryPushAsync(message.Id));

        Assert.Empty(_server.Moved);
        Assert.Null(await _database.Messages.GetByIdAsync(message.Id));
    }

    [Fact]
    public async Task ReusedUid_IsNotMovedByDirectOrQueuedPush()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        await service.ArchiveAsync(message.Id);
        _server.Inbox.ResetUidValidity(2000, 1);
        Assert.False(await service.TryPushAsync(message.Id));
        var conflict = Assert.Single((await SyncAsync()).Conflicts);
        Assert.NotNull(conflict.Move);
        Assert.Empty(_server.Moved);
        Assert.Empty(_server.DeletedForGood);
        Assert.NotEqual(message.Id, (await InboxMessageAsync(1)).Id);
    }

    [Fact]
    public async Task NoTargetedExpunge_PermanentDeleteStaysQueued()
    {
        await InitializeAsync(withArchive: true);
        var message = await InboxMessageAsync(1);
        var service = CreateService();
        await service.MoveToTrashAsync(MessageLocation.From(message));
        Assert.True(await service.TryPushAsync(message.Id));
        _server.SupportsUidPlus = false;
        await service.DeletePermanentlyAsync(MessageLocation.From((await _database.Messages.GetByIdAsync(message.Id))!));
        Assert.False(await service.TryPushAsync(message.Id));
        Assert.NotNull(await _database.PendingMoves.GetAsync(message.Id));
        Assert.Empty(_server.DeletedForGood);
    }

    private MailMoveService CreateService() =>
        new(_database.Accounts, _database.Folders, _database.Messages, _database.PendingMoves, _server, new FakeCredentialStore());

    private Task<MailSyncResult> SyncAsync()
    {
        var credentials = new FakeCredentialStore();
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, credentials);
        return new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, credentials, flags, moveService: CreateService())
            .SyncAllAccountsAsync();
    }

    private async Task<IReadOnlyList<MailMessage>> ListAsync(MailFolderRole role)
    {
        var folder = await _database.Folders.GetByRoleAsync(_account.Id, role);
        return folder == null ? [] : await _database.Messages.ListByFolderAsync(_account.Id, folder.Id);
    }

    private async Task<MailMessage> InboxMessageAsync(uint uid)
    {
        var inbox = await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Inbox);
        return (await _database.Messages.GetByImapUidAsync(_account.Id, inbox!.Id, uid))!;
    }

    private async Task InitializeAsync(bool withArchive, bool withTrash = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();
        _account = new MailAccount(Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap", 993, true, "smtp", 465, true);
        await _database.Accounts.UpsertAsync(_account);

        if (withArchive)
            _server.ExtraFolders.Add(new RemoteMailFolder("Archive", "INBOX.Archive", MailFolderRole.Archive));
        if (withTrash)
            _server.ExtraFolders.Add(new RemoteMailFolder("Trash", "INBOX.Trash", MailFolderRole.Trash));

        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        await SyncAsync();
    }
}
