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
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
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
