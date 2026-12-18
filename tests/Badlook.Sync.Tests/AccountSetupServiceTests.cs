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

    [Fact]
    public async Task Test_ReportsEachServerSeparately()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");

        Assert.True((await service.TestAsync(account, Password())).Succeeded);

        _server.ConnectError = new MailServerException(MailServerErrorKind.AuthenticationFailed, "The server didn't accept the username or password.");
        _sender.Error = new MailServerException(MailServerErrorKind.HostNotFound, "The server smtp.example.com could not be found.");
        var result = await service.TestAsync(account, Password());

        Assert.False(result.Succeeded);
        Assert.Equal("The server didn't accept the username or password.", result.ImapError);
        Assert.Equal("The server smtp.example.com could not be found.", result.SmtpError);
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(duplicate, Password()));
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
    public async Task Remove_DeletesAccountMailAndPassword()
    {
        await InitializeAsync();
        var service = CreateService();
        var account = Account("me@example.com");
        await service.SaveAsync(account, Password());
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await _database.Folders.AddAsync(inbox);

        await service.RemoveAsync(account.Id);

        Assert.Empty(await _database.Accounts.ListAsync());
        Assert.Null(await _database.Folders.GetByIdAsync(inbox.Id));
        Assert.Empty(_credentials.Saved);
    }

    [Fact]
    public async Task Import_AddsMissingAccountsAndMovesPasswordsOnlyWhenNoneStored()
    {
        await InitializeAsync();
        var service = CreateService();
        var existing = Account("existing@example.com");
        await service.SaveAsync(existing, Password("set in the app"));

        var complete = await service.ImportAsync(
        [
            new AccountImport(existing with { Id = Guid.NewGuid(), DisplayName = "From .env" }, Password("from .env")),
            new AccountImport(Account("new@example.com"), Password("new")),
            new AccountImport(Account("nopassword@example.com"), null),
        ]);

        Assert.True(complete);
        var accounts = await _database.Accounts.ListAsync();
        Assert.Equal(3, accounts.Count);
        Assert.Equal(existing.DisplayName, accounts.Single(account => account.Id == existing.Id).DisplayName);
        Assert.Equal("set in the app", (await _credentials.GetAsync(existing))!.Password);
        Assert.Equal("new", _credentials.Saved["new@example.com"].Password);
    }

    [Fact]
    public async Task Import_WithoutCredentialStore_ReportsItIsIncomplete()
    {
        await InitializeAsync();
        _credentials.Unavailable = true;

        var complete = await CreateService().ImportAsync([new AccountImport(Account("me@example.com"), Password())]);

        Assert.False(complete);
        Assert.Single(await _database.Accounts.ListAsync());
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
