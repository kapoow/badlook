using System;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Views;

public partial class MainWindow
{
    private void MailKeyDown(object? sender, KeyEventArgs e)
    {
        if (SettingsHost.IsVisible)
        {
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None &&
                e.Source is not ComboBox { IsDropDownOpen: true })
            {
                e.Handled = true;
                CloseSettings(false);
            }
            return;
        }

        if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            SettingsButton_Click(this, e);
            return;
        }

        var controlFind = e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F;
        if (DataContext is not MainWindowViewModel vm || vm.HasExpandedComposer ||
            (!controlFind && e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) ||
            e.Source is Visual source && (source.FindAncestorOfType<TextBox>(includeSelf: true) != null ||
                                        source.FindAncestorOfType<ComposerView>(includeSelf: true) != null ||
                                        source.FindAncestorOfType<ComboBox>(includeSelf: true) != null))
            return;

        // Native editors can own the keyboard while Avalonia still points at the list.
        if (vm.Composers.Count > 0 && ComposerArea.GetVisualDescendants().OfType<Editor.HtmlEditor>().Any(editor => editor.HasNativeFocus))
            return;

        // Use the typed symbol for punctuation so Shift+7 works as / on Swedish keyboards.
        if (e.KeySymbol == "?")
        {
            e.Handled = true;
            Shortcuts_Click(this, e);
            return;
        }

        if (vm.ShowWelcome)
            return;

        var message = vm.SelectedMessage;
        var plain = e.KeyModifiers == KeyModifiers.None;
        var key = plain ? e.Key : Key.None;
        if (e.KeySymbol == "/" || controlFind)
        {
            e.Handled = true;
            FindBox.Focus();
            FindBox.SelectAll();
            return;
        }

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (vm.IsConfirmingPermanentDelete)
                vm.CancelPermanentDeleteCommand.Execute(null);
            else if (vm.IsConfirmingUnsubscribe)
                vm.CancelUnsubscribeCommand.Execute(null);
            else
                BackToList();
            return;
        }

        if (key is Key.J or Key.K)
        {
            e.Handled = true;
            var index = MessageList.SelectedIndex;
            SelectRow(index < 0 ? 0 : index + (key == Key.J ? 1 : -1));
            return;
        }

        object? parameter = key == Key.U ? message : null;
        ICommand? command = key switch
        {
            Key.C => vm.NewMessageCommand,
            Key.R when message is { IsDraft: false } => vm.ReplyCommand,
            Key.A when message is { IsDraft: false } => vm.ReplyAllCommand,
            Key.F when message is { IsDraft: false } => vm.ForwardCommand,
            Key.E when vm.CanArchiveSelected && message is { IsDraft: false } => vm.ArchiveCommand,
            Key.U when message is { IsLocalDraft: false } => message.IsRead ? vm.MarkAsUnreadCommand : vm.MarkAsReadCommand,
            _ when message != null && (key == Key.Delete || e.KeySymbol == "#") => vm.DeleteCommand,
            _ => null
        };
        if (command?.CanExecute(parameter) == true)
        {
            e.Handled = true;
            command.Execute(parameter);
        }
    }

    private void BackToList()
    {
        if (DataContext is MainWindowViewModel vm)
            vm.ClearSearch();
        FindBox.Clear();
        NoMatch.IsVisible = false;
        if (MessageList.SelectedIndex < 0 || MessageList.ContainerFromIndex(MessageList.SelectedIndex)?.Focus() != true)
            AppMenu.Focus();
    }

    private void SelectRow(int index)
    {
        if (index < 0 || index >= MessageList.ItemCount)
            return;

        MessageList.SelectedIndex = index;
        MessageList.ScrollIntoView(index);
    }

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            BackToList();
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Search_Click(sender, e);
        }
        if (e.Key == Key.F3)
        {
            e.Handled = true;
            FindNext(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        }
    }

    private void FindBox_TextChanged(object? sender, TextChangedEventArgs e) => NoMatch.IsVisible = false;

    private void ClearSearch_Click(object? sender, RoutedEventArgs e) => BackToList();

    private async void Search_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        FindBox.Focus();
        await vm.SearchAsync();
        if (vm.ShowingSearch && MessageList.ItemCount > 0)
            MessageList.ScrollIntoView(0);
    }

    private void Filter_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string filter }) return;
        var prefix = (FindBox.Text ?? "").Trim();
        var date = filter is "after:" or "before:" or "on:";
        FindBox.Text = (prefix.Length == 0 ? "" : prefix + " ") + filter +
                       (date ? DateTime.Today.ToString("yyyy-MM-dd") : "");
        FindBox.Focus();
        FindBox.CaretIndex = FindBox.Text.Length;
        if (date)
        {
            FindBox.SelectionStart = FindBox.Text.Length - 10;
            FindBox.SelectionEnd = FindBox.Text.Length;
        }
    }

    private async void PreviousPage_Click(object? sender, RoutedEventArgs e) => await ChangePageAsync(false);
    private async void NextPage_Click(object? sender, RoutedEventArgs e) => await ChangePageAsync(true);

    private async System.Threading.Tasks.Task ChangePageAsync(bool next)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        await vm.ChangeSearchPageAsync(next);
        if (MessageList.ItemCount > 0)
            MessageList.ScrollIntoView(0);
    }

    private void FindNext(int direction)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        NoMatch.IsVisible = false;
        var term = FindBox.Text?.Trim();
        if (string.IsNullOrEmpty(term))
            return;

        var count = vm.Messages.Count;
        var start = MessageList.SelectedIndex < 0 && direction < 0 ? 0 : MessageList.SelectedIndex;
        for (var step = 1; step <= count; step++)
        {
            var index = (start + direction * step + count * 2) % count;
            var item = vm.Messages[index];
            if (Matches(item.ListSender) || Matches(item.SenderAddress) || Matches(item.Subject) || Matches(item.PreviewText))
            {
                SelectRow(index);
                return;
            }
        }
        NoMatch.IsVisible = true;

        bool Matches(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private async void Shortcuts_Click(object? sender, RoutedEventArgs e)
    {
        var help = new Window
        {
            Title = "Keyboard shortcuts",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            Content = new TextBlock
            {
                Margin = new Thickness(24),
                LineHeight = 26,
                Text = """
                    J / K      Next / previous message
                    / or Ctrl+F   Focus search · Enter searches all synced mail
                    F3          Find in current list (Shift+F3 for previous)
                    Esc        Close search and return to the folder

                    from:alex  to:team  cc:name  bcc:name  account:work
                    subject:"team trip"  body:hotel  in:sent  -in:trash
                    is:unread  is:read  is:starred  is:draft  has:attachment
                    filename:pdf  after:2026-01-01  before:2026-02-01
                    from:me  newer_than:7d  older_than:3m  on:2026-02-10
                    Combine terms with spaces. Use - to exclude a term.

                    C            Compose
                    R / A      Reply / reply all
                    F             Forward
                    U            Toggle read
                    E             Archive
                    # / Del   Delete

                    Ctrl+,            Settings
                    Ctrl+Enter    Send draft
                    Esc                Back to list, cancel or shrink draft
                    ?                    Keyboard shortcuts
                    """
            }
        };
        help.KeyDown += (_, key) =>
        {
            if (key.Key == Key.Escape || key.KeySymbol == "?")
                help.Close();
        };
        await help.ShowModalAsync(this);
    }
}
