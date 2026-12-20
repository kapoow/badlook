using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Badlook.Core.Mail;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

public partial class MainWindowViewModel
{
    public IReadOnlyList<PendingChangeRow> PendingRows { get; private set; } = [];
    public string QueueStatus { get; private set; } = "";
    public bool QueueBusy { get; private set; }

    public Task LoadQueueAsync() => UpdateQueueAsync(null);

    private async Task UpdateQueueAsync(Func<Task<bool>>? action)
    {
        if (QueueBusy || _folderRepository == null)
            return;
        QueueBusy = true;
        OnPropertyChanged(nameof(QueueBusy));
        QueueStatus = "Checking pending changes...";
        OnPropertyChanged(nameof(QueueStatus));
        try
        {
            var unsuccessful = action != null && !await action();
            if (action != null)
                await ReloadAsync();

            var rows = new List<PendingChangeRow>();
            foreach (var account in _accounts)
            {
                var folders = await _folderRepository.ListByAccountAsync(account.Id);
                var names = folders.ToDictionary(f => f.Id, f => f.Role == MailFolderRole.Unknown ? f.FullName : GetFolderDisplayName(f));
                string Name(Guid id) => names.GetValueOrDefault(id, "Unknown folder");
                string Source(Guid id) => $"{account.EmailAddress.Address} / {Name(id)}";
                if (_moveService is { } moves)
                {
                    foreach (var move in await moves.ListPendingAsync(account.Id))
                    {
                        var permanent = move.Kind == MessageMoveKind.DeletePermanently;
                        var target = move.TargetFolderId is { } id ? Name(id) : move.TargetRole.ToString();
                        var targets = folders.Where(f => !permanent && !f.IsMissing && f.Id != move.FolderId && f.Id != move.TargetFolderId)
                            .Select(f => new QueueTarget(f, Name(f.Id))).ToList();
                        rows.Add(new PendingChangeRow(move.Subject, Source(move.FolderId),
                            permanent ? "Delete permanently" : $"Move to {target}", move.Attempts, move.LastError,
                            () => UpdateQueueAsync(() => moves.RetryAsync(move)), targets,
                            folder => UpdateQueueAsync(() => moves.ReviseAsync(move, folder))));
                    }
                }
                if (_flagService is { } flags)
                {
                    foreach (var flag in await flags.ListPendingAsync(account.Id))
                    {
                        var description = flag.Flag == MessageFlagKind.Seen
                            ? flag.Value ? "Mark read" : "Mark unread"
                            : flag.Value ? "Flag" : "Remove flag";
                        rows.Add(new PendingChangeRow(flag.Subject, Source(flag.FolderId), description, flag.Attempts, flag.LastError,
                            () => UpdateQueueAsync(() => flags.TryPushAsync(flag.MessageId, flag.Flag)), [], null));
                    }
                }
            }
            PendingRows = rows;
            QueueStatus = unsuccessful ? "Could not apply the change. Check the refreshed list."
                : rows.Count == 0 ? "No pending moves or flags." : $"Pending moves and flags ({rows.Count})";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Queue refresh failed ({ex.GetType().Name})");
            PendingRows = [];
            QueueStatus = "Could not refresh changes. Reopen to try again.";
        }
        finally
        {
            QueueBusy = false;
            OnPropertyChanged(nameof(PendingRows));
            OnPropertyChanged(nameof(QueueStatus));
            OnPropertyChanged(nameof(QueueBusy));
        }
    }
}

public sealed record QueueTarget(MailFolder Folder, string Name);

public sealed class PendingChangeRow : ViewModelBase
{
    public string Subject { get; }
    public string Source { get; }
    public string Details { get; }
    public IReadOnlyList<QueueTarget> Targets { get; }
    public bool CanRetarget => Targets.Count > 0;
    public bool CanCancel => Cancel != null;
    public IAsyncRelayCommand Retry { get; }
    public IAsyncRelayCommand? Cancel { get; }
    public IAsyncRelayCommand Retarget { get; }
    private QueueTarget? _selected;

    public QueueTarget? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
                Retarget.NotifyCanExecuteChanged();
        }
    }

    public PendingChangeRow(string subject, string source, string action, int attempts, string? error,
        Func<Task> retry, IReadOnlyList<QueueTarget> targets, Func<MailFolder?, Task>? revise)
    {
        Subject = string.IsNullOrWhiteSpace(subject) ? "(No subject)" : subject;
        Source = source;
        var state = attempts >= PendingPushResult.AttemptLimit ? "Paused" : "Waiting";
        var reason = error switch
        {
            "MissingLogin" => "Check account credentials",
            "HostNotFound" => "Server not found",
            "SecurityFailed" => "Secure connection failed",
            "AuthenticationFailed" => "Sign-in failed",
            "CredentialStoreUnavailableException" => "Credential store unavailable",
            "ConnectionFailed" or "IOException" or "SocketException" => "Connection failed",
            "InvalidOperationException" => "Check the folder settings",
            null => "Awaiting sync",
            _ => "Sync failed",
        };
        var count = attempts == 1 ? "1 failed attempt" : $"{attempts} failed attempts";
        Details = attempts == 0 ? $"{action} - {reason}" : $"{action} - {state} ({count}) - {reason}";
        Targets = targets;
        Retry = new AsyncRelayCommand(retry);
        Cancel = revise == null ? null : new AsyncRelayCommand(() => revise(null));
        Retarget = new AsyncRelayCommand(() => revise!(Selected!.Folder), () => Selected != null && revise != null);
    }
}
