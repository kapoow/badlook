using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Core.Settings;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private const int MessagePageSize = 200;

    // Account marker colours, assigned in account list order
    private static readonly string[] AccountColors = ["#2F6FED", "#1F9D6B", "#C2410C", "#7C3AED", "#DB2777", "#0E7490"];

    private string _accountName = "Badlook";
    private string _statusText = string.Empty;
    private bool _isLoading = true;
    private string? _errorMessage;
    private MessageListItemViewModel? _selectedMessage;
    private FolderItemViewModel? _selectedFolder;
    private bool _isUpdatingReadState;
    private bool _isSyncing;
    private bool _isReloading;
    private int _messageLoadVersion;
    private int _reloadVersion;
    private bool _restoringSelection;
    private string? _listError;

    private IMailMessageRepository? _messageRepository;
    private IMailFolderRepository? _folderRepository;
    private IAccountRepository? _accountRepository;
    private BackgroundSyncWorker? _syncWorker;
    private MailFlagService? _flagService;
    private IAppSettingsStore? _settingsStore;
    private AppSettings _settings = new();
    private string? _statusAfterNextSync;
    private IReadOnlyList<MailAccount> _accounts = [];
    private Dictionary<Guid, IBrush> _accountBrushes = [];

    // Changes the user made that are still being written to the store; the app waits for them on exit
    private readonly List<Task> _localWrites = [];
    private static readonly TimeSpan LocalWriteTimeout = TimeSpan.FromSeconds(10);

    public MainWindowViewModel()
    {
        Folders = new ObservableCollection<FolderItemViewModel>();
        Messages = new ObservableCollection<MessageListItemViewModel>();
        Composers = new ObservableCollection<ComposerViewModel>();
        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoMessages));

        MarkAsReadCommand = new RelayCommand<MessageListItemViewModel>(
            message => MarkAsRead(message!),
            message => message != null && !message.IsRead);

        MarkAsUnreadCommand = new RelayCommand<MessageListItemViewModel>(
            message => MarkAsUnread(message!),
            message => message != null && message.IsRead);

        NewMessageCommand = new AsyncRelayCommand(StartNewMessageAsync);
        ReplyCommand = new AsyncRelayCommand(() => StartReplyAsync(replyAll: false));
        ReplyAllCommand = new AsyncRelayCommand(() => StartReplyAsync(replyAll: true));
        ForwardCommand = new AsyncRelayCommand(StartForwardAsync);
        EditDraftCommand = new AsyncRelayCommand(EditSelectedDraftAsync);

        if (Design.IsDesignMode)
        {
            ApplyLoadedData(MainWindowData.CreateDesignData());
        }
    }

    public ICommand MarkAsReadCommand { get; }

    public ICommand MarkAsUnreadCommand { get; }

    public string AccountName
    {
        get => _accountName;
        private set => SetProperty(ref _accountName, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(ShowLoading));
                OnPropertyChanged(nameof(ShowContent));
                OnPropertyChanged(nameof(ShowWelcome));
            }
        }
    }

    public bool ShowLoading => IsLoading && !HasError;

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowLoading));
                OnPropertyChanged(nameof(ShowContent));
                OnPropertyChanged(nameof(ShowWelcome));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool ShowContent => !IsLoading && !HasError;

    public bool IsSyncing
    {
        get => _isSyncing;
        private set
        {
            if (SetProperty(ref _isSyncing, value))
            {
                OnPropertyChanged(nameof(SyncButtonText));
            }
        }
    }

    public string SyncButtonText => IsSyncing ? "Syncing..." : "Sync";

    public ObservableCollection<FolderItemViewModel> Folders { get; }

    public ObservableCollection<MessageListItemViewModel> Messages { get; }

    public bool HasNoMessages => Messages.Count == 0;

    public string MessageListTitle => ShowingSearch ? "Search results" : SelectedFolder switch
    {
        null => string.Empty,
        { Kind: SidebarItemKind.UnifiedInbox } => "All inboxes",
        var folder when _accounts.Count > 1 => $"{folder.Name} · {GetAccountName(folder.AccountId)}",
        var folder => folder.Name,
    };

    public FolderItemViewModel? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            // Account headings are not selectable
            if (value is { IsHeader: true })
                return;

            if (SetProperty(ref _selectedFolder, value))
            {
                OnPropertyChanged(nameof(MessageListTitle));

                if (value != null && !_isReloading)
                {
                    var restore = value.Key == _returnFolder?.Key ? _returnMessageId : null;
                    if (ShowingSearch)
                        ResetSearch();
                    _ = LoadMessagesAsync(value, restore);
                }
            }
        }
    }

    public MessageListItemViewModel? SelectedMessage
    {
        get => _selectedMessage;
        set
        {
            var previousId = _selectedMessage?.Id;
            // Revoke permission before bindings can send the next HTML to the renderer.
            if (previousId != value?.Id && _remoteImagesShownFor != null)
            {
                _remoteImagesShownFor = null;
                OnPropertyChanged(nameof(ShowRemoteImages));
            }
            if (!SetProperty(ref _selectedMessage, value))
                return;

            // A read-state update swaps in an equal copy; what the reader chose for this message stays
            if (value?.Id != previousId)
                UpdateReaderNotices();

            OnPropertyChanged(nameof(HasSelectedMessage));
            OnPropertyChanged(nameof(ShowNoMessageSelected));
            OnPropertyChanged(nameof(ShowReader));

            // A read-state update replaces the item with an equal copy; its attachments stay
            if (!_isUpdatingReadState)
            {
                _ = LoadSelectedAttachmentsAsync(value);
                UpdateMoveTargets();
            }

            if (value != null && !value.IsRead && !_isUpdatingReadState && !_restoringSelection)
            {
                SetMessageReadState(value, true);
            }
        }
    }

    public void ApplyLoadedData(MainWindowData data)
    {
        StatusText = data.StatusText;
        ErrorMessage = null;

        _accountRepository = data.AccountRepository;
        _folderRepository = data.FolderRepository;
        _messageRepository = data.MessageRepository;
        _syncWorker = data.SyncWorker;
        _flagService = data.FlagService;
        _sendService = data.SendService;
        _draftService = data.DraftService;
        _attachmentService = data.AttachmentService;
        _accountSetup = data.AccountSetup;
        _moveService = data.MoveService;
        OnPropertyChanged(nameof(CanManageAccounts));
        _settingsStore = data.SettingsStore;
        _settings = data.Settings;
        OnPropertyChanged(nameof(CanOpenSettings));

        if (_accountRepository == null)
        {
            // Design mode: show the provided items as they are
            ReplaceAll(Folders, data.Folders);
            ReplaceAll(Messages, data.Messages);
            _selectedFolder = Folders.FirstOrDefault();
            SelectedMessage = Messages.FirstOrDefault();
            IsLoading = false;
            return;
        }

        _ = InitialLoadAsync(data.SyncOnStartup);
    }

    /// <summary>
    /// Stops background syncing. Called when the app exits.
    /// </summary>
    public async Task<bool> ShutdownAsync()
    {
        if (!await SaveOpenDraftsAsync())
            return false;

        await WaitForLocalWritesAsync();

        if (_syncWorker != null)
        {
            try { await _syncWorker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) { Console.WriteLine($"Sync shutdown failed: {ex.GetType().Name}"); }
        }
        return true;
    }

    /// <summary>
    /// Registers a write of the user's change to the store, so exiting waits for it.
    /// </summary>
    private Task TrackLocalWrite(Task write)
    {
        lock (_localWrites)
        {
            _localWrites.RemoveAll(pending => pending.IsCompleted);
            _localWrites.Add(write);
        }

        return write;
    }

    private async Task WaitForLocalWritesAsync()
    {
        Task[] pending;
        lock (_localWrites)
        {
            pending = _localWrites.Where(write => !write.IsCompleted).ToArray();
        }

        // Draft saves and deletions hold this lock while they write
        var draftsIdle = await _draftStoreLock.WaitAsync(LocalWriteTimeout);
        if (draftsIdle)
            _draftStoreLock.Release();

        try
        {
            await Task.WhenAll(pending).WaitAsync(LocalWriteTimeout);
        }
        catch (Exception ex)
        {
            // A failed write was already reported; a stuck one doesn't keep the app open for good
            Console.WriteLine($"Local changes at exit: {ex.GetType().Name}");
        }
    }

    public void ApplyLoadError(Exception exception)
    {
        AccountName = "Badlook";
        StatusText = "Local mailbox failed to load.";
        ErrorMessage = "Check your profile permissions and available disk space, then restart Badlook.";
        SelectedMessage = null;
        IsLoading = false;
    }

    /// <summary>
    /// Asks the background worker to sync now. Progress and results arrive through its events.
    /// </summary>
    private int _remainingMessages;
    public bool HasOlderMail => _remainingMessages > 0;
    public string SyncHistoryLabel => $"Sync {_remainingMessages:N0} older messages";

    public async Task SyncNowAsync(bool includeHistory = false)
    {
        if (IsSyncing || _syncWorker == null)
            return;

        // The user asked: changes paused after repeated failures are tried again too
        await _syncWorker.SyncNowAsync(includeHistory, retryPaused: true);
    }

    private void OnSyncStarted()
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsSyncing = true;
            StatusText = "Syncing...";
        });
    }

    private void OnSyncCompleted(MailSyncResult? result, Exception? error)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                // Only rebuild the lists when something changed, so scrolling and selection stay put
                if (result?.HasChanges == true)
                {
                    await ReloadAsync();
                }
                else if (result != null && _folderRepository != null)
                {
                    var items = Folders.Where(f => f.Kind == SidebarItemKind.Folder).ToDictionary(f => f.Id);
                    foreach (var account in _accounts)
                        foreach (var folder in await _folderRepository.ListByAccountAsync(account.Id))
                            items.GetValueOrDefault(folder.Id)?.UpdateSyncHint(folder);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Reload after sync failed: {ex.GetType().Name}");
            }

            if (result != null)
            {
                if (result.Failures.Count == 0)
                    SetConflicts(result.Conflicts);
                _remainingMessages = result.RemainingMessages;
                OnPropertyChanged(nameof(HasOlderMail));
                OnPropertyChanged(nameof(SyncHistoryLabel));
            }
            IsSyncing = false;

            var statusOverride = _statusAfterNextSync;
            _statusAfterNextSync = null;
            StatusText = result is { Succeeded: true, QueuedFlagChanges: 0 } && statusOverride != null
                ? statusOverride
                : FormatSyncStatus(result, error);
        });
    }

    private string FormatSyncStatus(MailSyncResult? result, Exception? error)
    {
        if (result == null)
            return "Sync failed. Check your connection and local storage.";

        var status = result.Failures switch
        {
            [] => $"Updated {DateTime.Now:HH:mm}",
            [var failure] when _accounts.Count == 1 => $"Sync failed: {failure.Error}",
            [var failure] => $"Sync failed for {failure.Account.DisplayName}: {failure.Error}",
            var failures => $"Sync failed for {failures.Count} accounts: {string.Join(", ", failures.Select(f => f.Account.DisplayName))}",
        };

        if (result.FolderFailures.Count > 0)
        {
            var folders = string.Join(", ", result.FolderFailures);
            status = result.Failures.Count == 0 ? $"Partial sync. Check {folders}" : $"{status} · Check {folders}";
        }
        if (result.PausedChanges > 0)
            status = $"{result.PausedChanges} changes paused. See pending changes or click Sync to retry · {status}";
        if (result.NewInboxMessages > 0)
        {
            status += result.NewInboxMessages == 1 ? " · 1 new message" : $" · {result.NewInboxMessages} new messages";
        }

        if (result.QueuedFlagChanges > 0)
        {
            status += result.QueuedFlagChanges == 1 ? " · 1 change waiting to sync" : $" · {result.QueuedFlagChanges} changes waiting to sync";
        }

        return status;
    }

    public void MarkAsRead(MessageListItemViewModel message)
    {
        if (message != null && !message.IsRead)
        {
            SetMessageReadState(message, true);
        }
    }

    public void MarkAsUnread(MessageListItemViewModel message)
    {
        if (message != null && message.IsRead)
        {
            SetMessageReadState(message, false);
        }
    }

    private async Task InitialLoadAsync(bool syncOnStartup)
    {
        try
        {
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            ApplyLoadError(ex);
            return;
        }

        await RestoreOpenDraftsAsync();
        IsLoading = false;

        if (_syncWorker != null)
        {
            _syncWorker.SyncStarted += OnSyncStarted;
            _syncWorker.SyncCompleted += OnSyncCompleted;
            _syncWorker.Start(syncNow: syncOnStartup);
        }
    }

    /// <summary>
    /// Rebuilds the sidebar and message list from the local store, keeping the current
    /// folder and message selected when they still exist.
    /// </summary>
    private async Task ReloadAsync()
    {
        if (_accountRepository == null || _folderRepository == null || _messageRepository == null)
            return;

        var reload = ++_reloadVersion;

        var accounts = await Task.Run(() => _accountRepository.ListAsync());
        var conflicts = new List<SyncConflict>();
        foreach (var account in accounts)
            conflicts.AddRange(await _messageRepository.ListConflictsAsync(account.Id));
        var brushes = accounts
            .Select((account, index) => (account.Id, Brush: (IBrush)Brush.Parse(AccountColors[index % AccountColors.Length])))
            .ToDictionary(pair => pair.Id, pair => pair.Brush);

        var sidebar = await Task.Run(() => BuildSidebarAsync(accounts, brushes));
        if (reload != _reloadVersion)
            return;

        // Snapshot navigation only after the asynchronous reads. A later click takes precedence.
        var selectedKey = SelectedFolder?.Key;
        var selectedMessageId = SelectedMessage?.Id;
        _accounts = accounts;
        _accountBrushes = brushes;
        SetConflicts(conflicts);
        OnPropertyChanged(nameof(ShowWelcome));
        AccountName = accounts.Count switch
        {
            0 => "Badlook",
            1 => accounts[0].DisplayName,
            var count => $"{count} accounts",
        };

        _isReloading = true;
        try
        {
            ReplaceAll(Folders, sidebar);
            if (accounts.Count == 0 && ShowingSearch)
                ResetSearch();
            SelectedFolder = ShowingSearch ? null : Folders.FirstOrDefault(item => item.Key == selectedKey)
                             ?? Folders.FirstOrDefault(item => item.IsSelectable);
        }
        finally
        {
            _isReloading = false;
        }

        OnPropertyChanged(nameof(MessageListTitle));

        if (ShowingSearch)
        {
            await LoadSearchPageAsync(selectedMessageId);
        }
        else if (SelectedFolder != null)
        {
            await LoadMessagesAsync(SelectedFolder, selectedMessageId, refresh: SelectedFolder.Key == selectedKey);
        }
        else
        {
            ++_messageLoadVersion;
            SelectedMessage = null;
            Messages.Clear();
        }
    }

    private async Task<List<FolderItemViewModel>> BuildSidebarAsync(IReadOnlyList<MailAccount> accounts, IReadOnlyDictionary<Guid, IBrush> brushes)
    {
        var items = new List<FolderItemViewModel>();
        var accountItems = new List<FolderItemViewModel>();
        var unifiedUnread = 0;

        foreach (var account in accounts)
        {
            accountItems.Add(new FolderItemViewModel(
                account.Id,
                account.Id,
                account.DisplayName,
                string.Empty,
                MailFolderRole.Unknown,
                SidebarItemKind.AccountHeader,
                brushes[account.Id]));

            var folders = await _folderRepository!.ListByAccountAsync(account.Id);
            foreach (var folder in folders.OrderBy(f => f.EffectiveRole == MailFolderRole.Unknown).ThenBy(f => f.EffectiveRole).ThenBy(f => f.Name))
            {
                var unread = await _messageRepository!.GetUnreadCountByFolderAsync(folder.Id);
                if (folder.EffectiveRole == MailFolderRole.Inbox)
                {
                    unifiedUnread += unread;
                }

                // A folder gone from the server shows by its own name, without a role, until it comes back
                var shown = folder with { Role = folder.EffectiveRole };
                var item = new FolderItemViewModel(folder.Id, account.Id, GetFolderDisplayName(shown), FormatCount(unread), shown.Role);
                item.UpdateSyncHint(folder);
                accountItems.Add(item);
            }
        }

        // A unified inbox only makes sense with more than one account
        if (accounts.Count > 1)
        {
            items.Add(new FolderItemViewModel(
                Guid.Empty,
                Guid.Empty,
                "All inboxes",
                FormatCount(unifiedUnread),
                MailFolderRole.Inbox,
                SidebarItemKind.UnifiedInbox));
        }

        items.AddRange(accountItems);
        return items;
    }

    private async Task RefreshCountsAsync()
    {
        if (_messageRepository == null)
            return;

        var folders = Folders.ToList();
        var messageRepository = _messageRepository;
        var counts = await Task.Run(async () =>
        {
            var result = new Dictionary<Guid, int>();
            foreach (var folder in folders.Where(f => f.Kind == SidebarItemKind.Folder))
            {
                result[folder.Id] = await messageRepository.GetUnreadCountByFolderAsync(folder.Id);
            }

            return result;
        });

        var unifiedUnread = 0;
        foreach (var folder in folders.Where(f => f.Kind == SidebarItemKind.Folder))
        {
            var unread = counts.GetValueOrDefault(folder.Id);
            folder.CountText = FormatCount(unread);
            if (folder.Role == MailFolderRole.Inbox)
            {
                unifiedUnread += unread;
            }
        }

        foreach (var unified in folders.Where(f => f.Kind == SidebarItemKind.UnifiedInbox))
        {
            unified.CountText = FormatCount(unifiedUnread);
        }
    }

    private void RestoreSelection(MessageListItemViewModel? item)
    {
        _restoringSelection = true;
        try { SelectedMessage = item; }
        finally { _restoringSelection = false; }
    }

    private async Task LoadMessagesAsync(FolderItemViewModel folder, Guid? selectMessageId, bool refresh = false)
    {
        if (_messageRepository == null)
            return;

        // Folder clicks can overlap; only the latest load is applied
        var loadVersion = ++_messageLoadVersion;
        _listError = null;
        OnPropertyChanged(nameof(EmptyListText));
        if (!refresh)
        {
            SelectedMessage = null;
            Messages.Clear();
        }
        var messageRepository = _messageRepository;
        var showAccount = folder.Kind == SidebarItemKind.UnifiedInbox;
        var isDrafts = folder is { Kind: SidebarItemKind.Folder, Role: MailFolderRole.Drafts };
        var draftService = _draftService;

        try
        {
            var messages = await Task.Run(() => folder.Kind == SidebarItemKind.UnifiedInbox
                ? messageRepository.ListUnifiedInboxAsync(MessagePageSize)
                : messageRepository.ListByFolderAsync(folder.AccountId, folder.Id, MessagePageSize));

            IReadOnlyList<Draft> localDrafts = isDrafts && draftService != null
                ? await ListDraftsWithoutComposerAsync(draftService, folder.AccountId)
                : [];

            if (loadVersion != _messageLoadVersion)
                return;

            if (refresh) selectMessageId = SelectedMessage?.Id;
            var items = messages.Select(message => ToMessageListItem(message, showAccount, isDrafts));
            ReplaceAll(Messages, isDrafts ? MergeLocalDrafts(items, localDrafts, ToLocalDraftItem) : items);
            var restored = Messages.FirstOrDefault(m => m.Id == selectMessageId);
            if (restored != null || refresh)
                RestoreSelection(restored ?? Messages.FirstOrDefault());
            else
                SelectedMessage = Messages.FirstOrDefault();
        }
        catch (Exception ex)
        {
            if (loadVersion != _messageLoadVersion) return;
            SelectedMessage = null;
            Messages.Clear();
            _listError = "Could not load messages. Try opening the folder again.";
            OnPropertyChanged(nameof(EmptyListText));
            Console.WriteLine($"Failed to load messages: {ex.GetType().Name}");
        }
    }

    private void SetMessageReadState(MessageListItemViewModel message, bool isRead)
    {
        if (_messageRepository == null)
            return;

        // Update the UI immediately; the store and server follow in the background
        _isUpdatingReadState = true;
        try
        {
            ReplaceMessage(message.Id, item => item with { IsRead = isRead });
        }
        finally
        {
            _isUpdatingReadState = false;
        }

        _ = PersistReadStateAsync(message.Id, isRead);
    }

    private async Task PersistReadStateAsync(Guid messageId, bool isRead)
    {
        var flagService = _flagService;
        if (flagService == null)
            return;

        try
        {
            // Saved locally and queued for the server in one step
            await TrackLocalWrite(Task.Run(() => flagService.SetReadStateAsync(messageId, isRead)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to mark message as {(isRead ? "read" : "unread")}: {ex.GetType().Name}");

            _isUpdatingReadState = true;
            try
            {
                ReplaceMessage(messageId, item => item with { IsRead = !isRead });
            }
            finally
            {
                _isUpdatingReadState = false;
            }

            return;
        }

        // The change is stored; a failing count refresh doesn't undo it
        try
        {
            await RefreshCountsAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to refresh unread counts: {ex.GetType().Name}");
        }

        // Try the server right away; if that fails the change stays queued for the next sync
        await Task.Run(() => flagService.TryPushAsync(messageId, MessageFlagKind.Seen));
    }

    private void ReplaceMessage(Guid messageId, Func<MessageListItemViewModel, MessageListItemViewModel> update)
    {
        for (var i = 0; i < Messages.Count; i++)
        {
            if (Messages[i].Id != messageId)
                continue;

            var updated = update(Messages[i]);
            var wasSelected = SelectedMessage?.Id == messageId;
            Messages[i] = updated;

            if (wasSelected)
            {
                SelectedMessage = updated;
            }

            return;
        }
    }

    private MessageListItemViewModel ToMessageListItem(MailMessage message, bool showAccount, bool isDraft = false)
    {
        var localDate = message.Date.ToLocalTime();

        return new MessageListItemViewModel(
            message.Id,
            message.From.DisplayName ?? message.From.Address,
            message.Subject,
            message.PreviewText,
            localDate.ToString("MMM d, HH:mm"),
            message.From.ToString(),
            localDate.ToString("F"),
            message.IsRead,
            message.IsFlagged,
            message.HasAttachments,
            message.BodyText,
            message.BodyHtml,
            message.AccountId,
            GetAccountName(message.AccountId),
            _accountBrushes.GetValueOrDefault(message.AccountId, Brushes.Transparent),
            showAccount,
            EmailAddressList.Format(message.To),
            message.From.Address,
            isDraft,
            message.DraftId,
            // A draft is listed by who it is going to, like in Proton Mail
            DraftRecipients: isDraft ? DraftRecipientText(EmailAddressList.Format(message.To)) : null,
            FolderId: message.FolderId,
            ImapUid: message.ImapUid,
            UidValidity: message.UidValidity,
            MailingList: message.MailingList,
            CanDownload: message.Download == MessageDownload.Deferred);
    }

    /// <summary>
    /// Why a closed draft is listed from this computer rather than from its server copy.
    /// </summary>
    private static string DraftState(Draft draft) =>
        draft.SendMessageId != null ? "May already have been sent. "
        : draft.NeedsUpload || draft.UploadedFolderId == null ? "Not saved to the server yet. "
        : "Kept in full on this computer. ";

    private MessageListItemViewModel ToLocalDraftItem(Draft draft)
    {
        var localDate = draft.UpdatedAt.ToLocalTime();
        var accountId = draft.AccountId ?? Guid.Empty;
        var account = FindAccount(accountId);
        var preview = string.Join(' ', draft.Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return new MessageListItemViewModel(
            draft.Id,
            account?.DisplayName ?? "Draft",
            string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject,
            DraftState(draft) + preview,
            localDate.ToString("MMM d, HH:mm"),
            account?.EmailAddress.ToString() ?? string.Empty,
            localDate.ToString("F"),
            IsRead: true,
            IsFlagged: false,
            HasAttachments: draft.HasAttachments,
            draft.Body,
            draft.BodyHtml,
            accountId,
            account?.DisplayName ?? string.Empty,
            _accountBrushes.GetValueOrDefault(accountId, Brushes.Transparent),
            ShowAccount: false,
            draft.To,
            account?.EmailAddress.Address ?? string.Empty,
            IsDraft: true,
            DraftId: draft.Id,
            IsLocalDraft: true,
            DraftRecipients: DraftRecipientText(draft.To));
    }

    private static string DraftRecipientText(string to)
    {
        return string.IsNullOrWhiteSpace(to) ? "(No recipient)" : $"To: {to}";
    }

    private static string GetFolderDisplayName(MailFolder folder)
    {
        return folder.Role switch
        {
            MailFolderRole.Inbox => "Inbox",
            MailFolderRole.Sent => "Sent",
            MailFolderRole.Drafts => "Drafts",
            MailFolderRole.Trash => "Trash",
            MailFolderRole.Spam => "Spam",
            MailFolderRole.Archive => "Archive",
            _ => folder.Name,
        };
    }

    private string GetAccountName(Guid accountId)
    {
        return _accounts.FirstOrDefault(account => account.Id == accountId)?.DisplayName ?? string.Empty;
    }

    private static string FormatCount(int count)
    {
        return count > 0 ? count.ToString() : string.Empty;
    }

    private static void ReplaceAll<T>(ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }
}

public sealed record MainWindowData(
    string StatusText,
    IReadOnlyList<FolderItemViewModel> Folders,
    IReadOnlyList<MessageListItemViewModel> Messages,
    IAccountRepository? AccountRepository,
    IMailFolderRepository? FolderRepository,
    IMailMessageRepository? MessageRepository,
    BackgroundSyncWorker? SyncWorker,
    MailFlagService? FlagService,
    MailSendService? SendService,
    MailDraftService? DraftService,
    MailAttachmentService? AttachmentService,
    MailMoveService? MoveService,
    AccountSetupService? AccountSetup,
    IAppSettingsStore? SettingsStore,
    AppSettings Settings,
    bool SyncOnStartup)
{
    public static MainWindowData CreateDesignData()
    {
        return new MainWindowData(
            "Local database: design mode",
            new[]
            {
                new FolderItemViewModel(Guid.Empty, Guid.Empty, "All inboxes", "3", MailFolderRole.Inbox, SidebarItemKind.UnifiedInbox),
                new FolderItemViewModel(Guid.Empty, Guid.Empty, "Personal", string.Empty, MailFolderRole.Unknown, SidebarItemKind.AccountHeader, Brushes.RoyalBlue),
                new FolderItemViewModel(Guid.Empty, Guid.Empty, "Inbox", "3", MailFolderRole.Inbox),
                new FolderItemViewModel(Guid.Empty, Guid.Empty, "Sent", string.Empty, MailFolderRole.Sent),
            },
            new[]
            {
                new MessageListItemViewModel(
                    Guid.Empty,
                    "Badlook",
                    "Welcome to Badlook",
                    "Your local-first mailbox is ready.",
                    "Today",
                    "Badlook <hello@example.com>",
                    "Today",
                    false,
                    true,
                    false,
                    "Your local-first mailbox is ready.",
                    null,
                    Guid.Empty,
                    "Personal",
                    Brushes.RoyalBlue,
                    true),
            },
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            new AppSettings(),
            false);
    }

    public static MainWindowData Create(
        IAccountRepository accounts,
        IMailFolderRepository folders,
        IMailMessageRepository messages,
        BackgroundSyncWorker syncWorker,
        MailFlagService flagService,
        MailSendService sendService,
        MailDraftService draftService,
        MailAttachmentService attachmentService,
        MailMoveService moveService,
        AccountSetupService accountSetup,
        IAppSettingsStore settingsStore,
        AppSettings settings,
        bool syncOnStartup)
    {
        return new MainWindowData(
            string.Empty,
            [],
            [],
            accounts,
            folders,
            messages,
            syncWorker,
            flagService,
            sendService,
            draftService,
            attachmentService,
            moveService,
            accountSetup,
            settingsStore,
            settings,
            syncOnStartup);
    }
}
