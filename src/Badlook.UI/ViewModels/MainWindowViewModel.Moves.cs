using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace Badlook.UI.ViewModels;

// Archive, delete and move: the message leaves the list at once, the server follows
public partial class MainWindowViewModel
{
    private MailMoveService? _moveService;
    private MessageListItemViewModel? _deleteCandidate;
    private bool _isConfirmingPermanentDelete;
    private ICommand? _archiveCommand;
    private ICommand? _deleteCommand;
    private ICommand? _moveToCommand;
    private ICommand? _confirmPermanentDeleteCommand;
    private ICommand? _cancelPermanentDeleteCommand;

    /// <summary>
    /// Archives the given message, or the selected one.
    /// </summary>
    public ICommand ArchiveCommand => _archiveCommand ??= new AsyncRelayCommand<MessageListItemViewModel?>(
        message => ArchiveAsync(message ?? SelectedMessage));

    /// <summary>
    /// Moves the given (or selected) message to Trash; in Trash, asks before deleting it for good.
    /// </summary>
    public ICommand DeleteCommand => _deleteCommand ??= new AsyncRelayCommand<MessageListItemViewModel?>(
        message => DeleteAsync(message ?? SelectedMessage));

    public ICommand MoveToCommand => _moveToCommand ??= new AsyncRelayCommand<MoveTargetViewModel?>(MoveSelectedAsync);

    public ICommand ConfirmPermanentDeleteCommand => _confirmPermanentDeleteCommand ??= new AsyncRelayCommand(async () =>
    {
        var candidate = _deleteCandidate;
        IsConfirmingPermanentDelete = false;
        if (candidate != null && ReferenceEquals(candidate, SelectedMessage))
            await DeleteAsync(candidate, confirmed: true);
    });

    public ICommand CancelPermanentDeleteCommand => _cancelPermanentDeleteCommand ??= new RelayCommand(() => IsConfirmingPermanentDelete = false);

    /// <summary>
    /// Folders the selected message can be moved to (its account's, except the one it is in).
    /// </summary>
    public ObservableCollection<MoveTargetViewModel> MoveTargets { get; } = [];

    public bool CanMoveSelected => _moveService != null && SelectedMessage is { IsLocalDraft: false };

    public bool CanArchiveSelected => CanMoveSelected && FolderRoleOf(SelectedMessage) != MailFolderRole.Archive;

    public bool SelectedIsInTrash => FolderRoleOf(SelectedMessage) == MailFolderRole.Trash;

    public string DeleteToolTip => SelectedIsInTrash ? "Delete for good" : "Move to Trash (Delete)";

    public bool IsConfirmingPermanentDelete
    {
        get => _isConfirmingPermanentDelete;
        private set
        {
            if (!value) _deleteCandidate = null;
            SetProperty(ref _isConfirmingPermanentDelete, value);
        }
    }

    /// <summary>
    /// Called when the selection changes: refreshes what the toolbar offers.
    /// </summary>
    private void UpdateMoveTargets()
    {
        IsConfirmingPermanentDelete = false;
        MoveTargets.Clear();

        if (SelectedMessage is { IsLocalDraft: false } message)
        {
            var folderId = FolderIdOf(message);
            foreach (var folder in Folders.Where(folder =>
                         folder.Kind == SidebarItemKind.Folder && folder.AccountId == message.AccountId && folder.Id != folderId))
            {
                MoveTargets.Add(new MoveTargetViewModel(folder.Id, folder.Name, folder.IconKind));
            }
        }

        OnPropertyChanged(nameof(CanMoveSelected));
        OnPropertyChanged(nameof(CanArchiveSelected));
        OnPropertyChanged(nameof(SelectedIsInTrash));
        OnPropertyChanged(nameof(DeleteToolTip));
    }

    private async Task ArchiveAsync(MessageListItemViewModel? message)
    {
        if (message is not { IsLocalDraft: false } || _moveService is not { } service)
            return;

        await ApplyMoveAsync(message, () => service.ArchiveAsync(message.Id), "Archived");
    }

    private async Task DeleteAsync(MessageListItemViewModel? message, bool confirmed = false)
    {
        if (message == null)
            return;

        // A draft listed from this computer is discarded like from its composer
        if (message.IsLocalDraft)
        {
            if (_draftService is { } drafts && message.DraftId is { } draftId)
            {
                if (!await RunDraftStoreAsync(() => Task.Run(() => drafts.DiscardAsync(draftId))))
                {
                    StatusText = "Could not delete the draft. Check local storage and try again.";
                    return;
                }

                RemoveFromList(message);
                StatusText = "Draft deleted";
                // A copy it may have on the server goes now rather than at the next sync
                _ = PushDraftAsync(draftId, message.AccountId);
            }

            return;
        }

        if (_moveService is not { } service)
            return;

        // Deleting from Trash can't be undone, so it asks first (in the reader, for the selected message)
        if (FolderRoleOf(message) == MailFolderRole.Trash && !confirmed)
        {
            SelectedMessage = message;
            _deleteCandidate = message;
            IsConfirmingPermanentDelete = true;
            return;
        }

        var location = new MessageLocation(message.Id, message.AccountId, message.FolderId, message.ImapUid, message.UidValidity);
        if (confirmed)
            await ApplyMoveAsync(message, () => service.DeletePermanentlyAsync(location), "Permanent deletion queued");
        else
            await ApplyMoveAsync(message, () => service.MoveToTrashAsync(location), "Moved to Trash");
    }

    private async Task MoveSelectedAsync(MoveTargetViewModel? target)
    {
        if (target == null || SelectedMessage is not { IsLocalDraft: false } message || _moveService is not { } service)
            return;

        await ApplyMoveAsync(message, () => service.MoveAsync(message.Id, target.FolderId), $"Moved to {target.Name}");
    }

    /// <summary>
    /// Queues the move locally, takes the message out of the list, then lets the server catch up.
    /// </summary>
    private async Task ApplyMoveAsync(MessageListItemViewModel message, Func<Task> queue, string doneText)
    {
        try
        {
            await TrackLocalWrite(Task.Run(queue));
        }
        catch (InvalidOperationException ex)
        {
            StatusText = ex.Message;
            return;
        }

        RemoveFromList(message);
        StatusText = doneText;
        await RefreshCountsAsync();
        _ = PushMoveAsync(message.Id);
    }

    private async Task PushMoveAsync(Guid messageId)
    {
        if (_moveService is not { } service)
            return;

        // Reload once the server has it: the message shows up in its new folder (and a new Archive folder in the sidebar)
        if (await Task.Run(() => service.TryPushAsync(messageId)))
        {
            await ReloadAsync();
        }
        else
            StatusText = "Move waiting to sync. See pending changes.";
    }

    private void RemoveFromList(MessageListItemViewModel message)
    {
        var index = Messages.IndexOf(message);
        if (index < 0)
            return;

        Messages.RemoveAt(index);
        // The next message takes its place, like in other mail programs
        SelectedMessage = Messages.Count == 0 ? null : Messages[Math.Min(index, Messages.Count - 1)];
    }

    private Guid? FolderIdOf(MessageListItemViewModel message)
    {
        return message.FolderId != Guid.Empty ? message.FolderId : null;
    }

    private MailFolderRole FolderRoleOf(MessageListItemViewModel? message)
    {
        if (message == null || FolderIdOf(message) is not { } folderId)
            return MailFolderRole.Unknown;

        return Folders.FirstOrDefault(folder => folder.Kind == SidebarItemKind.Folder && folder.Id == folderId)?.Role
               ?? MailFolderRole.Unknown;
    }
}

/// <summary>
/// A folder in the "Move to" menu.
/// </summary>
public sealed record MoveTargetViewModel(Guid FolderId, string Name, MaterialIconKind IconKind);
