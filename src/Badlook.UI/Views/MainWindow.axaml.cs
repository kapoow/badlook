using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, MailKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        // Unsubscribe pages open in the browser, which only the window can reach
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.OpenUri = async uri => await Launcher.LaunchUriAsync(uri);
        }
    }

    private async void SyncHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.SyncNowAsync(includeHistory: true);
    }

    private async void Queue_Opened(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.LoadQueueAsync();
    }

    private async void SyncButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.SyncNowAsync();
        }
    }

    private async void AttachmentOpen_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel && (sender as Control)?.DataContext is AttachmentItemViewModel attachment)
        {
            if (attachment.CanOpen)
                await viewModel.OpenAttachmentAsync(attachment);
            else
                AttachmentSave_Click(sender, e);
        }
    }

    private async void AttachmentSave_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || (sender as Control)?.DataContext is not AttachmentItemViewModel attachment)
            return;

        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save attachment",
                SuggestedFileName = AttachmentFiles.SafeFileName(attachment.FileName),
                ShowOverwritePrompt = true,
            });
            if (file == null)
                return;

            var content = await viewModel.GetAttachmentContentAsync(attachment);
            await using (var stream = await file.OpenWriteAsync())
            {
                stream.SetLength(0);
                await stream.WriteAsync(content);
            }
            if (OperatingSystem.IsWindows() && file.TryGetLocalPath() is { } path)
            {
                try
                {
                    await AttachmentFiles.MarkDownloadedAsync(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    viewModel.ReportStatus("Saved, but Windows could not mark this file as downloaded.");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save attachment: {ex.GetType().Name}");
            viewModel.ReportStatus($"Could not save {attachment.FileName}");
        }
    }

    private void ComposerArea_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.SetComposerArea(e.NewSize.Width, e.NewSize.Height);
        }
    }

    private async void SettingsButton_Click(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();

    public async Task OpenSettingsAsync()
    {
        if (SettingsHost.IsVisible || DataContext is not MainWindowViewModel { CanOpenSettings: true } viewModel)
            return;

        var settings = viewModel.CreateSettingsViewModel();
        var page = new SettingsView { DataContext = settings };
        page.Finished += CloseSettings;
        Mailbox.IsVisible = false;
        SettingsHost.Content = page;
        SettingsHost.IsVisible = true;
        page.FindControl<Button>("BackButton")?.Focus();
        await settings.ReloadAccountsAsync();
    }

    private async void CloseSettings(bool saved)
    {
        if (SettingsHost.Content is not SettingsView { DataContext: SettingsViewModel settings } page ||
            DataContext is not MainWindowViewModel viewModel || settings.AccountRows.Any(row => row.IsRemoving))
            return;

        page.Finished -= CloseSettings;
        SettingsHost.IsVisible = false;
        SettingsHost.Content = null;
        Mailbox.IsVisible = true;
        AppMenu.Focus();

        if (saved)
        {
            await viewModel.ApplySettingsAsync(settings);
        }

        // Account changes are saved right away, even when leaving with Back
        if (settings.AccountsChanged)
        {
            await viewModel.OnAccountsChangedAsync();
        }
    }

    private async void AddFirstAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CanManageAccounts: true } viewModel)
            return;

        var saved = await new AccountWindow { DataContext = viewModel.CreateAccountEditor(null) }.ShowModalAsync(this);
        if (saved)
        {
            await viewModel.OnAccountsChangedAsync();
        }
    }
}