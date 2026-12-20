using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

[Collection("Headless")]
public sealed class MailSearchTests
{
    [Fact]
    public async Task UnsubscribeOnlyOpensTheDisplayedPageAfterConfirmation()
    {
        var vm = new MainWindowViewModel();
        Uri? opened = null;
        vm.OpenUri = uri => { opened = uri; return Task.CompletedTask; };
        vm.SelectedMessage = new(Guid.NewGuid(), "List", "Update", "", "", "", "", true, false, false, "", null,
            MailingList: MailingList.Parse("<https://lists.example/u/1>", "List-Unsubscribe=One-Click"));
        Assert.Contains("https://lists.example", vm.MailingListText);
        vm.UnsubscribeCommand.Execute(null);
        Assert.True(vm.IsConfirmingUnsubscribe);
        Assert.Null(opened);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.ConfirmUnsubscribeCommand).ExecuteAsync(null);
        Assert.Equal(new Uri("https://lists.example/u/1"), opened);
    }

    [Fact]
    public async Task EnterSearchesAcrossFoldersAndEscRestoresSelection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"badlook-search-{Guid.NewGuid():N}.sqlite");
        var db = new LocalMailDatabase(path);
        await db.InitializeAsync();
        var account = new MailAccount(Guid.NewGuid(), "Home", new EmailAddress("me@example.org"),
            "imap", 993, true, "smtp", 465, true);
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var archive = new MailFolder(Guid.NewGuid(), account.Id, "Archive", "Archive", MailFolderRole.Archive);
        await db.Accounts.UpsertAsync(account);
        await db.Folders.UpsertAsync(inbox);
        await db.Folders.UpsertAsync(archive);
        var original = new MailMessage(Guid.NewGuid(), account.Id, inbox.Id, 1, "id", "Inbox message",
            account.EmailAddress, DateTimeOffset.UtcNow, true, false, false, "Preview", "Body", null);
        await db.Messages.AddAsync(original);
        await db.Messages.UpsertRangeAsync(Enumerable.Range(1, 101).Select(i => original with
        {
            FolderId = archive.Id, Id = Guid.NewGuid(), ImapUid = (uint)i, IsRead = false,
            Subject = $"Invoice {i}", HasAttachments = true
        }));

        await TestApp.Session.Dispatch(() =>
        {
            var vm = new MainWindowViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                vm.ApplyLoadedData(MainWindowData.CreateDesignData() with
                {
                    AccountRepository = db.Accounts, FolderRepository = db.Folders, MessageRepository = db.Messages
                });
                WaitUntil(() => vm.SelectedMessage?.Id == original.Id && !vm.IsLoading);
                var stored = db.Messages.UpsertAsync(original with { IsRead = false });
                WaitUntil(() => stored.IsCompletedSuccessfully);
                var reload = vm.OnAccountsChangedAsync();
                WaitUntil(() => reload.IsCompletedSuccessfully);
                Assert.True(vm.SelectedMessage!.IsUnread);
                var box = window.FindControl<TextBox>("FindBox")!;
                box.Focus();
                box.Text = "is:unread has:attachment subject:invoice";
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                WaitUntil(() => vm.HasNextPage);
                Assert.Equal(100, vm.Messages.Count);
                Assert.Null(vm.SelectedMessage);
                Assert.All(vm.Messages, message => Assert.True(message.IsUnread));
                var firstPage = vm.Messages.Select(message => message.Id).ToArray();
                var older = vm.ChangeSearchPageAsync(true);
                WaitUntil(() => older.IsCompleted);
                Assert.DoesNotContain(Assert.Single(vm.Messages).Id, firstPage);
                Assert.True(vm.HasPreviousPage);
                var newer = vm.ChangeSearchPageAsync(false);
                WaitUntil(() => newer.IsCompleted);
                Assert.Equal(firstPage, vm.Messages.Select(message => message.Id));
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                WaitUntil(() => vm.SelectedMessage?.Id == original.Id);
                Assert.Equal(inbox.Id, vm.SelectedFolder?.Id);
                Assert.False(vm.ShowingSearch);
                Assert.True(string.IsNullOrEmpty(box.Text));
                Assert.True(vm.SelectedMessage!.IsUnread);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Reload_RespectsLaterFolderSelectionAndClearsReaderOnFailure()
    {
        var path = Path.Combine(Path.GetTempPath(), $"badlook-reload-{Guid.NewGuid():N}.sqlite");
        var db = new LocalMailDatabase(path);
        await db.InitializeAsync();
        var account = new MailAccount(Guid.NewGuid(), "Home", new EmailAddress("me@example.org"),
            "imap", 993, true, "smtp", 465, true);
        await db.Accounts.UpsertAsync(account);
        var inbox = new MailFolder(Guid.NewGuid(), account.Id, "Inbox", "INBOX", MailFolderRole.Inbox);
        var archive = new MailFolder(Guid.NewGuid(), account.Id, "Archive", "Archive", MailFolderRole.Archive);
        foreach (var folder in new[] { inbox, archive })
        {
            await db.Folders.AddAsync(folder);
            await db.Messages.AddAsync(new MailMessage(Guid.NewGuid(), account.Id, folder.Id, 1, "id", folder.Name,
                account.EmailAddress, DateTimeOffset.UtcNow, true, false, false, "Preview", "Body", null));
        }
        var gate = new DelayedAccounts(db.Accounts);
        var vm = new MainWindowViewModel();
        vm.ApplyLoadedData(MainWindowData.CreateDesignData() with
        {
            AccountRepository = gate, FolderRepository = db.Folders, MessageRepository = db.Messages
        });
        await WaitForAsync(() => !vm.IsLoading);
        var reload = vm.OnAccountsChangedAsync();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == archive.Id);
        await WaitForAsync(() => vm.SelectedMessage?.FolderId == archive.Id);
        gate.Resume.SetResult();
        await reload;
        Assert.Equal(archive.Id, vm.SelectedFolder?.Id);
        Assert.Equal(archive.Id, vm.SelectedMessage?.FolderId);

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "ALTER TABLE messages RENAME TO inaccessible_messages";
        await command.ExecuteNonQueryAsync();
        vm.SelectedFolder = vm.Folders.Single(f => f.Id == inbox.Id);
        await WaitForAsync(() => vm.EmptyListText.Contains("Could not load"));
        Assert.Null(vm.SelectedMessage);
        Assert.Empty(vm.Messages);
    }

    private sealed class DelayedAccounts(IAccountRepository inner) : IAccountRepository
    {
        public Task<IReadOnlyList<PendingLoginCleanup>> ListLoginCleanupAsync() => inner.ListLoginCleanupAsync();
        public Task CompleteLoginCleanupAsync(long id) => inner.CompleteLoginCleanupAsync(id);
        private int _calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken token = default)
        {
            if (++_calls == 2)
            {
                Started.SetResult();
                await Resume.Task;
            }
            return await inner.ListAsync(token);
        }
        public Task<MailAccount?> GetByIdAsync(Guid id, CancellationToken token = default) => inner.GetByIdAsync(id, token);
        public Task UpsertAsync(MailAccount account, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<MailAccount> ReplaceMailboxAsync(MailAccount account, CancellationToken token = default) => throw new NotSupportedException();
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }

    private static void WaitUntil(Func<bool> done)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!done() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.True(done());
    }
}
