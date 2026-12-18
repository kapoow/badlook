using System.Text;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Storage.Tests;

public sealed class SqliteAttachmentTests
{
    [Fact]
    public async Task MessageAttachments_AreReplacedAndGoAwayWithTheMessage()
    {
        var (database, account, folder) = await CreateDatabaseAsync();
        var message = new MailMessage(
            Guid.NewGuid(), account.Id, folder.Id, 1, "<m@x>", "Subject", account.EmailAddress, DateTimeOffset.UnixEpoch,
            true, false, true, "Preview", "Body", null);
        await database.Messages.AddAsync(message);

        await database.Attachments.ReplaceForMessageAsync(message.Id, [Data("old.txt", "old")]);
        await database.Attachments.ReplaceForMessageAsync(message.Id, [Data("a.pdf", "aaaa"), Data("b.png", "bb")]);

        var attachments = await database.Attachments.ListByMessageAsync(message.Id);
        Assert.Equal(["a.pdf", "b.png"], attachments.Select(attachment => attachment.FileName));
        Assert.Equal(4, attachments[0].Size);
        Assert.Equal("bb", Encoding.UTF8.GetString((await database.Attachments.GetContentAsync(attachments[1].Id))!));

        await database.Messages.DeleteByUidsAsync(folder.Id, [1]);

        Assert.Empty(await database.Attachments.ListByMessageAsync(message.Id));
        Assert.Null(await database.Attachments.GetContentAsync(attachments[0].Id));
    }

    [Fact]
    public async Task DraftAttachments_FollowTheSavedContent()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var id = Guid.NewGuid();
        var first = Data("first.txt", "1");
        var second = Data("second.txt", "2");

        await database.Drafts.SaveContentAsync(Content(id, account.Id, [first, second]));
        await database.Drafts.SaveContentAsync(Content(id, account.Id, [second]));
        await database.Drafts.SaveContentAsync(Content(id, account.Id, null));

        var stored = Assert.Single(await database.Drafts.ListAttachmentsAsync(id));
        Assert.Equal(second.Id, stored.Id);
        Assert.Equal("2", Encoding.UTF8.GetString(stored.Content));

        await database.Drafts.DeleteAsync(id);
        Assert.Empty(await database.Drafts.ListAttachmentsAsync(id));
    }

    [Fact]
    public async Task DeletedDraft_IgnoresAttachmentsFromALateSave()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var id = Guid.NewGuid();
        await database.Drafts.SaveContentAsync(Content(id, account.Id, []));
        await database.Drafts.MarkDeletedAsync(id);

        await database.Drafts.SaveContentAsync(Content(id, account.Id, [Data("late.txt", "x")]));

        Assert.Empty(await database.Drafts.ListAttachmentsAsync(id));
    }

    private static AttachmentData Data(string name, string content)
    {
        return new AttachmentData(Guid.NewGuid(), name, "application/octet-stream", Encoding.UTF8.GetBytes(content));
    }

    private static DraftContent Content(Guid id, Guid accountId, IReadOnlyList<AttachmentData>? attachments)
    {
        return new DraftContent(id, accountId, "to@example.com", "", "", "Subject", "Body", null, [], null, attachments);
    }

    private static async Task<(LocalMailDatabase Database, MailAccount Account, MailFolder Folder)> CreateDatabaseAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-storage-tests");
        Directory.CreateDirectory(directory);
        var database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await database.InitializeAsync();

        var account = new MailAccount(Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap", 993, true, "smtp", 465, true);
        await database.Accounts.UpsertAsync(account);
        var folder = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await database.Folders.AddAsync(folder);
        return (database, account, folder);
    }
}
