using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Tests;

public sealed class SqliteDraftRepositoryTests
{
    [Fact]
    public async Task FullDiskDuringAttachmentWrite_PreservesPendingRevisionAndAllowsRetry()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var original = Content(Guid.NewGuid(), account.Id, "Original") with
        {
            Attachments = [new AttachmentData(Guid.NewGuid(), "old.txt", "text/plain", [42])]
        };
        await database.Drafts.SaveContentAsync(original);
        var edit = original with
        {
            Subject = "Edited",
            Attachments = [new AttachmentData(Guid.NewGuid(), "large.bin", "application/octet-stream", new byte[1024 * 1024])]
        };

        // Limit only the pooled connection for this test's unique database.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA page_count";
        var pages = (long)command.ExecuteScalar()!;
        command.CommandText = $"PRAGMA max_page_count = {pages}";
        Assert.Equal(pages, command.ExecuteScalar());
        connection.Close();
        var error = await Assert.ThrowsAsync<SqliteException>(() => database.Drafts.SaveContentAsync(edit));
        Assert.Equal(13, error.SqliteErrorCode); // SQLITE_FULL
        SqliteConnection.ClearPool(connection);

        var reopened = new LocalMailDatabase(database.DatabasePath);
        await reopened.InitializeAsync();
        var pending = Assert.Single(await reopened.Drafts.ListPendingByAccountAsync(account.Id));
        Assert.Equal("Original", pending.Subject);
        Assert.Equal(1, pending.Revision);
        Assert.True(pending.IsOpen);
        Assert.Equal(new byte[] { 42 }, Assert.Single(await reopened.Drafts.ListAttachmentsAsync(original.Id)).Content);
        await reopened.Drafts.SaveContentAsync(edit);
        Assert.Equal(2, (await reopened.Drafts.GetAsync(edit.Id))!.Revision);
        Assert.Equal("large.bin", Assert.Single(await reopened.Drafts.ListAttachmentsAsync(edit.Id)).FileName);
    }

    [Fact]
    public async Task SaveContent_CreatesAnOpenDraftAndCountsRevisions()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var id = Guid.NewGuid();

        await database.Drafts.SaveContentAsync(Content(id, account.Id, "First"));
        await database.Drafts.SaveContentAsync(Content(id, account.Id, "Second") with { References = ["a@x", "b@x"] });

        var draft = await database.Drafts.GetAsync(id);
        Assert.NotNull(draft);
        Assert.Equal("Second", draft.Subject);
        Assert.Equal(["a@x", "b@x"], draft.References);
        Assert.True(draft.IsOpen);
        Assert.Equal(2, draft.Revision);
        Assert.True(draft.NeedsUpload);
        Assert.Single(await database.Drafts.ListOpenAsync());
        Assert.Single(await database.Drafts.ListPendingByAccountAsync(account.Id));
    }

    [Fact]
    public async Task HtmlBody_IsKeptNextToThePlainText()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var html = Guid.NewGuid();
        var plain = Guid.NewGuid();

        await database.Drafts.SaveContentAsync(Content(html, account.Id, "Html") with { Body = "Hi", BodyHtml = "<div><b>Hi</b></div>" });
        await database.Drafts.SaveContentAsync(Content(plain, account.Id, "Plain"));
        await database.Drafts.AddAsync(new Draft(
            Guid.NewGuid(), account.Id, "", "", "", "Added", "Text", null, [], null,
            IsOpen: true, Revision: 0, UploadedRevision: 0, UploadedFolderId: null,
            ReplacesFolderId: null, ReplacesUid: null, IsDeleted: false, DateTimeOffset.UtcNow, BodyHtml: "<div>Text</div>"));

        var drafts = await database.Drafts.ListOpenAsync();
        Assert.Equal("<div><b>Hi</b></div>", drafts.Single(draft => draft.Id == html).BodyHtml);
        Assert.Equal("Hi", drafts.Single(draft => draft.Id == html).Body);
        Assert.Null(drafts.Single(draft => draft.Id == plain).BodyHtml);
        Assert.Equal("<div>Text</div>", drafts.Single(draft => draft.Subject == "Added").BodyHtml);
    }

    [Fact]
    public async Task MarkUploaded_RecordsNewPredecessorAndClearsPending()
    {
        var (database, account, folder) = await CreateDatabaseAsync();
        var id = Guid.NewGuid();
        await database.Drafts.AddAsync(new Draft(
            id, account.Id, "to@example.com", "", "", "Subject", "Body", null, [], null,
            IsOpen: true, Revision: 1, UploadedRevision: 0, UploadedFolderId: null,
            ReplacesFolderId: folder.Id, ReplacesUid: 7, IsDeleted: false, DateTimeOffset.UtcNow));

        await database.Drafts.MarkUploadedAsync(id, 1, folder.Id, 9, 2);

        var draft = (await database.Drafts.GetAsync(id))!;
        Assert.False(draft.NeedsUpload);
        Assert.Equal(folder.Id, draft.UploadedFolderId);
        Assert.Equal(9u, draft.ReplacesUid);
        Assert.Equal(2u, draft.ReplacesUidValidity);
        Assert.Equal(id, (await database.Drafts.GetBySourceAsync(folder.Id, 9, 2))!.Id);
        Assert.Null(await database.Drafts.GetBySourceAsync(folder.Id, 9, 1));
        Assert.Empty(await database.Drafts.ListPendingByAccountAsync(account.Id));
    }

    [Fact]
    public async Task DeletedDraft_IsPendingButNotOpenAndIgnoresLateSaves()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var id = Guid.NewGuid();
        await database.Drafts.SaveContentAsync(Content(id, account.Id, "Draft"));

        await database.Drafts.MarkDeletedAsync(id);
        await database.Drafts.SaveContentAsync(Content(id, account.Id, "Late autosave"));

        var draft = (await database.Drafts.GetAsync(id))!;
        Assert.True(draft.IsDeleted);
        Assert.Equal("Draft", draft.Subject);
        Assert.Empty(await database.Drafts.ListOpenAsync());
        Assert.Single(await database.Drafts.ListPendingByAccountAsync(account.Id));
    }

    [Fact]
    public async Task ClosedDrafts_AreListedPerAccount()
    {
        var (database, account, _) = await CreateDatabaseAsync();
        var open = Guid.NewGuid();
        var closed = Guid.NewGuid();
        await database.Drafts.SaveContentAsync(Content(open, account.Id, "Open"));
        await database.Drafts.SaveContentAsync(Content(closed, account.Id, "Closed"));

        await database.Drafts.SetOpenAsync(closed, false);

        Assert.Equal(closed, Assert.Single(await database.Drafts.ListClosedByAccountAsync(account.Id)).Id);
        Assert.Equal(open, Assert.Single(await database.Drafts.ListOpenAsync()).Id);
    }

    [Fact]
    public async Task Messages_KeepDraftFields()
    {
        var (database, account, folder) = await CreateDatabaseAsync();
        var draftId = Guid.NewGuid();
        var message = new MailMessage(
            Guid.NewGuid(), account.Id, folder.Id, 3, "<m@x>", "Subject", account.EmailAddress, DateTimeOffset.UnixEpoch,
            true, false, false, "Preview", "Body", null,
            Bcc: [new EmailAddress("secret@example.com")],
            InReplyTo: "parent@x",
            DraftId: draftId);

        await database.Messages.AddAsync(message);
        var stored = (await database.Messages.GetByIdAsync(message.Id))!;

        Assert.Equal(draftId, stored.DraftId);
        Assert.Equal("parent@x", stored.InReplyTo);
        Assert.Equal("secret@example.com", Assert.Single(stored.Bcc!).Address);
    }

    private static DraftContent Content(Guid id, Guid accountId, string subject)
    {
        return new DraftContent(id, accountId, "to@example.com", "", "", subject, "Body", null, [], null);
    }

    private static async Task<(LocalMailDatabase Database, MailAccount Account, MailFolder Folder)> CreateDatabaseAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-storage-tests");
        Directory.CreateDirectory(directory);
        var database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await database.InitializeAsync();

        var account = new MailAccount(Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap", 993, true, "smtp", 465, true);
        await database.Accounts.UpsertAsync(account);
        var folder = new MailFolder(Guid.NewGuid(), account.Id, "Drafts", "Drafts", MailFolderRole.Drafts);
        await database.Folders.AddAsync(folder);

        return (database, account, folder);
    }
}
