using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using Badlook.Core.Accounts;
using Badlook.Core.Settings;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

/// <summary>
/// The Settings page. Edits a copy of the settings; nothing is saved until <see cref="ApplyTo"/>.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private static readonly int[] PresetSyncIntervals = [1, 5, 10, 15, 30, 60];

    private SenderModeOption _selectedSenderMode;
    private SenderAccountOption? _selectedFixedAccount;
    private SyncIntervalOption _selectedSyncInterval;
    private readonly MainWindowViewModel? _owner;

    /// <param name="owner">The main window, for managing accounts; null where accounts can't be managed.</param>
    public SettingsViewModel(AppSettings settings, IReadOnlyList<SenderAccountOption> accounts, MainWindowViewModel? owner = null)
    {
        _owner = owner;
        RetryCleanupCommand = new AsyncRelayCommand(async () =>
        {
            if (_owner?.AccountSetup is { } setup)
            {
                await setup.RetryCleanupAsync();
                await ReloadAccountsAsync();
            }
        });
        Accounts = accounts;

        SenderModes =
        [
            new(NewMessageSenderMode.SelectedMessage, "The selected message's account"),
            new(NewMessageSenderMode.LastUsed, "The account I last sent from"),
            new(NewMessageSenderMode.FixedAccount, "Always the same account"),
            new(NewMessageSenderMode.Ask, "Ask every time"),
        ];
        _selectedSenderMode = SenderModes.FirstOrDefault(mode => mode.Value == settings.NewMessageSender) ?? SenderModes[0];
        _selectedFixedAccount = accounts.FirstOrDefault(account =>
                                    string.Equals(account.Address, settings.NewMessageSenderAddress, System.StringComparison.OrdinalIgnoreCase))
                                ?? accounts.FirstOrDefault();

        // Keep a hand-edited value from settings.json selectable instead of silently changing it
        var minutes = PresetSyncIntervals.Append(settings.SyncIntervalMinutes).Where(value => value > 0).Distinct().Order();
        SyncIntervals =
        [
            .. minutes.Select(value => new SyncIntervalOption(value, value == 1 ? "Every minute" : $"Every {value} minutes")),
            new(0, "Only when I click Sync"),
        ];
        _selectedSyncInterval = SyncIntervals.First(option => option.Value == settings.SyncIntervalMinutes);
    }

    public IReadOnlyList<SenderModeOption> SenderModes { get; }

    public ObservableCollection<AccountRowViewModel> AccountRows { get; } = [];

    public bool CanManageAccounts => _owner?.CanManageAccounts == true;

    /// <summary>
    /// Accounts were added, edited or removed; the main window reloads when the page closes.
    /// </summary>
    public bool AccountsChanged { get; private set; }

    public AccountEditorViewModel CreateAccountEditor(MailAccount? existing) =>
        (_owner ?? throw new InvalidOperationException("Accounts can't be managed here.")).CreateAccountEditor(existing);

    public IAsyncRelayCommand RetryCleanupCommand { get; }
    public bool CleanupPending { get; private set; }

    public async Task ReloadAccountsAsync()
    {
        if (_owner == null)
            return;

        CleanupPending = _owner.AccountSetup != null && await _owner.AccountSetup.HasPendingCleanupAsync();
        OnPropertyChanged(nameof(CleanupPending));
        var rows = await _owner.ListAccountRowsAsync(RemoveAccountAsync);
        AccountRows.Clear();
        foreach (var row in rows)
        {
            AccountRows.Add(row);
        }
    }

    public void MarkAccountsChanged() => AccountsChanged = true;

    private async Task RemoveAccountAsync(AccountRowViewModel row)
    {
        await _owner!.RemoveAccountAsync(row.Account.Id);
        AccountsChanged = true;
        await ReloadAccountsAsync();
    }

    public IReadOnlyList<SenderAccountOption> Accounts { get; }

    public IReadOnlyList<SyncIntervalOption> SyncIntervals { get; }

    public SenderModeOption SelectedSenderMode
    {
        get => _selectedSenderMode;
        set
        {
            // Pickers can push null while their items change; keep the last real choice
            if (value is null)
                return;

            if (SetProperty(ref _selectedSenderMode, value))
            {
                OnPropertyChanged(nameof(ShowFixedAccount));
            }
        }
    }

    public bool ShowFixedAccount => SelectedSenderMode.Value == NewMessageSenderMode.FixedAccount;

    public SenderAccountOption? SelectedFixedAccount
    {
        get => _selectedFixedAccount;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _selectedFixedAccount, value);
            }
        }
    }

    public SyncIntervalOption SelectedSyncInterval
    {
        get => _selectedSyncInterval;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _selectedSyncInterval, value);
            }
        }
    }

    /// <summary>
    /// The edited preferences on top of <paramref name="current"/>, so values the app keeps
    /// in the same file (like the last used account) are not lost.
    /// </summary>
    public AppSettings ApplyTo(AppSettings current)
    {
        return current with
        {
            NewMessageSender = SelectedSenderMode.Value,
            NewMessageSenderAddress = SelectedSenderMode.Value == NewMessageSenderMode.FixedAccount
                ? SelectedFixedAccount?.Address
                : current.NewMessageSenderAddress,
            SyncIntervalMinutes = SelectedSyncInterval.Value,
        };
    }
}

public sealed record SenderModeOption(NewMessageSenderMode Value, string Display);

/// <param name="Value">Minutes between automatic syncs; 0 for manual only.</param>
public sealed record SyncIntervalOption(int Value, string Display);

/// <summary>
/// An account choice in Settings. Settings refer to accounts by address, not by database id.
/// </summary>
public sealed record SenderAccountOption(string Address, string Display, IBrush AccountBrush);

/// <summary>
/// An account in the Settings page. Removing asks first, in the row itself.
/// </summary>
public sealed class AccountRowViewModel : ViewModelBase
{
    private bool _isConfirmingRemove;
    private bool _isRemoving;
    private string? _removeError;
    private int? _draftCount;

    public AccountRowViewModel(MailAccount account, IBrush accountBrush, Func<Task<int>> countDraftsAtRisk, Func<AccountRowViewModel, Task> remove)
    {
        Account = account;
        AccountBrush = accountBrush;
        RemoveCommand = new AsyncRelayCommand(async () =>
        {
            _draftCount = null;
            _removeError = null;
            OnPropertyChanged(nameof(RemoveQuestion));
            OnPropertyChanged(nameof(DraftWarning));
            IsConfirmingRemove = true;
            await CheckDraftsAsync();
        });
        CancelRemoveCommand = new RelayCommand(() => IsConfirmingRemove = false);
        ConfirmRemoveCommand = new AsyncRelayCommand(async () =>
        {
            if (IsRemoving || !IsConfirmingRemove || !await CheckDraftsAsync())
                return;
            IsRemoving = true;
            try
            {
                await remove(this);
            }
            catch (Exception ex)
            {
                _removeError = ex is CredentialStoreUnavailableException
                    ? "Check the system credential store, unlock it and retry removal."
                    : "Could not complete removal. Check local storage and retry.";
                OnPropertyChanged(nameof(RemoveQuestion));
            }
            finally
            {
                IsRemoving = false;
            }
        });

        async Task<bool> CheckDraftsAsync()
        {
            IsRemoving = true;
            _removeError = null;
            try
            {
                var previous = _draftCount;
                _draftCount = await countDraftsAtRisk();
                // If more work is at risk, show the new warning before accepting confirmation.
                return previous != null && _draftCount <= previous;
            }
            catch
            {
                _draftCount = null;
                _removeError = "Could not check local drafts. Check local storage and try again.";
                return false;
            }
            finally
            {
                IsRemoving = false;
                OnPropertyChanged(nameof(RemoveQuestion));
                OnPropertyChanged(nameof(DraftWarning));
            }
        }
    }

    public MailAccount Account { get; }

    public string Name => Account.DisplayName;

    public string Address => Account.EmailAddress.Address;

    public IBrush AccountBrush { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    public ICommand CancelRemoveCommand { get; }

    public IAsyncRelayCommand ConfirmRemoveCommand { get; }

    public string RemoveQuestion => _draftCount == null
        ? _removeError ?? "Checking local drafts…"
        : $"Remove {Address}? Local mail, drafts and attachments will be deleted from this computer. Server mail stays unchanged."
          + (_removeError == null ? "" : "\n" + _removeError);

    public string? DraftWarning => _draftCount switch
    {
        null or 0 => null,
        1 => "1 draft may contain unsynced changes. Those changes will be lost.",
        _ => $"{_draftCount} drafts may contain unsynced changes. Those changes will be lost.",
    };

    public bool IsConfirmingRemove
    {
        get => _isConfirmingRemove;
        set
        {
            if (SetProperty(ref _isConfirmingRemove, value))
            {
                OnPropertyChanged(nameof(IsNotConfirmingRemove));
            }
        }
    }

    public bool IsNotConfirmingRemove => !IsConfirmingRemove;

    public bool IsRemoving
    {
        get => _isRemoving;
        private set => SetProperty(ref _isRemoving, value);
    }
}
