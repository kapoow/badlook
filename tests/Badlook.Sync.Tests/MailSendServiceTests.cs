using System.Text;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class MailSendServiceTests
{
    private readonly FakeMailServer _server = new();
    private readonly FakeMailSender _sender = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;

    [Fact]
    public async Task Send_SendsAndSavesReadCopyToSentFolder()
    {
        await InitializeAsync(withSentFolder: true);

        var result = await CreateService().SendAsync(_account.Id, CreateMessage());

        Assert.True(result.SavedToSentFolder);
        Assert.Single(_sender.Sent);
        var appended = Assert.Single(_server.AppendedMessages);
        Assert.Equal("INBOX.Sent", appended.FolderFullName);
        Assert.True(appended.IsRead);
        Assert.Equal("raw:Hello", Encoding.UTF8.GetString(appended.RawMessage));
    }

    [Fact]
    public async Task Send_WithoutKnownSentFolder_StillSends()
    {
        await InitializeAsync(withSentFolder: false);

        var result = await CreateService().SendAsync(_account.Id, CreateMessage());

        Assert.False(result.SavedToSentFolder);
        Assert.Single(_sender.Sent);
        Assert.Empty(_server.AppendedMessages);
    }

    [Fact]
    public async Task Send_WhenSavingCopyFails_ReportsItWithoutThrowing()
    {
        await InitializeAsync(withSentFolder: true);
        _server.FailAppend = true;

        var result = await CreateService().SendAsync(_account.Id, CreateMessage());

        Assert.False(result.SavedToSentFolder);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Send_CancellationDuringArchive_DoesNotUndoAcceptance()
    {
        await InitializeAsync(withSentFolder: true);
        _server.CancelAppend = true;
        var result = await CreateService().SendAsync(_account.Id, CreateMessage());
        Assert.False(result.SavedToSentFolder);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Send_WhenSmtpFails_ThrowsAndSavesNothing()
    {
        await InitializeAsync(withSentFolder: true);
        _sender.Fail = true;
        var accepted = false;

        await Assert.ThrowsAsync<IOException>(() => CreateService().SendAsync(_account.Id, CreateMessage(), () =>
        {
            accepted = true;
            return Task.CompletedTask;
        }));

        Assert.Empty(_server.AppendedMessages);
        Assert.False(accepted);
    }

    [Fact]
    public async Task Send_RecordsAcceptanceBeforeTheSentCopy_EvenIfThatFails()
    {
        await InitializeAsync(withSentFolder: true);
        var appendedWhenAccepted = -1;
        var result = await CreateService().SendAsync(_account.Id, CreateMessage(), () =>
        {
            appendedWhenAccepted = _server.AppendedMessages.Count;
            return Task.CompletedTask;
        });
        Assert.True(result.SavedToSentFolder);
        Assert.Equal(0, appendedWhenAccepted);

        // A failing record doesn't turn a sent message into a failed one
        _server.FailAppend = true;
        result = await CreateService().SendAsync(_account.Id, CreateMessage(), () => throw new IOException());
        Assert.False(result.SavedToSentFolder);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public void SendingAgain_KeepsTheMessageId()
    {
        var message = new OutgoingMailMessage(new EmailAddress("me@example.com"), [new EmailAddress("you@example.com")], [], [], "Hi", "Body");
        Assert.Equal("fixed@example.com", Badlook.Mail.MimeMessageMapper.ToMimeMessage(message with { MessageId = "fixed@example.com" }).MessageId);
        Assert.NotEqual(
            Badlook.Mail.MimeMessageMapper.ToMimeMessage(message).MessageId,
            Badlook.Mail.MimeMessageMapper.ToMimeMessage(message).MessageId);
    }

    private MailSendService CreateService()
    {
        return new MailSendService(_database.Accounts, _database.Folders, _sender, _server, new FakeCredentialStore());
    }

    private async Task InitializeAsync(bool withSentFolder)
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

        if (withSentFolder)
        {
            await _database.Folders.AddAsync(new MailFolder(Guid.NewGuid(), _account.Id, "Sent", "INBOX.Sent", MailFolderRole.Sent));
        }
    }

    private OutgoingMailMessage CreateMessage()
    {
        return new OutgoingMailMessage(
            _account.EmailAddress,
            [new EmailAddress("friend@example.com")],
            [],
            [],
            "Hello",
            "Body");
    }

    private sealed class FakeMailSender : IMailSender
    {
        public List<OutgoingMailMessage> Sent { get; } = [];

        public bool Fail { get; set; }

        public Task<byte[]> SendAsync(
            MailAccount account,
            AccountCredentials credentials,
            OutgoingMailMessage message,
            CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new IOException("SMTP failed");

            Sent.Add(message);
            return Task.FromResult(Encoding.UTF8.GetBytes($"raw:{message.Subject}"));
        }

        public Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
