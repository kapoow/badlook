using Avalonia.Controls;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Badlook.Sync;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

[Collection("Headless")]
public sealed class ModalDialogTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountClose_CancelsBeforeWriteAndWaitsDuringWrite(bool duringTest)
    {
        var db = new LocalMailDatabase(Path.Combine(Path.GetTempPath(), $"badlook-dialog-{Guid.NewGuid():N}.sqlite"));
        await db.InitializeAsync();
        var gate = new AccountGate(duringTest);
        var setup = new AccountSetupService(db.Accounts, gate, gate, gate);
        await TestApp.Session.Dispatch<bool>(async () =>
        {
            var owner = new Window();
            owner.Show();
            var editor = new AccountEditorViewModel(setup, null) { EmailAddress = "demo@example.org", Password = "test" };
            var dialog = new AccountWindow { DataContext = editor };
            try
            {
                var result = dialog.ShowDialog<bool>(owner);
                var saving = editor.SaveAsync();
                await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                dialog.Close(false);
                var stayedOpen = dialog.IsVisible;
                gate.Resume.TrySetResult();
                Assert.Equal(!duringTest, await saving);
                Assert.Equal(!duringTest, stayedOpen);
                if (stayedOpen) dialog.Close(true);
                Assert.Equal(!duringTest, await result);
                return true;
            }
            finally
            {
                gate.Resume.TrySetResult();
                owner.Close();
            }
        }, CancellationToken.None);
        Assert.Equal(duringTest ? 0 : 1, (await db.Accounts.ListAsync()).Count);
    }

    private sealed class AccountGate(bool duringTest) : IMailServerConnector, IMailSender, ICredentialStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task Pause()
        {
            Started.TrySetResult();
            return Resume.Task;
        }

        public async Task<IMailServerConnection> ConnectAsync(MailAccount account, AccountCredentials credentials, CancellationToken token = default)
        {
            if (duringTest) await Pause(); // Even if the server ignores cancellation
            return null!;
        }
        public Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken token = default) => Task.CompletedTask;
        public Task<byte[]> SendAsync(MailAccount account, AccountCredentials credentials, OutgoingMailMessage message, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken token = default) => Task.FromResult<AccountCredentials?>(null);
        public Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken token = default) => duringTest ? Task.CompletedTask : Pause();
        public Task DeleteAsync(MailAccount account, CancellationToken token = default) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerReactivationIsScopedToDialogLifetime(bool suppress)
    {
        var saved = await TestApp.Session.Dispatch<bool>(async () =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var platform = owner.PlatformImpl!;
                var callback = platform.GetType().GetProperty("GotInputWhenDisabled")!;
                var original = Assert.IsType<Action>(callback.GetValue(platform));
                var dialog = new Window();
                var result = ModalDialog.ShowAsync(dialog, owner, suppress);
                Assert.True(dialog.IsDialog);
                Assert.Same(suppress ? null : original, callback.GetValue(platform));
                dialog.Close(true);
                var accepted = await result;
                Assert.Same(original, callback.GetValue(platform));
                return accepted;
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
        Assert.True(saved);
    }
}
