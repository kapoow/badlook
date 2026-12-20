using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Views;

/// <summary>
/// Add or edit an account. Closes with true once the account is saved.
/// </summary>
public partial class AccountWindow : Window
{
    public AccountWindow()
    {
        InitializeComponent();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(() => EmailBox.Focus(), DispatcherPriority.Loaded);

        if (DataContext is AccountEditorViewModel editor)
        {
            await editor.LoadAsync();
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (DataContext is AccountEditorViewModel { CanCancel: false })
            e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as AccountEditorViewModel)?.Cancel();
        base.OnClosed(e);
    }

    private async void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AccountEditorViewModel editor && await editor.SaveAsync())
        {
            Close(true);
        }
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
