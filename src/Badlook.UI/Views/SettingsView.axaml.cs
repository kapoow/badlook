using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Badlook.Core.Accounts;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Views;

public partial class SettingsView : UserControl
{
    public event Action<bool>? Finished;

    public SettingsView()
    {
        InitializeComponent();
        Sections.SelectionChanged += (_, _) => UpdateSections();
        DataContextChanged += (_, _) => UpdateSections();
    }

    private void UpdateSections()
    {
        var section = Sections.SelectedIndex;
        AccountsSection.IsVisible = section is 0 or 1 && DataContext is SettingsViewModel { CanManageAccounts: true };
        ComposingSection.IsVisible = section is 0 or 2;
        SyncSection.IsVisible = section is 0 or 3;
        Preferences.ScrollToHome();
    }

    private async void AddAccount_Click(object? sender, RoutedEventArgs e)
    {
        await EditAccountAsync(null);
    }

    private async void EditAccount_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AccountRowViewModel row)
        {
            await EditAccountAsync(row.Account);
        }
    }

    private async System.Threading.Tasks.Task EditAccountAsync(MailAccount? account)
    {
        if (DataContext is not SettingsViewModel settings || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var saved = await new AccountWindow { DataContext = settings.CreateAccountEditor(account) }.ShowModalAsync(owner);
        if (saved)
        {
            settings.MarkAccountsChanged();
            await settings.ReloadAccountsAsync();
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e) => Finished?.Invoke(true);

    private void Back_Click(object? sender, RoutedEventArgs e) => Finished?.Invoke(false);
}
