using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Badlook.Core.Accounts;
using Badlook.Sync;

namespace Badlook.UI.ViewModels;

// Accounts: added, edited and removed through the account dialog
public partial class MainWindowViewModel
{
    private AccountSetupService? _accountSetup;

    internal AccountSetupService? AccountSetup => _accountSetup;

    public bool CanManageAccounts => _accountSetup != null;

    /// <summary>
    /// Nothing set up yet: the window shows a welcome with "Add account" instead of empty panes.
    /// </summary>
    public bool ShowWelcome => ShowContent && CanManageAccounts && _accounts.Count == 0;

    /// <param name="existing">The account to edit, or null to add one.</param>
    public AccountEditorViewModel CreateAccountEditor(MailAccount? existing)
    {
        return new AccountEditorViewModel(
            _accountSetup ?? throw new InvalidOperationException("Accounts can't be managed here."),
            existing,
            _folderRepository is { } folders ? new FolderRoleService(folders) : null);
    }

    /// <summary>
    /// Rows for the Accounts section of the Settings dialog.
    /// </summary>
    public async Task<IReadOnlyList<AccountRowViewModel>> ListAccountRowsAsync(Func<AccountRowViewModel, Task> remove)
    {
        var service = _accountSetup;
        if (service == null)
            return [];

        var accounts = await Task.Run(() => service.ListAsync());
        return accounts
            .Select((account, index) => new AccountRowViewModel(
                account,
                _accountBrushes.GetValueOrDefault(account.Id) ?? Brush.Parse(AccountColors[index % AccountColors.Length]),
                () => CountDraftsAtRiskAsync(account.Id), remove))
            .ToList();
    }

    private async Task<int> CountDraftsAtRiskAsync(Guid accountId)
    {
        var service = _draftService ?? throw new InvalidOperationException();
        var ids = await Task.Run(() => service.GetDraftsAtRiskAsync(accountId));
        foreach (var composer in Composers.Where(c => c.FromAccount?.Id == accountId && c.HasUnsavedChanges))
            ids.Add(composer.DraftId);
        return ids.Count;
    }

    public async Task RemoveAccountAsync(Guid accountId)
    {
        if (_accountSetup is not { } service)
            return;

        await _draftStoreLock.WaitAsync();
        try
        {
            var affected = Composers.Where(c => c.FromAccount?.Id == accountId).ToList();
            if (affected.Any(c => c.IsSending))
                throw new InvalidOperationException("A message is still being sent.");

            await Task.Run(() => service.RemoveAsync(accountId));
            foreach (var composer in affected)
                RemoveComposer(composer);
            foreach (var composer in Composers)
                composer.RemoveAccountOption(accountId);
        }
        finally
        {
            _draftStoreLock.Release();
        }
    }

    /// <summary>
    /// After accounts were added, edited or removed: reload, and sync so a new account fills in.
    /// </summary>
    public async Task OnAccountsChangedAsync()
    {
        await ReloadAsync();
        OnPropertyChanged(nameof(ShowWelcome));

        if (_syncWorker != null && _accounts.Count > 0)
        {
            _ = _syncWorker.SyncNowAsync();
        }
    }
}
