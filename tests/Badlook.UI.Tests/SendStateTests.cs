using Avalonia.Media;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Badlook.Sync;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Tests;

// What a send leaves behind: in the store, after a restart, and in the composer
public sealed class SendStateTests
{
    private static readonly MailAccount Account =
        new(Guid.NewGuid(), "Me", new EmailAddress("me@example.com"), "imap.example.com", 993, true, "smtp.example.com", 465, true);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"badlook-send-{Guid.NewGuid():N}.sqlite");
    private readonly FakeSender _sender = new();

    [Fact]
    public async Task UncertainSend_IsStillMarkedAfterARestartAndGoesOutUnderTheSameId()
    {
        var (_, owner) = await OpenAsync();
        var draft = AddComposer(owner, "Plans");
        _sender.OnSend = _ => throw new SubmissionUncertainException(new IOException("R14-marker@example.invalid"));

        await owner.SendDraftAsync(draft);
        Assert.NotNull(draft.SendMessageId);
        Assert.DoesNotContain("R14-marker", draft.Error);

        // Started again: the draft comes back saying it may have gone out, and asks before sending again
        var (_, restarted) = await OpenAsync();
        var restored = Assert.Single(restarted.Composers);
        Assert.Contains("may already have been sent", restored.Error);
        _sender.OnSend = null;
        await restarted.SendDraftAsync(restored);
        Assert.True(restored.IsConfirming);
        Assert.Single(_sender.Sent);

        await restarted.SendDraftAsync(restored, confirmedRetry: true);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal(_sender.Sent[0].MessageId, _sender.Sent[1].MessageId);
        Assert.Empty(restarted.Composers);
    }

    [Fact]
    public async Task AcceptedSend_IsDoneForInTheStoreBeforeTheSentCopy()
    {
        var (db, owner) = await OpenAsync();
        var draft = AddComposer(owner, "Plans");
        Draft? storedWhenSent = null;
        _sender.AfterSend = async () => storedWhenSent = await db.Drafts.GetAsync(draft.DraftId);

        await owner.SendDraftAsync(draft);

        // Saved before it went out, not yet marked sent while the server had it
        Assert.Equal("Plans", storedWhenSent!.Subject);
        Assert.False(storedWhenSent.IsDeleted);
        Assert.Empty(await db.Drafts.ListOpenAsync());
        var (_, restarted) = await OpenAsync();
        Assert.Empty(restarted.Composers);
    }

    [Fact]
    public async Task EditsMadeWhileSending_EndUpInANewDraft()
    {
        var (_, owner) = await OpenAsync();
        var draft = AddComposer(owner, "Plans");
        _sender.OnSend = _ =>
        {
            draft.Subject = "Plans, part two";
            return Task.CompletedTask;
        };

        await owner.SendDraftAsync(draft);

        Assert.Equal("Plans", Assert.Single(_sender.Sent).Subject);
        var kept = Assert.Single(owner.Composers);
        Assert.NotEqual(draft.DraftId, kept.DraftId);
        Assert.Equal("Plans, part two", kept.Subject);
        Assert.True(kept.HasUnsavedChanges);
    }

    [Fact]
    public async Task FailedSend_ClearsTheAttemptAndSavesEditsMadeMeanwhile()
    {
        var (db, owner) = await OpenAsync();
        var draft = AddComposer(owner, "Plans");
        _sender.OnSend = _ =>
        {
            draft.Subject = "Plans, fixed";
            throw new IOException("rejected https://example.invalid/R14-marker");
        };

        await owner.SendDraftAsync(draft);

        Assert.Null(draft.SendMessageId);
        Assert.DoesNotContain("R14-marker", draft.Error);
        Assert.Null((await db.Drafts.GetAsync(draft.DraftId))!.SendMessageId);
        await WaitUntilAsync(async () => (await db.Drafts.GetAsync(draft.DraftId))!.Subject == "Plans, fixed");
    }

    [Fact]
    public void DraftList_OnlyHidesTheExactSourceAndShowsCompetingEdits()
    {
        var folder = Guid.NewGuid();
        var id = Guid.NewGuid();
        var local = new Draft(id, Account.Id, "", "", "", "Local", "Text", null, [], null,
            false, 1, 0, folder, folder, 7, false, DateTimeOffset.UtcNow, ReplacesUidValidity: 1);
        var source = new MessageListItemViewModel(Guid.NewGuid(), "", "Base", "", "", "", "",
            true, false, false, "", null, IsDraft: true, FolderId: folder, ImapUid: 7, UidValidity: 1);
        var competing = source with { Id = Guid.NewGuid(), DraftId = id, ImapUid = 8, Subject = "Other" };
        var reused = source with { Id = Guid.NewGuid(), UidValidity = 2 };
        var items = MainWindowViewModel.MergeLocalDrafts([source, competing, reused], [local],
            d => source with { Id = d.Id, DraftId = d.Id, IsLocalDraft = true, Subject = d.Subject });

        Assert.Equal([id, competing.Id, reused.Id], items.Select(item => item.Id));
        Assert.StartsWith("Multiple versions", items[0].PreviewText);
        Assert.StartsWith("Multiple versions", items[1].PreviewText);
        Assert.Empty(items[2].PreviewText);
    }

    [Fact]
    public async Task RemovingAccount_WarnsBeforeAutosaveAndClosesComposerOnlyOnConfirmation()
    {
        var (db, owner) = await OpenAsync();
        var settings = owner.CreateSettingsViewModel();
        await settings.ReloadAccountsAsync();
        var row = Assert.Single(settings.AccountRows);
        await row.RemoveCommand.ExecuteAsync(null);
        Assert.Null(row.DraftWarning);
        var draft = AddComposer(owner, "Unsaved");
        await row.ConfirmRemoveCommand.ExecuteAsync(null);
        Assert.Contains("1 draft may contain unsynced changes", row.DraftWarning);
        row.CancelRemoveCommand.Execute(null);
        Assert.Single(owner.Composers);
        Assert.NotNull(await db.Accounts.GetByIdAsync(Account.Id));

        await row.RemoveCommand.ExecuteAsync(null);
        await row.ConfirmRemoveCommand.ExecuteAsync(null);
        Assert.Empty(owner.Composers);
        Assert.Null(await db.Accounts.GetByIdAsync(Account.Id));
        Assert.Null(await db.Drafts.GetAsync(draft.DraftId));
    }

    [Fact]
    public async Task FailedRead_NeverSubmitsStaleText()
    {
        var (_, owner) = await OpenAsync();
        var draft = AddComposer(owner, "Plans");
        draft.FlushEditor = () => throw new IOException();
        await owner.SendDraftAsync(draft);
        Assert.Empty(_sender.Sent);
        Assert.Same(draft, Assert.Single(owner.Composers));
        Assert.True(draft.HasError);
    }

    [Fact]
    public async Task Shutdown_BlocksOnFailedSaveAndRetriesWithTheLatestText()
    {
        var (db, owner) = await OpenAsync();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_save BEFORE INSERT ON drafts
            BEGIN SELECT RAISE(ABORT, 'Simulated write failure'); END;
            """;
        await command.ExecuteNonQueryAsync();
        var draft = AddComposer(owner, "Unsaved");
        Assert.False(await owner.ShutdownAsync());
        Assert.Same(draft, Assert.Single(owner.Composers));
        Assert.True(draft.HasUnsavedChanges);
        Assert.Contains("Unsaved draft", draft.Error);

        command.CommandText = "DROP TRIGGER fail_save";
        await command.ExecuteNonQueryAsync();
        draft.Subject = "Last edit";
        Assert.True(await owner.ShutdownAsync());
        Assert.Equal("Last edit", Assert.Single(await db.Drafts.ListOpenAsync()).Subject);
    }

    [Fact]
    public async Task Restore_SharesAttachmentBudgetAndKeepsDeferredDraftEditable()
    {
        var (db, owner) = await OpenAsync();
        await db.Folders.AddAsync(new MailFolder(Guid.NewGuid(), Account.Id, "Drafts", "Drafts", MailFolderRole.Drafts));
        await owner.OnAccountsChangedAsync();
        foreach (var size in new[] { 2, 2, 1 })
        {
            var file = new AttachmentData(Guid.NewGuid(), "file.bin", "application/octet-stream", new byte[size]);
            await db.Drafts.SaveContentAsync(new DraftContent(Guid.NewGuid(), Account.Id, "", "", "", "Draft",
                "Text", null, [], null, [file]));
        }

        await owner.RestoreOpenDraftsAsync(remainingBytes: 3);
        Assert.Equal(2, owner.Composers.Count);
        Assert.Equal(3, owner.Composers.Sum(c => c.AttachmentBytes));
        await owner.OnAccountsChangedAsync();
        var deferred = Assert.Single(owner.Messages);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)owner.EditDraftCommand).ExecuteAsync(null);
        Assert.Equal(2, owner.Composers.Single(c => c.DraftId == deferred.DraftId).AttachmentBytes);
    }

    [Fact]
    public async Task Restore_WhenOneDraftFails_OthersRemainReachableAndFolderOffersRetry()
    {
        var (db, _) = await OpenAsync();
        var folder = new MailFolder(Guid.NewGuid(), Account.Id, "Drafts", "Drafts", MailFolderRole.Drafts);
        await db.Folders.AddAsync(folder);
        for (int i = 0; i < 6; i++)
            await db.Drafts.SaveContentAsync(new DraftContent(Guid.NewGuid(), Account.Id, "", "", "", $"Draft {i}", "Text", null, [], null));

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_one BEFORE UPDATE OF is_open ON drafts WHEN NEW.subject = 'Draft 2'
            BEGIN SELECT RAISE(ABORT, 'Simulated restore failure'); END;
            """;
        await command.ExecuteNonQueryAsync();

        var (_, owner) = await OpenAsync();
        owner.SetComposerArea(900, 600);
        Assert.True(owner.HasDraftOverflow);
        Assert.Equal(5, owner.MinimizedDrafts.Count);
        Assert.Contains(owner.MinimizedDrafts, draft => draft.Subject == "Draft 5");
        await owner.OnAccountsChangedAsync();
        Assert.Equal("Draft 2", Assert.Single(owner.Messages).Subject);
        command.CommandText = "DROP TRIGGER fail_one";
        await command.ExecuteNonQueryAsync();
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)owner.EditDraftCommand).ExecuteAsync(null);
        Assert.Contains(owner.Composers, d => d.Subject == "Draft 2" && d.IsOpenInStrip);
    }

    [Fact]
    public async Task ClosedLocalDrafts_ShowOnlyTheSelectedDraftsAttachmentsOffline()
    {
        var (db, owner) = await OpenAsync();
        await db.Folders.AddAsync(new MailFolder(Guid.NewGuid(), Account.Id, "Drafts", "Drafts", MailFolderRole.Drafts));
        for (var count = 0; count <= 2; count++)
        {
            var id = Guid.NewGuid();
            var files = Enumerable.Range(1, count).Select(i =>
                new AttachmentData(Guid.NewGuid(), $"file-{count}-{i}.txt", "text/plain", [(byte)i])).ToArray();
            await db.Drafts.SaveContentAsync(new DraftContent(id, Account.Id, "", "", "", $"Draft {count}", "Text", null, [], null, files));
            await db.Drafts.SetOpenAsync(id, false);
        }
        await owner.OnAccountsChangedAsync();
        var items = owner.Messages.OrderBy(m => m.Subject).ToArray();
        Assert.Equal([false, true, true], items.Select(m => m.HasAttachments));
        owner.SelectedMessage = items[1];
        owner.SelectedMessage = items[0];
        Assert.Empty(owner.SelectedAttachments);
        Assert.Null(owner.AttachmentStatus);
        owner.SelectedMessage = items[2];
        await WaitUntilAsync(() => Task.FromResult(!owner.HasAttachmentStatus));
        Assert.Equal(["file-2-1.txt", "file-2-2.txt"], owner.SelectedAttachments.Select(a => a.FileName));
        Assert.Equal(new byte[] { 2 }, await owner.GetAttachmentContentAsync(owner.SelectedAttachments[1]));
        owner.SelectedMessage = items[1];
        await WaitUntilAsync(() => Task.FromResult(!owner.HasAttachmentStatus));
        Assert.Equal("file-1-1.txt", Assert.Single(owner.SelectedAttachments).FileName);
    }

    private async Task<(LocalMailDatabase, MainWindowViewModel)> OpenAsync()
    {
        var db = new LocalMailDatabase(_path);
        await db.InitializeAsync();
        if (await db.Accounts.GetByIdAsync(Account.Id) == null)
            await db.Accounts.UpsertAsync(Account);

        var credentials = new FakeCredentials();
        var drafts = new MailDraftService(db.Accounts, db.Folders, db.Messages, db.Drafts, null!, credentials);
        var send = new MailSendService(db.Accounts, db.Folders, _sender, null!, credentials);
        var owner = new MainWindowViewModel();
        owner.ApplyLoadedData(MainWindowData.CreateDesignData() with
        {
            AccountRepository = db.Accounts,
            FolderRepository = db.Folders,
            MessageRepository = db.Messages,
            SendService = send,
            DraftService = drafts,
            AttachmentService = new MailAttachmentService(db.Accounts, db.Folders, db.Messages, db.Attachments, null!, credentials),
            AccountSetup = new AccountSetupService(db.Accounts, credentials, null!, _sender),
            Folders = [],
            Messages = [],
            SyncOnStartup = false,
        });
        await WaitUntilAsync(() => Task.FromResult(!owner.IsLoading));
        return (db, owner);
    }

    private static ComposerViewModel AddComposer(MainWindowViewModel owner, string subject)
    {
        var from = new AccountOption(Account.Id, "Me <me@example.com>", Brushes.Transparent);
        var draft = new ComposerViewModel(owner, Guid.NewGuid(), false, "New", ComposeDraft.Empty, "", [], [from], from, null);
        owner.Composers.Add(draft);
        draft.To = "friend@example.com";
        draft.Subject = subject;
        return draft;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200 && !await condition(); i++)
            await Task.Delay(25);
        Assert.True(await condition());
    }

    private sealed class FakeSender : IMailSender
    {
        public List<OutgoingMailMessage> Sent { get; } = [];
        public Func<OutgoingMailMessage, Task>? OnSend { get; set; }
        public Func<Task>? AfterSend { get; set; }

        public async Task<byte[]> SendAsync(MailAccount account, AccountCredentials credentials, OutgoingMailMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            if (OnSend != null)
                await OnSend(message);
            if (AfterSend != null)
                await AfterSend();
            return "raw"u8.ToArray();
        }

        public Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeCredentials : ICredentialStore
    {
        public Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken cancellationToken = default) =>
            Task.FromResult<AccountCredentials?>(new AccountCredentials("me", "password"));

        public Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(MailAccount account, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
