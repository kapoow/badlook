using System.Text;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class MailAttachmentServiceTests
{
    private readonly FakeMailServer _server = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;

    [Fact]
    public async Task Sync_StoresAttachmentsWithNewMessages()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.InboxAttachments[1] = [Attachment("report.pdf", "application/pdf", "pdf bytes")];

        await CreateSyncService().SyncAllAccountsAsync();

        var message = Assert.Single(await ListInboxAsync());
        var attachment = Assert.Single(await _database.Attachments.ListByMessageAsync(message.Id));
        Assert.Equal("report.pdf", attachment.FileName);
        Assert.Equal(9, attachment.Size);
        Assert.Equal("pdf bytes", Encoding.UTF8.GetString((await CreateService().GetContentAsync(attachment.Id))));
    }

    [Fact]
    public async Task MessageSyncedBeforeAttachmentsWereKept_FetchesThemFromTheServer()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.InboxAttachments[1] = [Attachment("photo.jpg", "image/jpeg", "jpeg")];

        // A sync without attachment storage, like versions before it existed
        await CreateSyncService(storeAttachments: false).SyncAllAccountsAsync();
        var message = Assert.Single(await ListInboxAsync());
        Assert.Empty(await _database.Attachments.ListByMessageAsync(message.Id));

        var attachments = await CreateService().GetAttachmentsAsync(message.Id);

        Assert.Equal("photo.jpg", Assert.Single(attachments).FileName);
        Assert.Single(await _database.Attachments.ListByMessageAsync(message.Id));
    }

    [Fact]
    public async Task FetchingWhileOffline_Throws()
    {
        await InitializeAsync();
        _server.Inbox.Add(1);
        _server.InboxAttachments[1] = [Attachment("photo.jpg", "image/jpeg", "jpeg")];
        await CreateSyncService(storeAttachments: false).SyncAllAccountsAsync();
        var message = Assert.Single(await ListInboxAsync());

        _server.Offline = true;

        await Assert.ThrowsAsync<IOException>(() => CreateService().GetAttachmentsAsync(message.Id));
    }

    [Fact]
    public async Task DraftAttachments_AreUploadedAndCarriedOverWhenContinued()
    {
        await InitializeAsync();
        var drafts = new MailFolder(Guid.NewGuid(), _account.Id, "Drafts", FakeMailServer.FakeDraftsFolder.FullName, MailFolderRole.Drafts);
        await _database.Folders.AddAsync(drafts);
        await _database.Folders.SetSyncStateAsync(drafts.Id, new(1, null));
        var attachmentService = CreateService();
        var draftService = new MailDraftService(
            _database.Accounts, _database.Folders, _database.Messages, _database.Drafts, _server, new FakeCredentialStore(), attachmentService);
        var id = Guid.NewGuid();

        await draftService.SaveAsync(new DraftContent(
            id, _account.Id, "friend@example.com", "", "", "With file", "Body", null, [], null,
            [Attachment("notes.txt", "", "hello")]));
        await draftService.TryPushAsync(id);

        var copy = Assert.Single(_server.Drafts.Messages.Values);
        Assert.Equal("notes.txt", Assert.Single(copy.Message.Attachments!).FileName);

        // The local mirror of the server copy has the attachment too
        var mirrored = Assert.Single(await _database.Messages.ListByFolderAsync(_account.Id, drafts.Id));
        Assert.Single(await _database.Attachments.ListByMessageAsync(mirrored.Id));

        // That copy holds all of the draft, so closing leaves it only on the server
        var closed = Guid.NewGuid();
        await draftService.SaveAsync(new DraftContent(
            closed, _account.Id, "friend@example.com", "", "", "Closed", "Body", null, [], null,
            [Attachment("plan.txt", "", "draft")]));
        Assert.True(await draftService.TryPushAsync(closed));
        await draftService.CloseAsync(closed);
        Assert.Null(await _database.Drafts.GetAsync(closed));

        // Continued on another computer: no local draft, so it comes from the server copy
        await draftService.DiscardAsync(id);
        await _database.Drafts.DeleteAsync(id);
        var continued = (await draftService.OpenFromMessageAsync(mirrored.Id))?.Draft;

        var carried = Assert.Single(await draftService.ListAttachmentsAsync(continued!.Id));
        Assert.Equal("hello", Encoding.UTF8.GetString(carried.Content));
    }

    private MailAttachmentService CreateService()
    {
        return new MailAttachmentService(
            _database.Accounts, _database.Folders, _database.Messages, _database.Attachments, _server, new FakeCredentialStore());
    }

    private MailSyncService CreateSyncService(bool storeAttachments = true)
    {
        var credentials = new FakeCredentialStore();
        var flags = new MailFlagService(
            _database.Accounts, _database.Folders, _database.Messages, _database.PendingFlagChanges, _server, credentials);
        return new MailSyncService(
            _database.Accounts, _database.Folders, _database.Messages, _server, credentials, flags,
            attachmentService: storeAttachments ? CreateService() : null);
    }

    private async Task<IReadOnlyList<MailMessage>> ListInboxAsync()
    {
        var inbox = await _database.Folders.GetByRoleAsync(_account.Id, MailFolderRole.Inbox);
        return await _database.Messages.ListByFolderAsync(_account.Id, inbox!.Id);
    }

    private static AttachmentData Attachment(string name, string type, string content)
    {
        return new AttachmentData(Guid.NewGuid(), name, type, Encoding.UTF8.GetBytes(content));
    }

    private async Task InitializeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();

        _account = new MailAccount(
            Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap.example.com", 993, true, "smtp.example.com", 465, true);
        await _database.Accounts.UpsertAsync(_account);
    }
}
