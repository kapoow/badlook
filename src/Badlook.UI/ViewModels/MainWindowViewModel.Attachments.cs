using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Badlook.Sync;

namespace Badlook.UI.ViewModels;

// Attachments of the message being read: listed, opened with the default app, or saved
public partial class MainWindowViewModel
{
    private MailAttachmentService? _attachmentService;
    private int _attachmentLoadVersion;
    private string? _attachmentStatus;

    public ObservableCollection<AttachmentItemViewModel> SelectedAttachments { get; } = [];

    public bool HasSelectedAttachments => SelectedAttachments.Count > 0;

    /// <summary>
    /// "Loading attachments..." or why they couldn't be loaded; null when there is nothing to say.
    /// </summary>
    public string? AttachmentStatus
    {
        get => _attachmentStatus;
        private set
        {
            if (SetProperty(ref _attachmentStatus, value))
            {
                OnPropertyChanged(nameof(HasAttachmentStatus));
            }
        }
    }

    public bool HasAttachmentStatus => !string.IsNullOrEmpty(AttachmentStatus);

    /// <summary>
    /// Shows a short message in the top bar, e.g. when a view action fails.
    /// </summary>
    public void ReportStatus(string message) => StatusText = message;

    private async Task LoadSelectedAttachmentsAsync(MessageListItemViewModel? message)
    {
        // Selection can change quickly; only the latest load is shown
        var version = ++_attachmentLoadVersion;
        SelectedAttachments.Clear();
        OnPropertyChanged(nameof(HasSelectedAttachments));
        AttachmentStatus = null;

        if (message is not { HasAttachments: true } || _attachmentService is not { } service)
            return;

        AttachmentStatus = "Loading attachments...";
        try
        {
            var items = message.IsLocalDraft && _draftService is { } drafts
                ? (await Task.Run(() => drafts.ListAttachmentsAsync(message.Id)))
                    .Select(attachment => new AttachmentItemViewModel(attachment.Id, attachment.FileName, attachment.ContentType, attachment.Size, attachment.Content))
                    .ToList()
                : (await Task.Run(() => service.GetAttachmentsAsync(message.Id)))
                    .Select(attachment => new AttachmentItemViewModel(attachment.Id, attachment.FileName, attachment.ContentType, attachment.Size))
                    .ToList();

            if (version != _attachmentLoadVersion)
                return;

            foreach (var item in items)
            {
                SelectedAttachments.Add(item);
            }

            OnPropertyChanged(nameof(HasSelectedAttachments));
            AttachmentStatus = items.Count == 0 ? "The attachments could not be found." : null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load attachments: {ex.GetType().Name}");
            if (version == _attachmentLoadVersion)
            {
                AttachmentStatus = "Attachments can't be loaded while offline.";
            }
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task DownloadMessageAsync()
    {
        if (SelectedMessage is not { CanDownload: true } item || _attachmentService is not { } service)
            return;

        StatusText = "Downloading message...";
        try
        {
            var loaded = await Task.Run(() => service.DownloadDeferredAsync(item.Id));
            if (loaded != null)
            {
                ReplaceMessage(item.Id, current => ToMessageListItem(loaded, current.ShowAccount, current.IsDraft)
                    with { Location = current.Location, IsRead = current.IsRead, IsFlagged = current.IsFlagged });
                if (SelectedMessage?.Id == item.Id)
                    UpdateReaderNotices();
                StatusText = "Message downloaded.";
                return;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Message download failed ({ex.GetType().Name}).");
        }
        StatusText = "Unable to download this message. Check the original on the mail server.";
    }

    public async Task<byte[]> GetAttachmentContentAsync(AttachmentItemViewModel attachment)
    {
        if (attachment.Content != null)
            return attachment.Content;

        var service = _attachmentService ?? throw new InvalidOperationException("Attachments are not available.");
        return await Task.Run(() => service.GetContentAsync(attachment.Id));
    }

    /// <summary>
    /// Opens the attachment with the system's default app, from a copy in the temp folder.
    /// Program files are never opened from here.
    /// </summary>
    public async Task OpenAttachmentAsync(AttachmentItemViewModel attachment)
    {
        if (!attachment.CanOpen)
        {
            StatusText = "Use Save As for this type of attachment.";
            return;
        }

        try
        {
            var content = await GetAttachmentContentAsync(attachment);

            if (!AttachmentFiles.MatchesContent(attachment.FileName, content))
            {
                StatusText = "Unexpected file contents. Use Save As if you trust the sender.";
                return;
            }

            var directory = Directory.CreateTempSubdirectory("badlook-");
            var path = Path.Combine(directory.FullName, "attachment" + Path.GetExtension(attachment.FileName));
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    File.Delete(path);
                    directory.Delete();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };
            await File.WriteAllBytesAsync(path, content);
            if (OperatingSystem.IsWindows())
                await AttachmentFiles.MarkDownloadedAsync(path);

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to open attachment: {ex.GetType().Name}");
            StatusText = $"Could not open {attachment.FileName}. Try saving it instead.";
        }
    }
}
