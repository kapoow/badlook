using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

/// <summary>
/// One draft in a floating composer. Several can be open at once; the main window decides
/// where they go, saves them and sends them.
/// </summary>
public sealed class ComposerViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _owner;
    private readonly ComposeDraft _initialDraft;
    private AccountOption? _fromAccount;
    private string _to;
    private string _cc;
    private string _bcc;
    private string _subject;
    private string _bodyHtml;
    private bool _showCcBcc;
    private bool _isSending;
    private string? _error;
    private bool _isMinimized;
    private bool _isExpanded;
    private bool _isActive;
    private ConfirmKind _confirming;
    private string _saveStatus = string.Empty;
    private bool _needsInitialFocus = true;
    private int _changeVersion;
    private int _savedVersion;

    /// <param name="draftId">The draft's id in the local store (new drafts get a fresh one).</param>
    /// <param name="isStored">True when the draft already exists in the store, e.g. restored or picked from Drafts.</param>
    /// <param name="sourceKey">Identifies a reply/forward of a specific message, so it is not opened twice.</param>
    public ComposerViewModel(
        MainWindowViewModel owner,
        Guid draftId,
        bool isStored,
        string title,
        ComposeDraft draft,
        string bcc,
        IReadOnlyList<AttachmentData> attachments,
        IReadOnlyList<AccountOption> accounts,
        AccountOption? fromAccount,
        string? sourceKey)
    {
        _owner = owner;
        _initialDraft = draft;
        DraftId = draftId;
        IsStored = isStored;
        Title = title;
        Accounts = accounts;
        _fromAccount = fromAccount;
        _to = draft.To;
        _cc = draft.Cc;
        _bcc = bcc;
        _subject = draft.Subject;
        // Drafts written before HTML compose open as their text
        _bodyHtml = draft.BodyHtml ?? MailHtml.FromText(draft.Body);
        _showCcBcc = !string.IsNullOrEmpty(draft.Cc) || !string.IsNullOrEmpty(bcc);
        SourceKey = sourceKey;
        Attachments = new ObservableCollection<ComposerAttachmentViewModel>(
            attachments.Select(attachment => new ComposerAttachmentViewModel(attachment, RemoveAttachment)));

        SendCommand = new AsyncRelayCommand(() => _owner.SendDraftAsync(this));
        CloseCommand = new AsyncRelayCommand(RequestCloseAsync);
        DiscardCommand = new AsyncRelayCommand(RequestDiscardAsync);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync);
        CancelConfirmCommand = new RelayCommand(() => Confirming = ConfirmKind.None);
        ToggleMinimizedCommand = new AsyncRelayCommand(() => _owner.SetDraftMinimizedAsync(this, !IsMinimized));
        ToggleExpandedCommand = new AsyncRelayCommand(() => _owner.SetDraftExpandedAsync(this, !IsExpanded));
        CollapseCommand = new AsyncRelayCommand(async () =>
        {
            if (IsExpanded)
            {
                await _owner.SetDraftExpandedAsync(this, false);
            }
        });
        ToggleCcBccCommand = new RelayCommand(() => ShowCcBcc = !ShowCcBcc);
    }

    private enum ConfirmKind
    {
        None,
        Discard,
        DiscardUnsendable,
        Resend,
    }

    public Guid DraftId { get; }

    /// <summary>
    /// The draft exists in the local store (it has been saved at least once).
    /// </summary>
    public bool IsStored { get; private set; }

    public string Title { get; }

    public string? SourceKey { get; }

    public string? InReplyTo => _initialDraft.InReplyTo;

    public IReadOnlyList<string> References => _initialDraft.References ?? [];

    /// <summary>
    /// Replies open with the cursor in the body (recipients are filled in); new messages in To.
    /// </summary>
    public bool FocusBodyFirst => !string.IsNullOrEmpty(_initialDraft.To);

    public IReadOnlyList<AccountOption> Accounts { get; private set; }

    internal void RemoveAccountOption(Guid accountId)
    {
        Accounts = Accounts.Where(account => account.Id != accountId).ToList();
        OnPropertyChanged(nameof(Accounts));
    }

    public ObservableCollection<ComposerAttachmentViewModel> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;

    public long AttachmentBytes => Attachments.Sum(attachment => attachment.Data.Size);

    /// <summary>
    /// Shown when the attachments make the message larger than many servers accept.
    /// </summary>
    public string? AttachmentWarning => AttachmentBytes > AttachmentFiles.LargeMessageBytes
        ? $"Attachments add up to {AttachmentFiles.FormatSize(AttachmentBytes)}; many mail servers refuse messages over 25 MB."
        : null;

    public bool HasAttachmentWarning => AttachmentWarning != null;

    public ICommand SendCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand CancelConfirmCommand { get; }
    public ICommand ToggleMinimizedCommand { get; }
    public ICommand ToggleExpandedCommand { get; }
    public ICommand CollapseCommand { get; }
    public ICommand ToggleCcBccCommand { get; }

    /// <summary>
    /// The header shows the subject once there is one, like a window title.
    /// </summary>
    public string HeaderTitle => string.IsNullOrWhiteSpace(Subject) ? Title : Subject.Trim();

    public AccountOption? FromAccount
    {
        get => _fromAccount;
        set => SetContent(ref _fromAccount, value);
    }

    public string To
    {
        get => _to;
        set => SetContent(ref _to, value);
    }

    public string Cc
    {
        get => _cc;
        set => SetContent(ref _cc, value);
    }

    public string Bcc
    {
        get => _bcc;
        set => SetContent(ref _bcc, value);
    }

    public string Subject
    {
        get => _subject;
        set
        {
            if (SetContent(ref _subject, value))
            {
                OnPropertyChanged(nameof(HeaderTitle));
            }
        }
    }

    /// <summary>
    /// The body as the editor's HTML. Its plain-text version is made from it when saving or sending.
    /// </summary>
    public string BodyHtml
    {
        get => _bodyHtml;
        set => SetContent(ref _bodyHtml, value);
    }

    public string BodyText => MailHtml.ToText(BodyHtml);

    /// <summary>
    /// Set by the view whose editor is showing the draft: brings <see cref="BodyHtml"/> up to date
    /// with the last moment of typing.
    /// </summary>
    public Func<Task<bool>>? FlushEditor { get; set; }

    public async Task<bool> FlushEditorAsync()
    {
        const string failure = "Could not read the latest text. Keep this draft open and try again.";
        var read = FlushEditor;
        if (read == null) return true;
        try
        {
            if (await read() && read == FlushEditor)
            {
                if (Error == failure) Error = null;
                return true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Editor read failed: {ex.GetType().Name}");
        }
        Error = failure;
        return false;
    }

    /// <summary>
    /// The body editor is a native view that Avalonia content can't be drawn over, so it is only
    /// shown in an open draft, and not in the strip while another draft is expanded over it.
    /// </summary>
    public bool ShowEditor => !IsMinimized && (IsExpanded || !_owner.HasExpandedComposer);

    public void OnExpandedComposerChanged() => OnPropertyChanged(nameof(ShowEditor));

    public bool ShowCcBcc
    {
        get => _showCcBcc;
        set => SetProperty(ref _showCcBcc, value);
    }

    public bool IsSending
    {
        get => _isSending;
        set
        {
            if (SetProperty(ref _isSending, value))
            {
                OnPropertyChanged(nameof(SendButtonText));
            }
        }
    }

    public string SendButtonText => IsSending ? "Sending..." : "Send";

    public string? Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    /// <summary>
    /// Where the draft is saved, e.g. "Saved to Drafts 14:05". Empty until the first save.
    /// </summary>
    public string SaveStatus
    {
        get => _saveStatus;
        set => SetProperty(ref _saveStatus, value);
    }

    public bool IsMinimized
    {
        get => _isMinimized;
        set
        {
            if (SetProperty(ref _isMinimized, value))
            {
                OnPropertyChanged(nameof(IsOpenInStrip));
                OnPropertyChanged(nameof(StripWidth));
                OnPropertyChanged(nameof(StripHeight));
                OnPropertyChanged(nameof(ShowEditor));
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(IsInStrip));
                OnPropertyChanged(nameof(IsOpenInStrip));
                OnPropertyChanged(nameof(ShowEditor));
            }
        }
    }

    /// <summary>
    /// Shown along the bottom of the window (an expanded draft is shown centred instead).
    /// </summary>
    public bool IsInStrip => !IsExpanded && (!IsMinimized || !_owner.HasDraftOverflow);

    internal void UpdateStripVisibility() => OnPropertyChanged(nameof(IsInStrip));

    public bool IsOpenInStrip => !IsExpanded && !IsMinimized;

    public double StripWidth => IsMinimized ? MainWindowViewModel.MinimizedComposerWidth : MainWindowViewModel.ComposerWidth;

    /// <summary>
    /// Height in the bottom strip: the window decides it for open drafts, minimized ones are just their header.
    /// </summary>
    public double StripHeight => IsMinimized ? double.NaN : _owner.ComposerHeight;

    /// <summary>
    /// The draft the user is working in; its header is highlighted.
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool IsConfirming => _confirming != ConfirmKind.None;

    internal bool SubmissionUncertain { get; set; }

    /// <summary>The Message-Id of an attempt to send this draft whose outcome is unknown; reused when sent again.</summary>
    internal string? SendMessageId { get; set; }

    /// <summary>
    /// Counts the content as an unsaved edit, e.g. for a new draft made from another one's content.
    /// </summary>
    internal void MarkEdited()
    {
        _changeVersion++;
        _owner.ScheduleDraftSave(this);
    }

    internal void ConfirmResend() => ShowConfirm(ConfirmKind.Resend);

    public string ConfirmText => _confirming == ConfirmKind.Resend
        ? "Delivery is uncertain. Sending again may create a duplicate. Send again?"
        : _confirming == ConfirmKind.DiscardUnsendable
        ? "Choose an account to keep this draft, or discard it."
        : "Delete this draft? This can't be undone.";

    public string ConfirmButtonText => _confirming == ConfirmKind.Resend ? "Send again"
        : _confirming == ConfirmKind.DiscardUnsendable ? "Discard" : "Delete";

    /// <summary>
    /// Edits not saved to the local store yet.
    /// </summary>
    public bool HasUnsavedChanges => _changeVersion != _savedVersion;

    /// <summary>
    /// Worth keeping: edited, or already saved before.
    /// </summary>
    public bool HasContent => IsStored || _changeVersion > 0;

    public int ChangeVersion => _changeVersion;

    private ConfirmKind Confirming
    {
        get => _confirming;
        set
        {
            if (SetProperty(ref _confirming, value))
            {
                OnPropertyChanged(nameof(IsConfirming));
                OnPropertyChanged(nameof(ConfirmText));
                OnPropertyChanged(nameof(ConfirmButtonText));
            }
        }
    }

    public DraftContent GetContent()
    {
        return new DraftContent(
            DraftId,
            FromAccount?.Id,
            To,
            Cc,
            Bcc,
            Subject,
            BodyText,
            InReplyTo,
            References,
            SourceKey,
            Attachments.Select(attachment => attachment.Data).ToList(),
            BodyHtml);
    }

    public void AddAttachments(IEnumerable<AttachmentData> attachments)
    {
        var added = false;
        foreach (var attachment in attachments)
        {
            Attachments.Add(new ComposerAttachmentViewModel(attachment, RemoveAttachment));
            added = true;
        }

        if (added)
        {
            OnAttachmentsChanged();
        }
    }

    private void RemoveAttachment(ComposerAttachmentViewModel attachment)
    {
        if (!IsSending && Attachments.Remove(attachment))
        {
            OnAttachmentsChanged();
        }
    }

    private void OnAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentWarning));
        OnPropertyChanged(nameof(HasAttachmentWarning));
        _changeVersion++;
        _owner.ScheduleDraftSave(this);
    }

    /// <summary>
    /// Records that the content as of <paramref name="version"/> is in the store.
    /// </summary>
    public void MarkSaved(int version)
    {
        IsStored = true;
        _savedVersion = Math.Max(_savedVersion, version);
    }

    public void Activate() => _owner.Activate(this);

    /// <summary>
    /// True only the first time it is asked, so a draft takes focus when it opens but not on every redraw.
    /// </summary>
    public bool TakeInitialFocus()
    {
        var needsFocus = _needsInitialFocus;
        _needsInitialFocus = false;
        return needsFocus;
    }

    public void OnComposerHeightChanged() => OnPropertyChanged(nameof(StripHeight));

    private bool SetContent<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
            return false;

        _changeVersion++;
        _owner.ScheduleDraftSave(this);
        return true;
    }

    private async Task RequestCloseAsync()
    {
        if (IsSending)
            return;

        // Without a sender the draft can't go to any Drafts folder, so it can only be dropped
        if (FromAccount == null && HasContent)
        {
            ShowConfirm(ConfirmKind.DiscardUnsendable);
            return;
        }

        await _owner.CloseDraftAsync(this);
    }

    private async Task RequestDiscardAsync()
    {
        if (IsSending)
            return;

        if (!HasContent)
        {
            await _owner.DiscardDraftAsync(this);
            return;
        }

        ShowConfirm(ConfirmKind.Discard);
    }

    private void ShowConfirm(ConfirmKind kind)
    {
        // Open the draft first so the question is visible
        _owner.SetDraftMinimized(this, false);
        Confirming = kind;
    }

    private async Task ConfirmAsync()
    {
        var kind = Confirming;
        Confirming = ConfirmKind.None;
        if (kind == ConfirmKind.Resend)
            await _owner.SendDraftAsync(this, confirmedRetry: true);
        else if (kind is ConfirmKind.Discard or ConfirmKind.DiscardUnsendable)
            await _owner.DiscardDraftAsync(this);
    }
}
