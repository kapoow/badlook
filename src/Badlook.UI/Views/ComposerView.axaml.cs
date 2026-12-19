using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Badlook.Core.Mail;
using Badlook.UI.ViewModels;
using Badlook.UI.Views.Editor;

namespace Badlook.UI.Views;

/// <summary>
/// One floating draft: a title bar plus the compose form. Used both in the bottom strip
/// and for the expanded draft.
/// </summary>
public partial class ComposerView : UserControl
{
    public ComposerView()
    {
        InitializeComponent();

        // Clicking or typing anywhere in a draft makes it the active one
        AddHandler(PointerPressedEvent, (_, _) => Composer?.Activate(), RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, _) => Composer?.Activate(), RoutingStrategies.Bubble);

        // Clicks and keys in the editor stay in its web view, so it reports them itself
        BodyEditor.EditorFocused += (_, _) => Composer?.Activate();
        BodyEditor.SendRequested += (_, _) => Composer?.SendCommand.Execute(null);
        BodyEditor.EscapePressed += (_, _) => Composer?.CollapseCommand.Execute(null);
        BodyEditor.FormatChanged += (_, format) => ShowFormat(format);
        BodyEditor.IsRichTextChanged += (_, _) => UpdateEditorVisibility();
    }

    /// <summary>
    /// This view shows the expanded draft (the strip has its own view of the same draft).
    /// </summary>
    public bool IsExpandedHost { get; set; }

    private ComposerViewModel? Composer => DataContext as ComposerViewModel;

    private ComposerViewModel? _subscribed;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_subscribed != null)
        {
            _subscribed.PropertyChanged -= Composer_PropertyChanged;
        }

        _subscribed = Composer;
        if (_subscribed != null)
        {
            _subscribed.PropertyChanged += Composer_PropertyChanged;
        }

        UpdateEditorVisibility();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateEditorVisibility();

        if (Composer is { } composer && IsShowingDraft(composer) && composer.TakeInitialFocus())
        {
            // After layout, so the field is visible and can take focus
            Dispatcher.UIThread.Post(() =>
            {
                if (composer.FocusBodyFirst)
                {
                    BodyEditor.FocusEditor();
                }
                else
                {
                    ToBox.Focus();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void Composer_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ComposerViewModel.ShowEditor) or nameof(ComposerViewModel.IsExpanded))
        {
            UpdateEditorVisibility();
        }
    }

    private bool IsShowingDraft(ComposerViewModel composer) => composer.IsExpanded == IsExpandedHost;

    /// <summary>
    /// Shows the editor only where the draft is on screen. The web view is a native window, so a
    /// hidden draft's editor must be hidden itself; it hands its last changes over when it is.
    /// </summary>
    private void UpdateEditorVisibility()
    {
        if (Composer is not { } composer)
            return;

        var show = composer.ShowEditor && IsShowingDraft(composer);
        BodyEditor.IsVisible = show;
        FormatBar.IsVisible = show && BodyEditor.IsRichText;
        if (show)
        {
            composer.FlushEditor = BodyEditor.FlushAsync;
        }
    }

    private async void Format_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string command })
        {
            await BodyEditor.RunCommandAsync(command);
        }
    }

    private void ShowFormat(EditorFormat format)
    {
        BoldButton.Classes.Set("on", format.Bold);
        ItalicButton.Classes.Set("on", format.Italic);
        UnderlineButton.Classes.Set("on", format.Underline);
        BulletsButton.Classes.Set("on", format.UnorderedList);
        NumbersButton.Classes.Set("on", format.OrderedList);
        LinkButton.Classes.Set("on", format.Link);
    }

    private async void LinkFlyout_Opening(object? sender, EventArgs e)
    {
        // The flyout has its own top level, so the editor misses its GotFocus event.
        BodyEditor.ReleaseEditorFocus();
        var current = await BodyEditor.GetLinkAtCursorAsync();
        LinkBox.Text = current;
        RemoveLinkButton.IsVisible = current.Length > 0;
        Dispatcher.UIThread.Post(() => LinkBox.Focus(), DispatcherPriority.Loaded);
    }

    private void LinkBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddLink_Click(sender, e);
        }
    }

    private async void AddLink_Click(object? sender, RoutedEventArgs e)
    {
        var url = NormalizeLink(LinkBox.Text);
        LinkButton.Flyout?.Hide();
        if (url != null)
        {
            await BodyEditor.MakeLinkAsync(url);
        }
    }

    private async void RemoveLink_Click(object? sender, RoutedEventArgs e)
    {
        LinkButton.Flyout?.Hide();
        await BodyEditor.RunCommandAsync("removeLink");
    }

    /// <summary>
    /// "example.com" becomes https://example.com and "anna@example.com" a mailto: link.
    /// </summary>
    private static string? NormalizeLink(string? text)
    {
        var url = text?.Trim();
        if (string.IsNullOrEmpty(url))
            return null;

        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https" or "mailto")
            return url;

        if (url.Contains('@') && !url.Contains('/') && EmailAddress.TryCreate(url, null, out _))
            return "mailto:" + url;

        return Uri.TryCreate("https://" + url, UriKind.Absolute, out var web) ? web.ToString() : null;
    }

    private async void AttachButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Composer is not { } composer || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach files",
                AllowMultiple = true,
            });

            if (files.Count > AttachmentFiles.DraftCountLimit - composer.Attachments.Count)
                throw new InvalidDataException();
            var remaining = AttachmentFiles.DraftLimit - composer.AttachmentBytes;
            var attachments = new List<AttachmentData>();
            foreach (var file in files)
            {
                // Copied in now, so the draft doesn't depend on the file staying where it is
                await using var stream = await file.OpenReadAsync();
                var content = await AttachmentFiles.ReadForDraftAsync(stream, remaining);
                remaining -= content.LongLength;
                attachments.Add(new AttachmentData(Guid.NewGuid(), file.Name, string.Empty, content));
            }

            if (composer.IsSending || Composer != composer) return;
            if (attachments.Count > AttachmentFiles.DraftCountLimit - composer.Attachments.Count ||
                AttachmentFiles.DraftLimit < composer.AttachmentBytes + attachments.Sum(a => a.Size))
                throw new InvalidDataException();
            composer.AddAttachments(attachments);
        }
        catch (InvalidDataException)
        {
            composer.Error = "Attachments are limited to 100 files and 40 MiB per draft.";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to attach files: {ex.GetType().Name}");
            composer.Error = "Could not read the file. Try again or pick another one.";
        }
    }

    private void Header_Tapped(object? sender, TappedEventArgs e)
    {
        // The header's own buttons handle their clicks
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) != null)
            return;

        Composer?.ToggleMinimizedCommand.Execute(null);
    }
}
