using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Badlook.Storage.Repositories;

namespace Badlook.Storage.Tests;

public sealed class SqliteRepositoryTests
{
    [Fact]
    public async Task AccountRepository_UpsertsListsAndDeletesAccounts()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var account = CreateAccount();

        await accounts.UpsertAsync(account);

        var stored = await accounts.GetByIdAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(account.DisplayName, stored.DisplayName);
        Assert.Equal(account.EmailAddress, stored.EmailAddress);

        var updated = account with { DisplayName = "Updated personal" };
        await accounts.UpsertAsync(updated);

        var listed = await accounts.ListAsync();
        Assert.Single(listed);
        Assert.Equal("Updated personal", listed[0].DisplayName);

        await accounts.DeleteAsync(account.Id);

        Assert.Null(await accounts.GetByIdAsync(account.Id));
        Assert.Empty(await accounts.ListAsync());
    }

    [Fact]
    public async Task FolderRepository_UpsertsAndFindsFoldersByAccountFullNameAndRole()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var archive = new MailFolder(Guid.NewGuid(), account.Id, "Archive", "Archive", MailFolderRole.Archive);

        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);
        await folders.UpsertAsync(archive);

        var byId = await folders.GetByIdAsync(inbox.Id);
        var byFullName = await folders.GetByFullNameAsync(account.Id, "INBOX");
        var byRole = await folders.GetByRoleAsync(account.Id, MailFolderRole.Archive);
        var listed = await folders.ListByAccountAsync(account.Id);

        Assert.Equal(inbox, byId);
        Assert.Equal(inbox, byFullName);
        Assert.Equal(archive, byRole);
        Assert.Equal(2, listed.Count);
    }

    [Fact]
    public async Task MessageRepository_UpsertsListsAndUpdatesMessages()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var archive = new MailFolder(Guid.NewGuid(), account.Id, "Archive", "Archive", MailFolderRole.Archive);
        var older = CreateMessage(account.Id, inbox.Id, 1, DateTimeOffset.Parse("2026-12-14T13:53:27.0000000+00:00"));
        var newer = CreateMessage(account.Id, inbox.Id, 2, DateTimeOffset.Parse("2026-12-14T07:47:03.0000000-08:00"));
        var archived = CreateMessage(account.Id, archive.Id, 3, DateTimeOffset.Parse("2026-05-14T08:00:00.0000000+02:00"));

        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);
        await folders.UpsertAsync(archive);
        await messages.UpsertRangeAsync(new[] { older, newer, archived });

        var byId = await messages.GetByIdAsync(older.Id);
        var byUid = await messages.GetByImapUidAsync(account.Id, inbox.Id, older.ImapUid);
        var inboxMessages = await messages.ListByFolderAsync(account.Id, inbox.Id);
        var unifiedInbox = await messages.ListUnifiedInboxAsync();

        Assert.Equal(older, byId);
        Assert.Equal(older, byUid);
        Assert.Equal(new[] { newer.Id, older.Id }, inboxMessages.Select(message => message.Id));
        Assert.Equal(new[] { newer.Id, older.Id }, unifiedInbox.Select(message => message.Id));
        Assert.DoesNotContain(unifiedInbox, message => message.Id == archived.Id);

        await messages.SetReadStateAsync(older.Id, true);
        await messages.SetFlaggedStateAsync(older.Id, true);

        var updatedState = await messages.GetByIdAsync(older.Id);
        Assert.NotNull(updatedState);
        Assert.True(updatedState.IsRead);
        Assert.True(updatedState.IsFlagged);

        var updatedMessage = older with
        {
            Id = Guid.NewGuid(),
            Subject = "Updated subject",
            PreviewText = "Updated preview",
            IsRead = false,
        };

        await messages.UpsertAsync(updatedMessage);

        var upsertedByUid = await messages.GetByImapUidAsync(account.Id, inbox.Id, older.ImapUid);
        Assert.NotNull(upsertedByUid);
        Assert.Equal(updatedMessage.Id, upsertedByUid.Id);
        Assert.Equal("Updated subject", upsertedByUid.Subject);
        Assert.False(upsertedByUid.IsRead);
    }

    [Fact]
    public async Task FolderRepository_StoresSyncState()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);

        Assert.Null(await folders.GetSyncStateAsync(inbox.Id));

        var withModSeq = new MailFolderSyncState(uint.MaxValue, long.MaxValue);
        await folders.SetSyncStateAsync(inbox.Id, withModSeq);
        Assert.Equal(withModSeq, await folders.GetSyncStateAsync(inbox.Id));

        var withoutModSeq = new MailFolderSyncState(42, null);
        await folders.SetSyncStateAsync(inbox.Id, withoutModSeq);
        Assert.Equal(withoutModSeq, await folders.GetSyncStateAsync(inbox.Id));

        await folders.SetSyncStateAsync(inbox.Id, null);
        Assert.Null(await folders.GetSyncStateAsync(inbox.Id));
    }

    [Fact]
    public async Task MessageRepository_UpdatesFlagsAndDeletesByUid()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var archive = new MailFolder(Guid.NewGuid(), account.Id, "Archive", "Archive", MailFolderRole.Archive);
        var now = DateTimeOffset.UtcNow;

        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);
        await folders.UpsertAsync(archive);
        await messages.UpsertRangeAsync(new[]
        {
            CreateMessage(account.Id, inbox.Id, 1, now),
            CreateMessage(account.Id, inbox.Id, 2, now),
            CreateMessage(account.Id, inbox.Id, 3, now),
            CreateMessage(account.Id, archive.Id, 1, now),
        });

        await messages.UpdateFlagsAsync(inbox.Id, new[]
        {
            new MessageFlagState(1, true, true),
            new MessageFlagState(99, true, true), // not stored locally, ignored
        });

        var updated = await messages.GetByImapUidAsync(account.Id, inbox.Id, 1);
        Assert.True(updated!.IsRead);
        Assert.True(updated.IsFlagged);
        Assert.False((await messages.GetByImapUidAsync(account.Id, archive.Id, 1))!.IsRead);

        await messages.DeleteByUidsAsync(inbox.Id, new uint[] { 1, 2 });

        Assert.Equal(new uint[] { 3 }, await messages.GetUidsByFolderAsync(inbox.Id));
        Assert.Equal(new uint[] { 1 }, await messages.GetUidsByFolderAsync(archive.Id));

        await messages.DeleteByFolderAsync(inbox.Id);

        Assert.Empty(await messages.GetUidsByFolderAsync(inbox.Id));
        Assert.Single(await messages.GetUidsByFolderAsync(archive.Id));
    }

    [Fact]
    public async Task MessageRepository_StoresRecipientsAndReferences()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);

        var message = CreateMessage(account.Id, inbox.Id, 1, DateTimeOffset.UtcNow) with
        {
            To = [new EmailAddress("a@example.com", "Doe, \"A\""), new EmailAddress("b@example.com")],
            Cc = [],
            ReplyTo = [new EmailAddress("list@example.com", "List")],
            References = ["one@example.com", "two@example.com"],
        };
        await messages.AddAsync(message);

        var stored = await messages.GetByIdAsync(message.Id);

        Assert.NotNull(stored);
        Assert.Equal(message.To, stored.To);
        Assert.Equal("Doe, \"A\"", stored.To![0].DisplayName);
        Assert.Null(stored.To[1].DisplayName);
        Assert.Empty(stored.Cc!);
        Assert.Equal(message.ReplyTo, stored.ReplyTo);
        Assert.Equal(message.References, stored.References);

        // Messages without recipient data (cached before migration 3) read back as unknown
        var legacy = CreateMessage(account.Id, inbox.Id, 2, DateTimeOffset.UtcNow);
        await messages.AddAsync(legacy);
        var storedLegacy = await messages.GetByIdAsync(legacy.Id);
        Assert.Null(storedLegacy!.To);
        Assert.Null(storedLegacy.References);
    }

    [Fact]
    public async Task MessageRepository_StoresMailingListHeadersAndFindsMessagesWithoutThem()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);

        var newsletter = CreateMessage(account.Id, inbox.Id, 1, DateTimeOffset.UtcNow) with
        {
            ListUnsubscribe = "<https://example.com/u/1>",
            ListUnsubscribePost = "List-Unsubscribe=One-Click",
        };
        var personal = CreateMessage(account.Id, inbox.Id, 2, DateTimeOffset.UtcNow) with
        {
            ListUnsubscribe = string.Empty,
            ListUnsubscribePost = string.Empty,
        };
        var legacy = CreateMessage(account.Id, inbox.Id, 3, DateTimeOffset.UtcNow);
        await messages.AddAsync(newsletter);
        await messages.AddAsync(personal);
        await messages.AddAsync(legacy);

        Assert.False((await messages.GetByIdAsync(newsletter.Id))!.MailingList!.IsOneClick);
        Assert.NotNull((await messages.GetByIdAsync(newsletter.Id))!.MailingList!.WebUrl);
        Assert.NotNull((await messages.GetByIdAsync(newsletter.Id))!.ListUnsubscribePost);
        Assert.Null((await messages.GetByIdAsync(personal.Id))!.MailingList);
        Assert.Equal(new uint[] { 3 }, await messages.GetUidsWithoutListHeadersAsync(inbox.Id));

        await messages.SetListHeadersAsync(inbox.Id, [new MailingListHeaders(3, "<mailto:leave@example.com>", string.Empty)]);

        Assert.Empty(await messages.GetUidsWithoutListHeadersAsync(inbox.Id));
        Assert.NotNull((await messages.GetByIdAsync(legacy.Id))!.MailingList!.Mailto);

        // A later upsert that doesn't know the headers keeps the ones already stored
        await messages.UpsertAsync(newsletter with { ListUnsubscribe = null, ListUnsubscribePost = null, Subject = "Changed" });
        var upserted = await messages.GetByIdAsync(newsletter.Id);
        Assert.Equal("Changed", upserted!.Subject);
        Assert.Equal("<https://example.com/u/1>", upserted.ListUnsubscribe);
    }

    [Fact]
    public async Task PendingFlagChanges_CoalesceCompleteOnlyMatchingValueAndHoldOnlyTheQueuedFlag()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var pending = new SqlitePendingFlagChangeRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var message = CreateMessage(account.Id, inbox.Id, 7, DateTimeOffset.UtcNow);
        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);
        await messages.AddAsync(message);

        await pending.QueueAsync(message, MessageFlagKind.Seen, true);
        var first = (await pending.GetAsync(message.Id, MessageFlagKind.Seen))!;
        await pending.QueueAsync(message, MessageFlagKind.Seen, false); // user toggled back

        var listed = Assert.Single(await pending.ListByAccountAsync(account.Id));
        Assert.False(listed.Value);
        Assert.Equal(7u, listed.ImapUid);
        Assert.Equal(inbox.Id, listed.FolderId);

        // Completing the older push must not remove the newer change
        await pending.CompleteAsync(first);
        Assert.NotNull(await pending.GetAsync(message.Id, MessageFlagKind.Seen));

        // While Seen is queued its local value stays; the star still follows the server
        var readBefore = (await messages.GetByIdAsync(message.Id))!.IsRead;
        var changed = await messages.UpdateFlagsAsync(inbox.Id, new[] { new MessageFlagState(7, !readBefore, true) });
        Assert.Equal(1, changed);
        var updated = (await messages.GetByIdAsync(message.Id))!;
        Assert.Equal((readBefore, true), (updated.IsRead, updated.IsFlagged));
        Assert.Equal(0, await messages.UpdateFlagsAsync(inbox.Id, new[] { new MessageFlagState(7, !readBefore, true) }));

        await pending.RecordFailureAsync(listed, "offline");
        var failed = (await pending.GetAsync(message.Id, MessageFlagKind.Seen))!;
        Assert.Equal(1, failed.Attempts);
        Assert.Equal("offline", failed.LastError);

        // Deleting the message drops its queued changes
        await messages.DeleteByUidsAsync(inbox.Id, new uint[] { 7 });
        Assert.Empty(await pending.ListByAccountAsync(account.Id));
    }

    [Fact]
    public async Task SetAndQueue_StoresTheFlagAndItsQueueEntryTogether()
    {
        var databasePath = await CreateInitializedDatabaseAsync();
        var accounts = new SqliteAccountRepository(databasePath);
        var folders = new SqliteMailFolderRepository(databasePath);
        var messages = new SqliteMailMessageRepository(databasePath);
        var pending = new SqlitePendingFlagChangeRepository(databasePath);
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var message = CreateMessage(account.Id, inbox.Id, 7, DateTimeOffset.UtcNow);
        await accounts.UpsertAsync(account);
        await folders.UpsertAsync(inbox);
        await messages.AddAsync(message);
        var before = (await messages.GetByIdAsync(message.Id))!.IsRead;

        // The queue entry can't be written: the read state stays as it was
        await ExecuteAsync(databasePath, """
            CREATE TRIGGER fail_queue BEFORE INSERT ON pending_flag_changes
            BEGIN SELECT RAISE(ABORT, 'Simulated write error'); END;
            """);
        await Assert.ThrowsAnyAsync<Exception>(() => pending.SetAndQueueAsync(message.Id, MessageFlagKind.Seen, !before));
        Assert.Equal(before, (await messages.GetByIdAsync(message.Id))!.IsRead);
        Assert.Null(await pending.GetAsync(message.Id, MessageFlagKind.Seen));

        await ExecuteAsync(databasePath, "DROP TRIGGER fail_queue;");
        await pending.SetAndQueueAsync(message.Id, MessageFlagKind.Seen, !before);
        Assert.Equal(!before, (await messages.GetByIdAsync(message.Id))!.IsRead);
        Assert.Equal(!before, (await pending.GetAsync(message.Id, MessageFlagKind.Seen))!.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.SetAndQueueAsync(Guid.NewGuid(), MessageFlagKind.Seen, true));
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task SearchCoversOlderMailAndMaintainsTheIndex()
    {
        var db = new LocalMailDatabase(await CreateInitializedDatabaseAsync());
        var account = CreateAccount();
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        await db.Accounts.UpsertAsync(account);
        await db.Folders.UpsertAsync(inbox);
        var date = new DateTimeOffset(2025, 6, 14, 12, 0, 0, TimeSpan.Zero);
        var old = CreateMessage(account.Id, inbox.Id, 2, date) with
        {
            From = new EmailAddress("alice@example.org", "Åsa Berg"),
            To = [new EmailAddress("team@example.com", "Sören"), account.EmailAddress],
            Cc = [new EmailAddress("finance@example.com")],
            BodyText = null, BodyHtml = "<p>Hidden <b>treasure</b> &amp; gold</p>",
            Subject = "Spring budget", IsFlagged = true
        };
        await db.Messages.AddAsync(old);
        await db.Attachments.ReplaceForMessageAsync(old.Id, [new AttachmentData(Guid.NewGuid(), "budget.pdf", "application/pdf", [1])]);
        await db.Messages.UpsertRangeAsync(Enumerable.Range(3, 201)
            .Select(i => CreateMessage(account.Id, inbox.Id, (uint)i, date.AddDays(1))));
        Task<IReadOnlyList<MailMessage>> Find(string query) => db.Messages.SearchAsync(MailSearch.Parse(query), 10);

        Assert.DoesNotContain(await db.Messages.ListByFolderAsync(account.Id, inbox.Id, 200), m => m.Id == old.Id);
        Assert.Equal(old.Id, Assert.Single(await Find("from:alice has:attachment filename:pdf is:unread is:starred in:inbox")).Id);
        Assert.Equal(old.Id, Assert.Single(await Find("from:\"åsa berg\" to:sören cc:finance account:me@example.com")).Id);
        Assert.Equal(old.Id, Assert.Single(await Find("subject:spring body:\"treasure & gold\" -from:bob")).Id);
        Assert.Equal(old.Id, Assert.Single(await Find("after:2025/06/13 before:2025-06-16 on:" + date.ToLocalTime().ToString("yyyy-MM-dd"))).Id);
        Assert.Equal(old.Id, Assert.Single(await Find("from:ÅS -is:read")).Id);
        Assert.Equal(old.Id, Assert.Single(await Find("to:me -from:me")).Id);
        Assert.Empty(await Find("filename:zip"));
        Assert.Empty(await Find("from:alice -has:attachment"));
        Assert.Empty(await Find("subject:\"* OR 1=1 --\""));
        var query = MailSearch.Parse("is:unread");
        var page = await db.Messages.SearchAsync(query, 200);
        var rest = await db.Messages.SearchAsync(query, 200, new(page[^1].Date, page[^1].Id));
        Assert.Equal(202, page.Concat(rest).Select(m => m.Id).Distinct().Count());
        Assert.Equal(old.Id, rest.Last().Id);

        await db.Messages.UpsertAsync(old with { Subject = "Autumn report", IsRead = true });
        Assert.Empty(await Find("spring"));
        Assert.Single(await Find("autumn is:read"));
        await db.Messages.DeleteAsync(old.Id);
        Assert.Empty(await Find("autumn"));
    }

    private static async Task<string> CreateInitializedDatabaseAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-storage-tests");
        Directory.CreateDirectory(directory);

        var databasePath = Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite");
        await new SqliteDatabaseInitializer(databasePath).InitializeAsync();
        return databasePath;
    }

    private static MailAccount CreateAccount()
    {
        return new MailAccount(
            Guid.NewGuid(),
            "Personal",
            new EmailAddress("me@example.com", "Me"),
            "imap.example.com",
            993,
            true,
            "smtp.example.com",
            465,
            true);
    }

    private static MailMessage CreateMessage(
        Guid accountId,
        Guid folderId,
        uint imapUid,
        DateTimeOffset date)
    {
        return new MailMessage(
            Guid.NewGuid(),
            accountId,
            folderId,
            imapUid,
            $"<message-{imapUid}@example.com>",
            $"Subject {imapUid}",
            new EmailAddress($"sender-{imapUid}@example.com", $"Sender {imapUid}"),
            date,
            false,
            false,
            imapUid % 2 == 0,
            $"Preview {imapUid}",
            $"Body {imapUid}",
            null);
    }
}
