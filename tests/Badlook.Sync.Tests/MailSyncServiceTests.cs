using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

[Collection("Sync console")]
public sealed class MailSyncServiceTests
{
    private readonly FakeMailServer _server = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;

    [Fact]
    public async Task InterruptedDownload_RestartFetchesOnlyMissingMessagesAndFlushesQueuedFlag()
    {
        await InitializeAsync();
        for (uint uid = 1; uid <= 25; uid++)
            _server.Inbox.Add(uid);
        using var stop = new CancellationTokenSource();
        var requested = 0;
        _server.BeforeInboxMessage = () =>
        {
            if (++requested == 14) stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateSyncService(_server).SyncAllAccountsAsync(stop.Token));
        var saved = await ListInboxAsync();
        Assert.Equal(13, saved.Count);
        var read = saved.Values.First();
        await CreateFlagService(_server).SetReadStateAsync(read.Id, true);

        _server.BeforeInboxMessage = null;
        _server.FetchedUidBatches.Clear();
        _database = new LocalMailDatabase(_database.DatabasePath);
        await _database.InitializeAsync();
        Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
        Assert.True((await SyncAsync()).Succeeded);
        var resumed = await ListInboxAsync();
        Assert.Equal(25, resumed.Count);
        Assert.Equal(resumed.Keys.Except(saved.Keys).Order(), _server.FetchedUidBatches.SelectMany(batch => batch).Order());
        Assert.True(resumed[read.ImapUid].IsRead);
        Assert.True(_server.Inbox.Messages[read.ImapUid].IsRead);
        Assert.Empty(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
    }

    [Fact]
    public async Task FirstSync_DownloadsAllMessagesWithFlagsAndSavesCheckpoint()
    {
        await InitializeAsync();
        _server.Inbox.Add(1, isRead: true);
        _server.Inbox.Add(2, isFlagged: true);

        await SyncAsync();

        var messages = await ListInboxAsync();
        Assert.Equal(new uint[] { 1, 2 }, messages.Keys.Order());
        Assert.True(messages[1].IsRead);
        Assert.True(messages[2].IsFlagged);

        var state = await _database.Folders.GetSyncStateAsync(await InboxIdAsync());
        Assert.Equal(new MailFolderSyncState(_server.Inbox.UidValidity, _server.Inbox.HighestModSeq), state);
    }

    [Fact]
    public async Task SecondSync_OnlyDownloadsNewMessagesAndSendsCheckpoint()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var checkpoint = await _database.Folders.GetSyncStateAsync(await InboxIdAsync());

        _server.Inbox.Add(2);
        await SyncAsync();

        Assert.Equal(new uint[] { 2 }, _server.FetchedUidBatches[^1]);
        Assert.Equal(checkpoint, _server.RequestedCheckpoints[^1]);
        Assert.Equal(2, (await ListInboxAsync()).Count);
    }

    [Fact]
    public async Task LaterSyncMakesOlderMessagesSearchableBeyondFirstPage()
    {
        await InitializeAsync();
        for (uint uid = 1; uid <= 201; uid++)
            _server.Inbox.Add(uid);

        Assert.Equal(1, (await SyncAsync()).RemainingMessages);
        var search = MailSearch.Parse("in:inbox");
        Assert.Equal(200, (await _database.Messages.SearchAsync(search, 202)).Count);
        await SyncAsync();
        var results = await _database.Messages.SearchAsync(search, 202);
        Assert.Equal(201, results.Count);
        Assert.Contains(results, message => message.ImapUid == 1);
    }

    [Fact]
    public async Task ExplicitHistoryRequestDownloadsAllRemainingMailInSmallBatches()
    {
        await InitializeAsync();
        for (uint uid = 1; uid <= 401; uid++)
            _server.Inbox.Add(uid);

        await using var worker = new BackgroundSyncWorker(CreateSyncService(_server), interval: null);
        Assert.Equal(201, (await worker.SyncNowAsync())!.RemainingMessages);
        Assert.Equal(0, (await worker.SyncNowAsync(includeHistory: true))!.RemainingMessages);
        Assert.Equal(401, (await ListInboxAsync()).Count);
        Assert.All(_server.FetchedUidBatches, batch => Assert.InRange(batch.Count, 1, 10));
    }

    [Fact]
    public async Task NewMessages_AreDownloadedNewestFirst()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(5);
        _server.Inbox.Add(3);

        await SyncAsync();

        Assert.Equal(new uint[] { 5, 3, 1 }, _server.FetchedUidBatches[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlagChangesOnServer_AreAppliedLocally(bool supportsCondStore)
    {
        await InitializeAsync();
        _server.SupportsCondStore = supportsCondStore;
        _server.Inbox.Add(1);
        _server.Inbox.Add(2, isRead: true);
        await SyncAsync();

        _server.Inbox.SetFlags(1, isRead: true, isFlagged: true);
        _server.Inbox.SetFlags(2, isRead: false, isFlagged: false);
        await SyncAsync();

        var messages = await ListInboxAsync();
        Assert.True(messages[1].IsRead);
        Assert.True(messages[1].IsFlagged);
        Assert.False(messages[2].IsRead);
        Assert.Single(_server.FetchedUidBatches);
    }

    [Fact]
    public async Task MessagesDeletedOnServer_AreRemovedLocally()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        await SyncAsync();

        _server.Inbox.Delete(1);
        await SyncAsync();

        Assert.Equal(new uint[] { 2 }, (await ListInboxAsync()).Keys);
    }

    [Fact]
    public async Task UidValidityChange_ReplacesLocalFolderContents()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        await SyncAsync();

        // Same UID 1, but under the new UIDVALIDITY it's a different message
        _server.Inbox.ResetUidValidity(2000, 1, 7);
        await SyncAsync();

        var messages = await ListInboxAsync();
        Assert.Equal(new uint[] { 1, 7 }, messages.Keys.Order());
        Assert.Equal("<2000-1@example.com>", messages[1].MessageId);
        Assert.Equal(2000u, (await _database.Folders.GetSyncStateAsync(await InboxIdAsync()))!.UidValidity);
    }

    [Fact]
    public async Task FailingAccount_DoesNotStopOtherAccounts()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);

        var broken = _account with
        {
            Id = Guid.NewGuid(),
            DisplayName = "Broken",
            EmailAddress = new EmailAddress("broken@example.com"),
        };
        await _database.Accounts.UpsertAsync(broken);

        var connector = new RoutingConnector(_server, failingAccountId: broken.Id);
        var service = CreateSyncService(connector);

        var result = await service.SyncAllAccountsAsync();

        var failure = Assert.Single(result.Failures);
        Assert.Equal(broken.Id, failure.Account.Id);
        Assert.Contains("Authentication failed", failure.Error);
        Assert.False(result.Succeeded);
        Assert.Single(await ListInboxAsync());
    }

    [Fact]
    public async Task ServerDetailsStayOutOfSyncStatusQueueAndConsole()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var message = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);
        await flags.SetReadStateAsync(message.Id, true);

        const string marker = @"r14@example.invalid https://example.invalid/r14 C:\r14\profile";
        var error = await Assert.ThrowsAsync<MailServerException>(() =>
            MailServerErrors.RunAsync(() => throw new IOException(marker)));
        _server.ConnectError = error;
        var log = await SyncConsoleCollection.CaptureAsync(async () =>
        {
            Assert.False(await flags.TryPushAsync(message.Id, MessageFlagKind.Seen));
            var failure = Assert.Single((await SyncAsync()).Failures);
            Assert.DoesNotContain("r14", failure.Error);
            Assert.Contains("Could not connect", failure.Error);
        });

        var queued = Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
        Assert.Equal("ConnectionFailed", queued.LastError);
        Assert.Contains(nameof(MailServerException), log);
        Assert.DoesNotContain("r14", log);
        Assert.DoesNotContain(message.Id.ToString(), log);
        Assert.DoesNotContain(_account.EmailAddress.Address, log);
    }

    [Fact]
    public async Task FolderError_DoesNotEchoServerOrAccountText()
    {
        await InitializeAsync();
        await _database.Accounts.UpsertAsync(_account with { DisplayName = "r14@example.invalid" });
        const string name = "r14-private";
        _server.ExtraFolders.Add(new RemoteMailFolder(name, name, MailFolderRole.Unknown));
        _server.FailedFolder = name;
        Assert.DoesNotContain("r14", Assert.Single((await SyncAsync()).FolderFailures));
    }

    [Fact]
    public async Task MarkRead_WhenServerReachable_PushesAndClearsQueue()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var message = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);

        await flags.SetReadStateAsync(message.Id, true);
        var pushed = await flags.TryPushAsync(message.Id, MessageFlagKind.Seen);

        Assert.True(pushed);
        Assert.True(_server.Inbox.Messages[1].IsRead);
        Assert.Empty(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
    }

    [Fact]
    public async Task MarkReadWhileOffline_IsPushedByNextSync()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var message = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);

        _server.Offline = true;
        await flags.SetReadStateAsync(message.Id, true);
        Assert.False(await flags.TryPushAsync(message.Id, MessageFlagKind.Seen));

        var queued = Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
        Assert.Equal(1, queued.Attempts);
        Assert.True((await ListInboxAsync())[1].IsRead);

        _server.Offline = false;
        var result = await SyncAsync();

        Assert.True(_server.Inbox.Messages[1].IsRead);
        Assert.Empty(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id));
        Assert.Equal(0, result.QueuedFlagChanges);
        Assert.True((await ListInboxAsync())[1].IsRead);
    }

    [Fact]
    public async Task Sync_DoesNotOverwriteQueuedLocalChange()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var message = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);

        // The server rejects the push, and meanwhile something else changes the flags there
        _server.FailSetFlags = true;
        await flags.SetReadStateAsync(message.Id, true);
        _server.Inbox.SetFlags(1, isRead: false, isFlagged: true);

        var result = await SyncAsync();

        Assert.Equal(1, result.QueuedFlagChanges);
        Assert.True((await ListInboxAsync())[1].IsRead);

        _server.FailSetFlags = false;
        result = await SyncAsync();

        Assert.Equal(0, result.QueuedFlagChanges);
        Assert.True(_server.Inbox.Messages[1].IsRead);
        Assert.True((await ListInboxAsync())[1].IsRead);
    }

    [Fact]
    public async Task ChangeRejectedTwentyTimes_RemainsQueuedAndCanRecover()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var message = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);

        await flags.SetReadStateAsync(message.Id, true);
        var queued = (await _database.PendingFlagChanges.GetAsync(message.Id, MessageFlagKind.Seen))!;
        for (var i = 0; i < 19; i++)
        {
            await _database.PendingFlagChanges.RecordFailureAsync(queued, "rejected");
        }

        _server.FailSetFlags = true;
        var result = await SyncAsync();
        Assert.Equal(20, Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(_account.Id)).Attempts);
        Assert.Equal(1, result.QueuedFlagChanges);
        Assert.True((await ListInboxAsync())[1].IsRead);
        _server.FailSetFlags = false;
        Assert.Equal(1, (await SyncAsync()).PausedChanges);
        Assert.False(_server.Inbox.Messages[1].IsRead);
        var retried = await CreateSyncService(_server).SyncAllAccountsAsync(retryPaused: true);
        Assert.Equal(0, retried.QueuedFlagChanges);
        Assert.Equal(0, retried.PausedChanges);
        Assert.True(_server.Inbox.Messages[1].IsRead);
    }

    [Fact]
    public async Task ReusedUid_NeverReceivesOldFlagsAndConflictSurvivesReopening()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        await SyncAsync();
        var original = (await ListInboxAsync())[1];
        var flags = CreateFlagService(_server);
        await flags.SetReadStateAsync(original.Id, true);
        _server.Inbox.ResetUidValidity(2000, 1);
        Assert.False(await flags.TryPushAsync(original.Id, MessageFlagKind.Seen));
        var result = await SyncAsync();
        Assert.False(result.Succeeded);
        Assert.Equal(0, _server.SetFlagCalls);
        Assert.False(_server.Inbox.Messages[1].IsRead);
        Assert.NotEqual(original.Id, (await ListInboxAsync())[1].Id);
        var reopened = new LocalMailDatabase(_database.DatabasePath);
        var conflict = Assert.Single(await reopened.Messages.ListConflictsAsync(_account.Id));
        Assert.Equal(MessageFlagKind.Seen, conflict.Flag);
        Assert.True(conflict.Value);
        await reopened.Messages.DismissConflictAsync(conflict.Id);
        Assert.Empty((await SyncAsync()).Conflicts);
    }

    [Fact]
    public async Task FolderError_ReportsPartialSyncAndStillChecksOtherFolders()
    {
        await InitializeAsync();
        _server.ExtraFolders.Add(new RemoteMailFolder("Archive", "Archive", MailFolderRole.Archive));
        _server.Inbox.Add(1);
        _server.FailedFolder = "Archive";
        var result = await SyncAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("Archive", Assert.Single(result.FolderFailures));
        var archive = (await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Archive))!;
        Assert.Null(archive.LastSuccessfulSync);
        Assert.NotNull((await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Inbox))!.LastSuccessfulSync);
        Assert.Single(await ListInboxAsync());
        _server.FailedFolder = null;
        Assert.True((await SyncAsync()).Succeeded);
        var last = (await _database.Folders.GetByIdAsync(archive.Id))!.LastSuccessfulSync;
        Assert.NotNull(last);
        _server.FailedFolder = "Archive";
        await SyncAsync();
        Assert.Equal(last, (await _database.Folders.GetByIdAsync(archive.Id))!.LastSuccessfulSync);
    }

    [Fact]
    public async Task SyncResult_ReportsNewInboxMessagesAndChanges()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);

        var first = await SyncAsync();
        var second = await SyncAsync();

        Assert.Equal(2, first.NewInboxMessages);
        Assert.True(first.HasChanges);
        Assert.Equal(0, second.NewInboxMessages);
        Assert.False(second.HasChanges);

        _server.Inbox.SetFlags(1, isRead: true, isFlagged: false);
        var third = await SyncAsync();

        Assert.Equal(0, third.NewInboxMessages);
        Assert.True(third.HasChanges);
    }

    private sealed class RoutingConnector(IMailServerConnector inner, Guid failingAccountId) : IMailServerConnector
    {
        public Task<IMailServerConnection> ConnectAsync(
            MailAccount account,
            AccountCredentials credentials,
            CancellationToken cancellationToken = default)
        {
            if (account.Id == failingAccountId)
                throw new MailServerException(MailServerErrorKind.AuthenticationFailed, new IOException("broken@example.com"));

            return inner.ConnectAsync(account, credentials, cancellationToken);
        }
    }

    [Fact]
    public async Task NewMessages_KeepTheirMailingListHeaders()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        _server.InboxListHeaders[1] = ("<https://example.com/u/1>", "List-Unsubscribe=One-Click");

        await SyncAsync();

        var messages = await ListInboxAsync();
        Assert.False(messages[1].MailingList!.IsOneClick);
        Assert.NotNull(messages[1].MailingList!.WebUrl);
        Assert.NotNull(messages[1].ListUnsubscribePost);
        Assert.Equal(string.Empty, messages[2].ListUnsubscribe);
        Assert.Empty(_server.ListHeaderFetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessagesCachedWithoutListHeaders_RetryOnlyUnansweredUids(bool partial)
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        await SyncAsync();

        // As if cached before the headers were stored
        var inboxId = await InboxIdAsync();
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE messages SET list_unsubscribe = NULL, list_unsubscribe_post = NULL;";
            await command.ExecuteNonQueryAsync();
        }

        _server.InboxListHeaders[2] = ("<mailto:leave@example.com>", string.Empty);
        var batchesBefore = _server.FetchedUidBatches.Count;
        if (partial) _server.OmitListHeadersFor = 2;
        await SyncAsync();
        if (partial)
        {
            Assert.Equal([2u], await _database.Messages.GetUidsWithoutListHeadersAsync(inboxId));
            _server.OmitListHeadersFor = null;
            await SyncAsync();
            Assert.Equal([2u], _server.ListHeaderFetches[1]);
        }
        await SyncAsync();

        var messages = await ListInboxAsync();
        Assert.Equal(string.Empty, messages[1].ListUnsubscribe);
        Assert.NotNull(messages[2].MailingList!.Mailto);
        Assert.Equal(partial ? 2 : 1, _server.ListHeaderFetches.Count);
        Assert.Equal(new uint[] { 2, 1 }, _server.ListHeaderFetches[0]);
        Assert.Equal(batchesBefore, _server.FetchedUidBatches.Count);
        Assert.Empty(await _database.Messages.GetUidsWithoutListHeadersAsync(inboxId));
    }

    [Fact]
    public async Task DeferredBody_SyncContinuesAndManualLoadPreservesLocalFlags()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.Inbox.Add(2);
        _server.Deferred.Add(2);
        var file = new AttachmentData(Guid.NewGuid(), "report.txt", "text/plain", [1, 2]);
        _server.InboxAttachments[2] = [file];
        await SyncAsync();
        await SyncAsync();

        Assert.Single(_server.FetchedUidBatches);
        var inbox = await ListInboxAsync();
        Assert.Equal("Body 1", inbox[1].BodyText);
        var deferred = inbox[2];
        Assert.Equal(MessageDownload.Deferred, deferred.Download);
        // A duplicate attachment key fails the second insert. Both the body and first insert must roll back.
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            _database.Messages.CompleteDownloadAsync(deferred with { BodyText = "partial" }, [file, file]));
        Assert.Empty(await _database.Attachments.ListByMessageAsync(deferred.Id));
        Assert.Null((await ListInboxAsync())[2].BodyText);
        await _database.Messages.UpsertAsync(deferred with { IsFlagged = true });
        var service = new MailAttachmentService(_database.Accounts, _database.Folders, _database.Messages,
            _database.Attachments, _server, new FakeCredentialStore());
        var loaded = await service.DownloadDeferredAsync(deferred.Id);
        Assert.NotNull(loaded);
        Assert.True(loaded.IsFlagged);
        Assert.Equal(file.Content, await _database.Attachments.GetContentAsync(file.Id));
        Assert.Equal("Body 2", loaded.BodyText);
        Assert.Equal(MessageDownload.Complete, loaded.Download);
        Assert.False(await _database.Messages.CompleteDownloadAsync(loaded, []));
        Assert.Null(await service.DownloadDeferredAsync(loaded.Id));
    }

    private async Task InitializeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();

        _account = new MailAccount(
            Guid.NewGuid(),
            "Test",
            new EmailAddress("me@example.com", "Me"),
            "imap.example.com",
            993,
            true,
            "smtp.example.com",
            465,
            true);
        await _database.Accounts.UpsertAsync(_account);
    }

    private Task<MailSyncResult> SyncAsync()
    {
        return CreateSyncService(_server).SyncAllAccountsAsync();
    }

    private MailFlagService CreateFlagService(IMailServerConnector connector)
    {
        return new MailFlagService(
            _database.Accounts,
            _database.Folders,
            _database.Messages,
            _database.PendingFlagChanges,
            connector,
            new FakeCredentialStore());
    }

    private MailSyncService CreateSyncService(IMailServerConnector connector)
    {
        return new MailSyncService(
            _database.Accounts,
            _database.Folders,
            _database.Messages,
            connector,
            new FakeCredentialStore(),
            CreateFlagService(connector));
    }

    private async Task<Guid> InboxIdAsync()
    {
        return (await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Inbox))!.Id;
    }

    private async Task<Dictionary<uint, MailMessage>> ListInboxAsync()
    {
        var messages = await _database.Messages.ListByFolderAsync(_account.Id, await InboxIdAsync(), limit: 1000);
        return messages.ToDictionary(message => message.ImapUid);
    }
}
