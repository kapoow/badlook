using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

namespace Badlook.Sync.Tests;

public sealed class MailDraftServiceTests
{
    private readonly FakeMailServer _server = new();
    private LocalMailDatabase _database = null!;
    private MailAccount _account = null!;
    private MailFolder _draftsFolder = null!;

    [Fact]
    public async Task SaveAndPush_UploadsTaggedCopyAndShowsItInTheLocalDraftsFolder()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();

        await service.SaveAsync(Content(id, subject: "Plans", to: "friend@example.com, half-typ"));
        Assert.True(await service.TryPushAsync(id));

        var copy = Assert.Single(_server.Drafts.Messages.Values);
        Assert.Equal(id, copy.DraftId);
        Assert.Equal("Plans", copy.Message.Subject);
        Assert.Equal("friend@example.com", Assert.Single(copy.Message.To).Address);
        Assert.Equal("Me", copy.Message.From.DisplayName);

        var local = Assert.Single(await ListLocalDraftsFolderAsync());
        Assert.Equal(id, local.DraftId);
        Assert.False((await _database.Drafts.GetAsync(id))!.NeedsUpload);
    }

    [Fact]
    public async Task RemovalWarning_IncludesLocalAndPartiallyUploadedDraftsOnly()
    {
        await InitializeAsync();
        var service = CreateService();
        var local = Guid.NewGuid();
        var partial = Guid.NewGuid();
        var complete = Guid.NewGuid();
        await service.SaveAsync(Content(local));
        await service.CloseAsync(local);
        await service.SaveAsync(Content(partial, to: "friend@example.com, half-typ"));
        Assert.True(await service.TryPushAsync(partial));
        await service.SaveAsync(Content(complete));
        Assert.True(await service.TryPushAsync(complete));

        var ids = await service.GetDraftsAtRiskAsync(_account.Id);
        Assert.True(ids.SetEquals([local, partial]));
        Assert.Empty(await service.GetDraftsAtRiskAsync(Guid.NewGuid()));
        await _database.Accounts.DeleteAsync(_account.Id);
        Assert.Equal(2, _server.Drafts.Messages.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingAgain_ReplacesTheServerCopy(bool supportsUidPlus)
    {
        await InitializeAsync();
        _server.SupportsUidPlus = supportsUidPlus;
        var service = CreateService();
        var id = Guid.NewGuid();

        await service.SaveAsync(Content(id, subject: "First"));
        await service.TryPushAsync(id);
        await service.SaveAsync(Content(id, subject: "Second"));
        await service.TryPushAsync(id);

        if (!supportsUidPlus)
        {
            Assert.Empty(_server.Drafts.Messages);
            Assert.True((await _database.Drafts.GetAsync(id))!.NeedsUpload);
            return;
        }
        Assert.Equal("Second", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);


        var local = await ListLocalDraftsFolderAsync();
        Assert.Single(local);
    }

    [Fact]
    public async Task Offline_StaysPendingUntilSyncPushesIt()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));

        _server.Offline = true;
        Assert.False(await service.TryPushAsync(id));
        Assert.True((await _database.Drafts.GetAsync(id))!.NeedsUpload);

        _server.Offline = false;
        await using var connection = await _server.ConnectAsync(_account, new AccountCredentials("user", "password"));
        var result = await service.PushPendingAsync(_account, connection);

        Assert.Equal(new DraftPushResult(1, 0), result);
        Assert.Single(_server.Drafts.Messages);
    }

    [Fact]
    public async Task Close_KeepsDraftLocallyUntilUploadedThenOnlyOnTheServer()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));

        await service.CloseAsync(id);
        Assert.Single(await service.ListLocalOnlyAsync(_account.Id));
        Assert.Empty(await service.ListOpenAsync());

        await service.TryPushAsync(id);

        Assert.Null(await _database.Drafts.GetAsync(id));
        Assert.Empty(await service.ListLocalOnlyAsync(_account.Id));
        Assert.Single(_server.Drafts.Messages);
    }

    [Fact]
    public async Task Close_KeepsTheLocalDraftWhenItsServerCopyLeavesSomethingOut()
    {
        await InitializeAsync();
        var service = CreateService();

        // The server copy has only the valid addresses
        var halfTyped = Guid.NewGuid();
        await service.SaveAsync(Content(halfTyped, subject: "Plans", to: "friend@example.com, half-typ"));
        Assert.True(await service.TryPushAsync(halfTyped));
        await service.CloseAsync(halfTyped);
        var kept = (await _database.Drafts.GetAsync(halfTyped))!;
        Assert.Equal(("friend@example.com, half-typ", false), (kept.To, kept.IsOpen));

        // Too large to fetch back: only a placeholder is stored here
        var large = Guid.NewGuid();
        await service.SaveAsync(Content(large));
        Assert.True(await service.TryPushAsync(large));
        var copy = Assert.Single(await ListLocalDraftsFolderAsync(), m => m.DraftId == large);
        await _database.Messages.UpsertAsync(copy with { Download = MessageDownload.Deferred });
        await service.CloseAsync(large);
        Assert.NotNull(await _database.Drafts.GetAsync(large));

        // Removed from the server by another program, and the removal already synced here
        var removed = Guid.NewGuid();
        await service.SaveAsync(Content(removed));
        Assert.True(await service.TryPushAsync(removed));
        await _database.Messages.DeleteAsync(Assert.Single(await ListLocalDraftsFolderAsync(), m => m.DraftId == removed).Id);
        await service.CloseAsync(removed);
        Assert.NotNull(await _database.Drafts.GetAsync(removed));

        // All three can still be found and opened from the Drafts folder
        Assert.Equal(3, (await service.ListLocalOnlyAsync(_account.Id)).Count);
        Assert.Equal("friend@example.com, half-typ", (await service.ReopenAsync(halfTyped))!.Draft.To);
    }

    [Fact]
    public async Task SendAttempt_IsStoredUntilKnownAndKeepsTheDraftLocal()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));
        Assert.True(await service.TryPushAsync(id));

        // Sending began and its outcome is unknown: the draft stays here, marked, even when closed
        await service.RecordSendAttemptAsync(id, "attempt@example.com");
        await service.CloseAsync(id);
        Assert.Equal("attempt@example.com", (await service.ReopenAsync(id))!.Draft.SendMessageId);

        // Known not to have gone out
        await service.RecordSendAttemptAsync(id, null);
        Assert.Null((await _database.Drafts.GetAsync(id))!.SendMessageId);
    }

    [Fact]
    public async Task Discard_RemovesTheServerCopyToo()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));
        await service.TryPushAsync(id);

        await service.DiscardAsync(id);
        Assert.Empty(await service.ListOpenAsync());
        await service.TryPushAsync(id);

        Assert.Empty(_server.Drafts.Messages);
        Assert.Empty(await ListLocalDraftsFolderAsync());
        Assert.Null(await _database.Drafts.GetAsync(id));
    }

    [Fact]
    public async Task Discard_OfADraftNeverUploaded_NeedsNoServer()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));

        await service.DiscardAsync(id);
        Assert.Empty(await service.ListOpenAsync());
        Assert.True(await service.TryPushAsync(id));

        Assert.Null(await _database.Drafts.GetAsync(id));
        Assert.Empty(_server.Drafts.Messages);
    }

    [Fact]
    public async Task DiscardDuringTheFirstUpload_StillRemovesTheServerCopy()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));

        // Discarded once the server has the copy, before the upload is recorded here
        _server.AfterDraftAppend = () => service.DiscardAsync(id);
        Assert.True(await service.TryPushAsync(id));
        _server.AfterDraftAppend = null;
        Assert.True((await _database.Drafts.GetAsync(id))!.IsDeleted);

        Assert.True(await service.TryPushAsync(id));
        Assert.Empty(_server.Drafts.Messages);
        Assert.Null(await _database.Drafts.GetAsync(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedDraft_StaleClientCannotRemoveAnotherClientsEdit(bool discard)
    {
        await InitializeAsync();
        var first = CreateService();
        var id = Guid.NewGuid();
        var uid = _server.Drafts.Add(id, Outgoing("Original"));
        var original = await AddLocalCopyAsync(uid, id);
        await first.OpenFromMessageAsync(original.Id);
        var edit = Content(id, "Office");

        // A second installation has its own SQLite database and the same IMAP mailbox.
        await InitializeAsync();
        var second = CreateService();
        var stale = await AddLocalCopyAsync(uid, id);
        await second.OpenFromMessageAsync(stale.Id);
        await first.SaveAsync(edit);
        Assert.True(await first.TryPushAsync(id));
        await first.CloseAsync(id);

        if (discard)
            await second.DiscardAsync(id);
        else
            await second.SaveAsync(Content(id, "Home"));
        Assert.True(await second.TryPushAsync(id));
        var office = Assert.Single(_server.Drafts.Messages.Values, d => d.Message.Subject == "Office");
        if (discard)
        {
            Assert.Single(_server.Drafts.Messages);
            return;
        }

        Assert.Equal(2, _server.Drafts.Messages.Count);
        var competing = await AddLocalCopyAsync(office.Uid, id);
        var opened = (await second.OpenFromMessageAsync(competing.Id))!.Draft;
        Assert.Equal("Office", opened.Subject);
        Assert.NotEqual(id, opened.Id);
        await second.SaveAsync(Content(opened.Id, "Office update"));
        Assert.True(await second.TryPushAsync(opened.Id));
        Assert.Equal(["Home", "Office update"], _server.Drafts.Messages.Values.Select(d => d.Message.Subject).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedDraft_OverlappingAppendsKeepBothCopies(bool firstStarts)
    {
        await InitializeAsync();
        var first = CreateService();
        var id = Guid.NewGuid();
        var uid = _server.Drafts.Add(id, Outgoing("Base"));
        await first.OpenFromMessageAsync((await AddLocalCopyAsync(uid, id)).Id);
        await first.SaveAsync(Content(id, "First"));

        await InitializeAsync();
        var second = CreateService();
        await second.OpenFromMessageAsync((await AddLocalCopyAsync(uid, id)).Id);
        await second.SaveAsync(Content(id, "Second"));
        var outer = firstStarts ? first : second;
        var inner = firstStarts ? second : first;
        _server.AfterDraftAppend = async () =>
        {
            _server.AfterDraftAppend = null;
            Assert.True(await inner.TryPushAsync(id));
        };
        Assert.True(await outer.TryPushAsync(id));
        Assert.Equal(["First", "Second"], _server.Drafts.Messages.Values.Select(d => d.Message.Subject).Order());

        await first.DiscardAsync(id);
        Assert.True(await first.TryPushAsync(id));
        Assert.Equal("Second", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);
    }

    [Fact]
    public async Task LostAppendReply_RetryLeavesUnconfirmedCopyAlone()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id, "First"));
        _server.AfterDraftAppend = () => throw new IOException("Reply lost");
        Assert.False(await service.TryPushAsync(id));
        _server.AfterDraftAppend = null;
        await service.SaveAsync(Content(id, "Second"));
        Assert.True(await service.TryPushAsync(id));
        await service.DiscardAsync(id);
        Assert.True(await service.TryPushAsync(id));
        Assert.Equal("First", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);
    }

    [Fact]
    public async Task LegacyDraft_WithoutRecordedUidDoesNotOwnMatchingServerCopies()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        var uid = _server.Drafts.Add(id, Outgoing("Office"));
        await AddLocalCopyAsync(uid, id);
        await _database.Drafts.AddAsync(new Draft(id, _account.Id, "", "", "", "Local", "Text", null, [], null,
            true, 1, 1, _draftsFolder.Id, null, null, false, DateTimeOffset.UtcNow));
        await service.CloseAsync(id);
        Assert.Single(await service.ListLocalOnlyAsync(_account.Id));
        await service.DiscardAsync(id);
        Assert.True(await service.TryPushAsync(id));
        Assert.Equal(uid, Assert.Single(_server.Drafts.Messages.Values).Uid);
    }

    [Fact]
    public async Task ClosingUneditedDraft_AfterGenerationChangeKeepsLocalCopy()
    {
        await InitializeAsync();
        var service = CreateService();
        var uid = _server.Drafts.Add(null, Outgoing("Original"));
        var draft = (await service.OpenFromMessageAsync((await AddLocalCopyAsync(uid, null)).Id))!.Draft;
        await _database.Folders.SetSyncStateAsync(_draftsFolder.Id, new(2, null));
        await service.CloseAsync(draft.Id);
        Assert.Equal(draft.Id, Assert.Single(await service.ListLocalOnlyAsync(_account.Id)).Id);
        await service.DiscardAsync(draft.Id);
        Assert.False(await service.TryPushAsync(draft.Id));
        Assert.Single(_server.Drafts.Messages);
    }

    [Fact]
    public async Task ForeignDraft_ReopeningAndClosingWithoutEditsLeavesOneCopy()
    {
        await InitializeAsync();
        var service = CreateService();
        var uid = _server.Drafts.Add(null, Outgoing("Webmail draft"));
        var message = await AddLocalCopyAsync(uid, null);
        for (var i = 0; i < 3; i++)
        {
            var opened = (await service.OpenFromMessageAsync(message.Id))!.Draft;
            Assert.Equal(opened.Id, (await service.OpenFromMessageAsync(message.Id))!.Draft.Id);
            await service.CloseAsync(opened.Id);
            Assert.Empty(await service.ListLocalOnlyAsync(_account.Id));
            Assert.Empty(await service.ListOpenAsync());
        }
        Assert.Equal(uid, Assert.Single(_server.Drafts.Messages.Values).Uid);
    }

    [Fact]
    public async Task DraftFromAnotherMailProgram_IsReplacedOnceSaved()
    {
        await InitializeAsync();
        var service = CreateService();
        var foreignUid = _server.Drafts.Add(null, Outgoing("Webmail draft"));
        var message = await AddLocalCopyAsync(foreignUid, draftId: null);

        var draft = (await service.OpenFromMessageAsync(message.Id))?.Draft;
        Assert.NotNull(draft);
        Assert.False(draft.NeedsUpload);
        Assert.Equal("Webmail draft", draft.Subject);

        await service.SaveAsync(Content(draft.Id, subject: "Webmail draft, continued"));
        await service.TryPushAsync(draft.Id);

        var copy = Assert.Single(_server.Drafts.Messages.Values);
        Assert.Equal(draft.Id, copy.DraftId);
        Assert.Equal("Webmail draft, continued", copy.Message.Subject);
    }

    [Fact]
    public async Task HtmlDraft_IsUploadedWithItsPlainTextVersion()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();

        await service.SaveAsync(Content(id) with { Body = "Hi there", BodyHtml = "<div><b>Hi</b> there</div>" });
        await service.TryPushAsync(id);

        var copy = Assert.Single(_server.Drafts.Messages.Values);
        Assert.Equal("<div><b>Hi</b> there</div>", copy.Message.BodyHtml);
        Assert.Equal("Hi there", copy.Message.BodyText);
    }

    [Fact]
    public async Task HtmlDraftFromAnotherMailProgram_OpensWithItsBodyHtml()
    {
        await InitializeAsync();
        var service = CreateService();
        var uid = _server.Drafts.Add(null, Outgoing("Webmail draft"));
        var message = await AddLocalCopyAsync(uid, draftId: null) with
        {
            BodyText = null,
            BodyHtml = "<html><head><style>b{}</style></head><body><p>Hello <b>you</b></p></body></html>",
        };
        await _database.Messages.UpsertAsync(message);

        var draft = (await service.OpenFromMessageAsync(message.Id))?.Draft;

        Assert.Equal("<p>Hello <b>you</b></p>", draft!.BodyHtml);
        Assert.Equal("Hello you", draft.Body);
    }

    [Fact]
    public async Task OwnDraftSavedOnAnotherComputer_KeepsItsIdSoItsCopyIsReplaced()
    {
        await InitializeAsync();
        var service = CreateService();
        var draftId = Guid.NewGuid();
        var uid = _server.Drafts.Add(draftId, Outgoing("From the office"));
        var message = await AddLocalCopyAsync(uid, draftId);

        var draft = (await service.OpenFromMessageAsync(message.Id))?.Draft;

        Assert.Equal(draftId, draft!.Id);
        Assert.False(draft.NeedsUpload);

        await service.SaveAsync(Content(draftId, subject: "From home"));
        await service.TryPushAsync(draftId);
        Assert.Equal("From home", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);
    }

    [Fact]
    public async Task WithoutKnownDraftsFolder_StaysLocal()
    {
        await InitializeAsync(withDraftsFolder: false);
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));

        Assert.False(await service.TryPushAsync(id));
        Assert.True((await _database.Drafts.GetAsync(id))!.NeedsUpload);
        Assert.Empty(_server.Drafts.Messages);
    }

    [Fact]
    public async Task DraftCleanup_FailedDisposalDoesNotBlockNextPushOrCloseBorrowedConnection()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));
        _server.FailDispose = true;
        Assert.True(await service.TryPushAsync(id));
        _server.FailDispose = false;
        Assert.Equal(1, _server.DisposeAttempts);

        await service.SaveAsync(Content(id, "Updated"));
        await using var borrowed = await _server.ConnectAsync(_account, new AccountCredentials("test", "test"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal(new DraftPushResult(1, 0), await service.PushPendingAsync(_account, borrowed, timeout.Token));
        Assert.Equal(1, _server.DisposeAttempts);
        Assert.Equal("Updated", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);
    }

    [Fact]
    public async Task DraftCleanup_SenderChangeAttemptsBothOwnedConnectionsEvenIfTheFirstFails()
    {
        await InitializeAsync();
        var service = CreateService();
        var id = Guid.NewGuid();
        await service.SaveAsync(Content(id));
        Assert.True(await service.TryPushAsync(id));
        var other = _account with { Id = Guid.NewGuid(), EmailAddress = new EmailAddress("other@example.com") };
        await _database.Accounts.UpsertAsync(other);
        var folder = _draftsFolder with { Id = Guid.NewGuid(), AccountId = other.Id };
        await _database.Folders.AddAsync(folder);
        await _database.Folders.SetSyncStateAsync(folder.Id, new(1, null));
        await service.SaveAsync(Content(id) with { AccountId = other.Id });
        _server.FailDispose = true;
        var before = _server.DisposeAttempts;
        Assert.True(await service.TryPushAsync(id));
        Assert.Equal(before + 2, _server.DisposeAttempts);
    }

    private MailDraftService CreateService()
    {
        return new MailDraftService(
            _database.Accounts,
            _database.Folders,
            _database.Messages,
            _database.Drafts,
            _server,
            new FakeCredentialStore());
    }

    private DraftContent Content(Guid id, string subject = "Hello", string to = "friend@example.com")
    {
        return new DraftContent(id, _account.Id, to, string.Empty, string.Empty, subject, "Body", null, [], null);
    }

    private OutgoingMailMessage Outgoing(string subject)
    {
        return new OutgoingMailMessage(_account.EmailAddress, [new EmailAddress("friend@example.com")], [], [], subject, "Body");
    }

    [Fact]
    public async Task ForeignDraft_ReusedUidIsNotDeletedAfterFolderReset()
    {
        await InitializeAsync();
        var service = CreateService();
        var uid = _server.Drafts.Add(null, Outgoing("Foreign"));
        var message = await AddLocalCopyAsync(uid, null);
        var draft = (await service.OpenFromMessageAsync(message.Id))?.Draft;
        await _database.Folders.SetSyncStateAsync(_draftsFolder.Id, new(2, null));
        await service.SaveAsync(Content(draft!.Id, subject: "Edited"));
        Assert.False(await service.TryPushAsync(draft.Id));
        Assert.True((await _database.Drafts.GetAsync(draft.Id))!.NeedsUpload);
        Assert.Equal("Foreign", Assert.Single(_server.Drafts.Messages.Values).Message.Subject);
    }

    private async Task<MailMessage> AddLocalCopyAsync(uint uid, Guid? draftId)
    {
        var draft = _server.Drafts.Messages[uid];
        var message = new MailMessage(
            Guid.NewGuid(),
            _account.Id,
            _draftsFolder.Id,
            uid,
            $"<draft-{uid}@example.com>",
            draft.Message.Subject,
            draft.Message.From,
            DateTimeOffset.UnixEpoch,
            true,
            false,
            false,
            draft.Message.BodyText,
            draft.Message.BodyText,
            null,
            draft.Message.To,
            DraftId: draftId, UidValidity: 1);
        await _database.Messages.AddAsync(message);
        return message;
    }

    private async Task<IReadOnlyList<MailMessage>> ListLocalDraftsFolderAsync()
    {
        return await _database.Messages.ListByFolderAsync(_account.Id, _draftsFolder.Id);
    }

    private async Task InitializeAsync(bool withDraftsFolder = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "badlook-sync-tests");
        Directory.CreateDirectory(directory);
        _database = new LocalMailDatabase(Path.Combine(directory, $"{Guid.NewGuid():N}.sqlite"));
        await _database.InitializeAsync();

        _account = new MailAccount(
            Guid.NewGuid(),
            "Me",
            new EmailAddress("me@example.com"),
            "imap.example.com",
            993,
            true,
            "smtp.example.com",
            465,
            true);
        await _database.Accounts.UpsertAsync(_account);

        _draftsFolder = new MailFolder(Guid.NewGuid(), _account.Id, "Drafts", FakeMailServer.FakeDraftsFolder.FullName, MailFolderRole.Drafts);
        if (withDraftsFolder)
        {
            await _database.Folders.AddAsync(_draftsFolder);
            await _database.Folders.SetSyncStateAsync(_draftsFolder.Id, new(1, null));
        }
    }
}
