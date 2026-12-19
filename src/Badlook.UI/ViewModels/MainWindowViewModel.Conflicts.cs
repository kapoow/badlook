using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Badlook.Core.Mail;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

public partial class MainWindowViewModel
{
    private IReadOnlyList<SyncConflict> _conflicts = [];
    public bool HasConflicts => _conflicts.Count > 0;
    public string ConflictLabel => $"Review changes ({_conflicts.Count})";

    public string ConflictDescription
    {
        get
        {
            if (_conflicts.FirstOrDefault() is not { } item)
                return "All changes reviewed.";
            var actions = new List<string>();
            if (item.Flag == MessageFlagKind.Seen)
                actions.Add(item.Value == true ? "Mark as read" : "Mark as unread");
            if (item.Flag == MessageFlagKind.Flagged)
                actions.Add(item.Value == true ? "Flag" : "Remove flag");
            if (item.Move != null)
                actions.Add(item.Move == MessageMoveKind.DeletePermanently
                    ? "Delete permanently" : $"Move to {item.Target ?? item.Role?.ToString()}");
            return $"{GetAccountName(item.AccountId)} / {item.Folder}\n{item.Subject}\n{string.Join(", ", actions)}";
        }
    }

    private void SetConflicts(IReadOnlyList<SyncConflict> items)
    {
        _conflicts = items;
        OnPropertyChanged(nameof(HasConflicts));
        OnPropertyChanged(nameof(ConflictLabel));
        OnPropertyChanged(nameof(ConflictDescription));
    }

    [RelayCommand]
    private async Task DismissConflictAsync()
    {
        if (_messageRepository == null || _conflicts.FirstOrDefault() is not { } item)
            return;
        try
        {
            await _messageRepository.DismissConflictAsync(item.Id);
            SetConflicts(_conflicts.Where(c => c.Id != item.Id).ToArray());
        }
        catch (Exception)
        {
            StatusText = "Could not dismiss this notice.";
        }
    }
}
