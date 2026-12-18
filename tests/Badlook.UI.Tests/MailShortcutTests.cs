using Badlook.Core.Settings;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

[Collection("Headless")]
public sealed class MailShortcutTests
{
    [Fact]
    public async Task NavigateAndFindWithoutRunningShortcutsWhileTyping()
    {
        await TestApp.Session.Dispatch(() =>
        {
            var vm = new MainWindowViewModel();
            var data = MainWindowData.CreateDesignData();
            var first = data.Messages.Single();
            var second = first with { Id = Guid.NewGuid(), Subject = "Meeting" };
            vm.ApplyLoadedData(data with { Messages = [first, second] });
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                void Press(PhysicalKey key) => window.KeyPressQwerty(key, RawInputModifiers.None);
                Press(PhysicalKey.J);
                Press(PhysicalKey.J);
                Assert.Equal(second.Id, vm.SelectedMessage?.Id);
                Press(PhysicalKey.K);
                Assert.Equal(first.Id, vm.SelectedMessage?.Id);

                window.KeyPress(Key.D7, RawInputModifiers.Shift, PhysicalKey.Digit7, "/");
                var find = window.FindControl<TextBox>("FindBox")!;
                Assert.True(find.IsFocused);
                Press(PhysicalKey.J);
                Press(PhysicalKey.C);
                Assert.Empty(vm.Composers);
                Assert.Equal(first.Id, vm.SelectedMessage?.Id);
                find.Text = "meeting";
                Press(PhysicalKey.F3);
                Assert.Equal(second.Id, vm.SelectedMessage?.Id);
                Press(PhysicalKey.Escape);
                Assert.True(find.IsVisible);
                Assert.True(string.IsNullOrEmpty(find.Text));
                Assert.False(find.IsFocused);
                window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
                Assert.True(find.IsFocused);
                find.Text = "missing search term";
                Press(PhysicalKey.F3);
                Assert.True(window.FindControl<TextBlock>("NoMatch")!.IsVisible);
                Press(PhysicalKey.Escape);
                Press(PhysicalKey.K);
                Assert.Equal(first.Id, vm.SelectedMessage?.Id);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InlineSettingsIsolateMailShortcutsAndKeepDrafts()
    {
        await TestApp.Session.Dispatch(() =>
        {
            var vm = new MainWindowViewModel();
            vm.ApplyLoadedData(MainWindowData.CreateDesignData() with { SettingsStore = new TestStore() });
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                vm.NewMessageCommand.Execute(null);
                var draft = Assert.Single(vm.Composers);
                window.KeyPressQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
                var host = window.FindControl<ContentControl>("SettingsHost")!;
                var page = Assert.IsType<SettingsView>(host.Content);
                Assert.False(window.FindControl<Panel>("Mailbox")!.IsVisible);
                page.FindControl<ListBox>("Sections")!.SelectedIndex = 3;
                Assert.False(page.FindControl<StackPanel>("ComposingSection")!.IsVisible);
                Assert.True(page.FindControl<StackPanel>("SyncSection")!.IsVisible);
                window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.Null(host.Content);
                Assert.True(window.FindControl<Panel>("Mailbox")!.IsVisible);
                Assert.Same(draft, Assert.Single(vm.Composers));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private sealed class TestStore : IAppSettingsStore
    {
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppSettings());
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
