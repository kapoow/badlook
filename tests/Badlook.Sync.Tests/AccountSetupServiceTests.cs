using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class AccountSetupServiceTests
{
    private readonly FakeMailServer _server = new();
    private readonly VerifyingSender _sender = new();
    private readonly FakeCredentialStore _credentials = new(everyAccountHasPassword: false);
    private LocalMailDatabase _database = null!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupSurvivesRestartAndSkipsReusedLogin(bool reuse)
    {
        await InitializeAsync();
        var service = CreateService();
        var old = Account("me@example.com");
        await service.SaveAsync(old, Password());
        _credentials.DeleteFails = true;
        await service.SaveAsync(old with { SmtpHost = "new.example.com" }, Password("new"));
        service = CreateService();
        Assert.True(await service.HasPendingCleanupAsync());
        if (reuse)
            await service.SaveAsync(old, Password("reused"));
        _credentials.DeleteFails = false;
        await service.RetryCleanupAsync();
        Assert.False(await service.HasPendingCleanupAsync());
        Assert.Equal(reuse ? "reused" : null, (await _credentials.GetAsync(old))?.Password);
        Assert.Single(_credentials.Saved);
    }

    [Fact]
    public async Task ServerChangesRequireFreshCredentials()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        foreach (var changed in new[]
        {
            account with { SmtpHost = "other.example.com" },
            account with { ImapPort = 999 },
            account with { SmtpUseSsl = !account.SmtpUseSsl }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(changed, null));

        Assert.Equal(account, await _database.Accounts.GetByIdAsync(account.Id));
        await service.SaveAsync(account with { ImapHost = account.ImapHost.ToUpperInvariant() }, null);
    }

    [Fact]
    public async Task AnotherMailbox_DropsTheOldOnesMailAndQueuesButKeepsDrafts()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        _server.ExtraFolders.Add(new RemoteMailFolder("Trash", "INBOX.Trash", MailFolderRole.Trash));
        _server.Inbox.Add(42);
        await SyncAsync();
        var old = (await _database.Accounts.GetByIdAsync(account.Id))!;
        var inbox = (await _database.Folders.GetByRoleAsync(account.Id, MailFolderRole.Inbox))!;
        var message = (await _database.Messages.GetByImapUidAsync(account.Id, inbox.Id, 42))!;
        var moves = new MailMoveService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingMoves, _server, _credentials);
        await moves.MoveToTrashAsync(MessageLocation.From(message));
        var kept = Draft(account.Id) with { Revision = 2, UploadedRevision = 2, UploadedFolderId = inbox.Id };
        var discarded = Draft(account.Id) with { IsDeleted = true, IsOpen = false, UploadedFolderId = inbox.Id };
        await _database.Drafts.AddAsync(kept);
        await _database.Drafts.AddAsync(discarded);

        var other = account with { ImapHost = "imap.other.example" };
        Assert.True(await service.SaveAsync(other, Password()));

        var saved = (await _database.Accounts.GetByIdAsync(account.Id))!;
        Assert.Equal("imap.other.example", saved.ImapHost);
        Assert.NotEqual(old.MailboxId, saved.MailboxId);
        Assert.Empty(await _database.Folders.ListByAccountAsync(account.Id));
        Assert.Null(await _database.Messages.GetByIdAsync(message.Id));
        Assert.Null(await _database.PendingMoves.GetAsync(message.Id));
        Assert.Null(await _database.Drafts.GetAsync(discarded.Id));
        var draft = (await _database.Drafts.GetAsync(kept.Id))!;
        Assert.Equal((account.Id, (Guid?)null, 0, true), (draft.AccountId, draft.UploadedFolderId, draft.UploadedRevision, draft.NeedsUpload));
        Assert.Equal([FakeCredentialStore.Key(other)], _credentials.Saved.Keys);

        // A sync that still works with the old settings can't fill the new mailbox's cache
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, new FakeCredentialStore());
        var stale = new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, new FakeCredentialStore(), flags);
        await Assert.ThrowsAsync<MailboxChangedException>(() => stale.SyncAccountAsync(old));
        await Assert.ThrowsAsync<MailboxChangedException>(() => _database.Folders.SaveChangesAsync([], [inbox], old));
        Assert.Empty(await _database.Folders.ListByAccountAsync(account.Id));

        // The same UID in the new mailbox is left alone
        await SyncAsync();
        Assert.Empty(_server.Moved);
        Assert.Empty(_server.DeletedForGood);
        Assert.NotNull(await _database.Folders.GetByRoleAsync(account.Id, MailFolderRole.Inbox));
    }

    [Fact]
    public async Task SameMailbox_KeepsMailAndQueues_UntilTheUsernameChanges()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        _server.Inbox.Add(42);
        await SyncAsync();
        var inbox = (await _database.Folders.GetByRoleAsync(account.Id, MailFolderRole.Inbox))!;
        var message = (await _database.Messages.GetByImapUidAsync(account.Id, inbox.Id, 42))!;
        await _database.PendingFlagChanges.QueueAsync(message, MessageFlagKind.Seen, true);

        var edited = account with { DisplayName = "Renamed", ImapPort = 143, ImapUseSsl = false, SmtpHost = "smtp.other.example" };
        Assert.False(await service.SaveAsync(edited, Password()));
        Assert.False(await service.SaveAsync(edited with { EmailAddress = new EmailAddress("new@example.com") }, null));
        Assert.NotNull(await _database.Messages.GetByIdAsync(message.Id));
        Assert.Single(await _database.PendingFlagChanges.ListByAccountAsync(account.Id));

        // The same password with another username may well be another mailbox
        var renamed = edited with { EmailAddress = new EmailAddress("new@example.com") };
        Assert.True(await service.SaveAsync(renamed, Password() with { Username = "someone-else" }));
        Assert.Equal("someone-else", (await _credentials.GetAsync(renamed))!.Username);
        Assert.Null(await _database.Messages.GetByIdAsync(message.Id));
        Assert.Empty(await _database.PendingFlagChanges.ListByAccountAsync(account.Id));
    }

    [Fact]
    public async Task UnexpectedServerTextDoesNotReachConnectionStatus()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        const string marker = "sensitive@example.com/token";
        _server.ConnectError = new IOException(marker);
        _sender.Error = new IOException(marker);
        var result = await service.TestAsync(account, Password());
        Assert.False(result.Succeeded);
        Assert.DoesNotContain(marker, result.ImapError);
        Assert.DoesNotContain(marker, result.SmtpError);
    }

    [Fact]
    public async Task Test_ReportsEachServerSeparately()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");

        Assert.True((await service.TestAsync(account, Password())).Succeeded);

        var reply = new IOException(@"user@example.invalid https://example.invalid/token C:\private\profile");
        _server.ConnectError = new MailServerException(MailServerErrorKind.AuthenticationFailed, reply);
        _sender.Error = new MailServerException(MailServerErrorKind.HostNotFound, reply);
        var result = await service.TestAsync(account, Password());

        Assert.False(result.Succeeded);
        Assert.Equal("Authentication failed. Check the username and password.", result.ImapError);
        Assert.Equal("The server could not be found. Check the server name.", result.SmtpError);
    }

    [Fact]
    public async Task Save_StoresAccountAndPasswordAndRejectsDuplicateAddresses()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");

        await service.SaveAsync(account, Password("secret"));

        Assert.Equal(account.Id, Assert.Single(await _database.Accounts.ListAsync()).Id);
        Assert.Equal("secret", (await _credentials.GetAsync(account))!.Password);

        var duplicate = Account("ME@example.com");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(duplicate, Password()));
        Assert.DoesNotContain("example.com", error.Message);
        Assert.Single(await _database.Accounts.ListAsync());
    }

    [Fact]
    public async Task Save_WithNewAddress_MovesThePassword()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("old@example.com");
        await service.SaveAsync(account, Password("kept"));

        var renamed = account with { EmailAddress = new EmailAddress("new@example.com") };
        await service.SaveAsync(renamed, credentials: null);

        Assert.Equal("kept", (await _credentials.GetAsync(renamed))!.Password);
        Assert.Null(await _credentials.GetAsync(account));
        Assert.Equal("new@example.com", Assert.Single(await _database.Accounts.ListAsync()).EmailAddress.Address);
    }

    [Fact]
    public async Task Save_WhenThePasswordCantBeStored_DoesNotAddTheAccount()
    {
        await InitializeAsync();
        _credentials.Unavailable = true;

        await Assert.ThrowsAsync<CredentialStoreUnavailableException>(() => CreateService().SaveAsync(Account("me@example.com"), Password()));

        Assert.Empty(await _database.Accounts.ListAsync());
    }

    [Fact]
    public async Task RemovalWithLockedKeyringCanBeRetried()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        _credentials.Unavailable = true;
        await Assert.ThrowsAsync<CredentialStoreUnavailableException>(() => service.RemoveAsync(account.Id));
        Assert.Single(await service.ListAsync());
        _credentials.Unavailable = false;
        await service.RemoveAsync(account.Id);
        Assert.Empty(_credentials.Saved);
        Assert.Empty(await service.ListAsync());
    }

    [Fact]
    public async Task StorageFailureRestoresPreviousCredentialsAfterRenameOrRemoval()
    {
        await InitializeAsync();
        var account = Account("me@example.com");
        await CreateService().SaveAsync(account, Password("original"));
        var failing = new AccountSetupService(new FailedWrites(_database.Accounts), _credentials, _server, _sender);
        var renamed = account with { EmailAddress = new EmailAddress("new@example.com") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SaveAsync(renamed, Password("replacement")));
        Assert.Equal("original", Assert.Single(_credentials.Saved).Value.Password);
        Assert.Equal("original", (await _credentials.GetAsync(account))!.Password);
        await Assert.ThrowsAsync<IOException>(() => failing.RemoveAsync(account.Id));
        Assert.Equal("original", (await _credentials.GetAsync(account))!.Password);
    }

    private sealed class FailedWrites(IAccountRepository inner) : IAccountRepository
    {
        public Task<IReadOnlyList<PendingLoginCleanup>> ListLoginCleanupAsync() => inner.ListLoginCleanupAsync();
        public Task CompleteLoginCleanupAsync(long id) => inner.CompleteLoginCleanupAsync(id);
        public Task<MailAccount?> GetByIdAsync(Guid id, CancellationToken token = default) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken token = default) => inner.ListAsync(token);
        public Task UpsertAsync(MailAccount account, CancellationToken token = default) => throw new IOException();
        public Task DeleteAsync(Guid id, CancellationToken token = default) => throw new IOException();
        public Task<MailAccount> ReplaceMailboxAsync(MailAccount account, CancellationToken token = default) => throw new IOException();
    }

    [Fact]
    public async Task Remove_DeletesAccountMailAndPassword()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await _database.Folders.AddAsync(inbox);

        var open = Guid.NewGuid();
        var closed = Guid.NewGuid();
        var other = Account("other@example.com");
        await service.SaveAsync(other, Password());
        var draft = new DraftContent(open, account.Id, "", "", "", "Local", "Text", null, [], null,
            [new AttachmentData(Guid.NewGuid(), "note.txt", "text/plain", [1])]);
        await _database.Drafts.SaveContentAsync(draft);
        await _database.Drafts.SaveContentAsync(draft with { Id = closed, Attachments = null });
        await _database.Drafts.SetOpenAsync(closed, false);
        var kept = Guid.NewGuid();
        await _database.Drafts.SaveContentAsync(draft with { Id = kept, AccountId = other.Id, Attachments = null });

        await service.RemoveAsync(account.Id);

        Assert.Equal(other.Id, Assert.Single(await _database.Accounts.ListAsync()).Id);
        Assert.Null(await _database.Folders.GetByIdAsync(inbox.Id));
        Assert.Null(await _credentials.GetAsync(account));
        Assert.Null(await _database.Drafts.GetAsync(open));
        Assert.Null(await _database.Drafts.GetAsync(closed));
        Assert.Empty(await _database.Drafts.ListAttachmentsAsync(open));
        Assert.NotNull(await _database.Drafts.GetAsync(kept));

        var addedAgain = Account("me@example.com");
        await service.SaveAsync(addedAgain, Password());
        Assert.NotNull(await _database.Accounts.GetByIdAsync(addedAgain.Id));
    }

    [Fact]
    public async Task Sync_WithoutPassword_IsReportedAsAFailure()
    {
        await InitializeAsync();
        var account = Account("me@example.com");
        await _database.Accounts.UpsertAsync(account);
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, _credentials);
        var sync = new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, _credentials, flags);

        var result = await sync.SyncAllAccountsAsync();

        var failure = Assert.Single(result.Failures);
        Assert.Contains("No password saved", failure.Error);
    }

    private AccountSetupService CreateService() => new(_database.Accounts, _credentials, _server, _sender);

    private Task<MailSyncResult> SyncAsync()
    {
        var flags = new MailFlagService(_database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, _credentials);
        return new MailSyncService(_database.Accounts, _database.Folders, _database.Messages, _server, _credentials, flags).SyncAllAccountsAsync();
    }

    private static Draft Draft(Guid accountId) =>
        new(Guid.NewGuid(), accountId, "a@example.test", "", "", "Kept", "Body", null, [], null,
            IsOpen: true, Revision: 1, UploadedRevision: 0, UploadedFolderId: null, ReplacesFolderId: null,
            ReplacesUid: null, IsDeleted: false, UpdatedAt: DateTimeOffset.UtcNow);

    private static MailAccount Account(string address) =>
        new(Guid.NewGuid(), "Me", new EmailAddress(address), "imap.example.com", 993, true, "smtp.example.com", 465, true);

    private static AccountCredentials Password(string password = "password") => new("me@example.com", password);

    private async Task InitializeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();
    }

    private sealed class VerifyingSender : IMailSender
    {
        public Exception? Error { get; set; }

        public Task<byte[]> SendAsync(MailAccount account, AccountCredentials credentials, OutgoingMailMessage message, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default) =>
            Error == null ? Task.CompletedTask : Task.FromException(Error);
    }
}
