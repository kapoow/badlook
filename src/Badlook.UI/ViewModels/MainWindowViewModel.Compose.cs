using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Core.Settings;
using Badlook.Sync;

namespace Badlook.UI.ViewModels;

// Compose, reply, forward and send, in floating drafts along the bottom of the window
public partial class MainWindowViewModel
{
    public const double ComposerWidth = 540;
    public const double MinimizedComposerWidth = 240;
    private const double ComposerSpacing = 12;
    private const double ComposerStripMargin = 16;
    private const double MaxComposerHeight = 560;

    private MailSendService? _sendService;
    private double _composerAreaWidth = 1200;
    private double _composerAreaHeight = 750;

    public ICommand NewMessageCommand { get; }
    public ICommand ReplyCommand { get; }
    public ICommand ReplyAllCommand { get; }
    public ICommand ForwardCommand { get; }

    public bool HasSelectedMessage => SelectedMessage != null;

    public bool ShowNoMessageSelected => SelectedMessage == null;

    public bool ShowReader => SelectedMessage != null;

    /// <summary>
    /// Open drafts, newest first. The newest sits leftmost in the strip, like Proton Mail.
    /// </summary>
    public ObservableCollection<ComposerViewModel> Composers { get; }

    public ComposerViewModel? ExpandedComposer => Composers.FirstOrDefault(composer => composer.IsExpanded);

    public bool HasExpandedComposer => ExpandedComposer != null;

    public double ComposerHeight => Math.Clamp(_composerAreaHeight - 16, 220, MaxComposerHeight);

    /// <summary>
    /// Called by the view with the space drafts can use; minimizes older drafts that no longer fit.
    /// </summary>
    public void SetComposerArea(double width, double height)
    {
        _composerAreaWidth = width;
        _composerAreaHeight = height;
        OnPropertyChanged(nameof(ComposerHeight));
        foreach (var composer in Composers)
        {
            composer.OnComposerHeightChanged();
        }

        FitComposers(keepOpen: Composers.FirstOrDefault(composer => composer.IsActive));
        UpdateDraftOverflow();
    }

    private async Task StartNewMessageAsync()
    {
        // Send from the account being looked at; in the unified inbox, as chosen in Settings
        var accountId = NewMessageSender.Choose(
            _settings,
            _accounts,
            SelectedFolder is { Kind: SidebarItemKind.Folder } folder ? folder.AccountId : null,
            SelectedMessage?.AccountId);

        await OpenComposerAsync("New message", ComposeDraft.Empty, string.Empty, [], accountId, sourceKey: null, Guid.NewGuid(), isStored: false);
    }

    private async Task StartReplyAsync(bool replyAll)
    {
        var original = await LoadSelectedMessageAsync();
        var account = original == null ? null : FindAccount(original.AccountId);
        if (original == null || account == null)
            return;

        await OpenComposerAsync(
            replyAll ? "Reply all" : "Reply",
            MailComposer.CreateReply(original, account.EmailAddress, replyAll),
            string.Empty,
            [],
            account.Id,
            $"{(replyAll ? "reply-all" : "reply")}:{original.Id}",
            Guid.NewGuid(),
            isStored: false,
            notice: original.ReplyTo is { Count: > 0 } addresses && addresses.Any(a => !a.Equals(original.From))
                ? "Reply-To differs from the sender. Check the recipient addresses before sending."
                : original.From.IsUnknownSender ? "Unknown sender. Enter a verified recipient address." : null);
    }

    private async Task StartForwardAsync()
    {
        var original = await LoadSelectedMessageAsync();
        if (original == null)
            return;

        // A forward carries the original's attachments, like in Proton Mail
        IReadOnlyList<AttachmentData> attachments = [];
        if (original.HasAttachments && _attachmentService is { } attachmentService)
        {
            try
            {
                attachments = await Task.Run(() => attachmentService.GetAttachmentDataAsync(original.Id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to load attachments to forward: {ex.GetType().Name}");
                StatusText = "Forwarding without the attachments: they can't be loaded while offline";
            }
        }

        await OpenComposerAsync(
            "Forward",
            MailComposer.CreateForward(original),
            string.Empty,
            attachments,
            original.AccountId,
            $"forward:{original.Id}",
            Guid.NewGuid(),
            isStored: false);
    }

    /// <param name="fromAccountId">The account to send from, or null to leave the choice to the user.</param>
    /// <param name="isStored">The draft is already in the local store (restored or picked from Drafts).</param>
    /// <param name="minimized">Open as a bar only, e.g. drafts restored at startup.</param>
    private async Task OpenComposerAsync(
        string title,
        ComposeDraft draft,
        string bcc,
        IReadOnlyList<AttachmentData> attachments,
        Guid? fromAccountId,
        string? sourceKey,
        Guid draftId,
        bool isStored,
        bool minimized = false, string? notice = null)
    {
        // A new draft sends the expanded one back to the strip; get its last typing before its editor goes
        if (!await FlushExpandedAsync()) return;

        // Replying to the same message again, or opening a draft already open, brings that draft back
        if (Composers.FirstOrDefault(composer =>
                composer.DraftId == draftId || (!isStored && sourceKey != null && composer.SourceKey == sourceKey)) is { } existing)
        {
            SetDraftMinimized(existing, false);
            return;
        }

        var accounts = _accounts
            .Select(account => new AccountOption(
                account.Id,
                $"{account.DisplayName} <{account.EmailAddress.Address}>",
                _accountBrushes.GetValueOrDefault(account.Id, Brushes.Transparent)))
            .ToList();

        var composer = new ComposerViewModel(
            this,
            draftId,
            isStored,
            title,
            draft,
            bcc,
            attachments,
            accounts,
            accounts.FirstOrDefault(option => option.Id == fromAccountId),
            sourceKey)
        {
            IsMinimized = minimized,
            Error = notice,
        };

        // A new draft goes into the strip, so a centred one steps back into it too
        foreach (var expanded in Composers.Where(other => other.IsExpanded))
        {
            expanded.IsExpanded = false;
        }

        Composers.Insert(0, composer);
        if (!minimized)
        {
            FitComposers(keepOpen: composer);
            Activate(composer);
        }

        OnExpandedComposerChanged();
    }

    public void SetDraftMinimized(ComposerViewModel composer, bool minimized)
    {
        if (minimized)
        {
            composer.IsExpanded = false;
            composer.IsMinimized = true;
        }
        else
        {
            composer.IsMinimized = false;
            FitComposers(keepOpen: composer);
            Activate(composer);
        }

        OnExpandedComposerChanged();
    }

    public async Task SetDraftMinimizedAsync(ComposerViewModel composer, bool minimized)
    {
        if (minimized)
        {
            if (!await composer.FlushEditorAsync()) return;
            if (!Composers.Contains(composer))
                return;
        }

        SetDraftMinimized(composer, minimized);
    }

    /// <summary>
    /// Moves a draft to the centre or back to the strip. The expanded view's editor is thrown away when
    /// a draft leaves the centre, and the page reports typing only after a short pause, so the last of
    /// it is fetched first; otherwise collapsing right after typing loses it.
    /// </summary>
    public async Task SetDraftExpandedAsync(ComposerViewModel composer, bool expanded)
    {
        if (!await composer.FlushEditorAsync() || (ExpandedComposer != composer && !await FlushExpandedAsync()))
            return;
        if (!Composers.Contains(composer))
            return;

        SetDraftExpanded(composer, expanded);
    }

    private void SetDraftExpanded(ComposerViewModel composer, bool expanded)
    {
        foreach (var other in Composers.Where(other => other != composer))
        {
            other.IsExpanded = false;
        }

        composer.IsMinimized = false;
        composer.IsExpanded = expanded;
        if (!expanded)
        {
            FitComposers(keepOpen: composer);
        }

        Activate(composer);
        OnExpandedComposerChanged();
    }

    /// <summary>
    /// Takes the composer off the screen. What happens to the stored draft is up to the caller.
    /// </summary>
    private void RemoveComposer(ComposerViewModel composer)
    {
        var wasActive = composer.IsActive;
        Composers.Remove(composer);

        if (wasActive && Composers.FirstOrDefault(other => !other.IsMinimized) is { } next)
        {
            Activate(next);
        }

        OnExpandedComposerChanged();
    }

    public void Activate(ComposerViewModel composer)
    {
        foreach (var other in Composers)
        {
            other.IsActive = other == composer;
        }
    }

    /// <summary>
    /// Minimizes the oldest open drafts until the strip fits the window.
    /// </summary>
    private void FitComposers(ComposerViewModel? keepOpen)
    {
        while (StripWidth() > _composerAreaWidth &&
               Composers.LastOrDefault(composer => composer.IsOpenInStrip && composer != keepOpen) is { } oldest)
        {
            oldest.IsMinimized = true;
        }
    }

    private double StripWidth()
    {
        var inStrip = Composers.Where(composer => !composer.IsExpanded).ToList();
        return inStrip.Sum(composer => composer.StripWidth)
               + Math.Max(0, inStrip.Count - 1) * ComposerSpacing
               + 2 * ComposerStripMargin;
    }

    private async Task<bool> FlushExpandedAsync() =>
        ExpandedComposer is not { } expanded || await expanded.FlushEditorAsync();

    public bool HasDraftOverflow { get; private set; }

    public IReadOnlyList<ComposerViewModel> MinimizedDrafts => Composers.Where(c => c.IsMinimized).ToList();

    private void UpdateDraftOverflow()
    {
        HasDraftOverflow = StripWidth() > _composerAreaWidth && Composers.Any(c => c.IsMinimized);
        OnPropertyChanged(nameof(HasDraftOverflow));
        OnPropertyChanged(nameof(MinimizedDrafts));
        foreach (var composer in Composers)
            composer.UpdateStripVisibility();
    }

    private void OnExpandedComposerChanged()
    {
        UpdateDraftOverflow();
        OnPropertyChanged(nameof(ExpandedComposer));
        OnPropertyChanged(nameof(HasExpandedComposer));
        foreach (var composer in Composers)
        {
            composer.OnExpandedComposerChanged();
        }
    }

    public async Task SendDraftAsync(ComposerViewModel draft, bool confirmedRetry = false)
    {
        if (draft.IsSending || _sendService == null)
            return;

        if (draft.SubmissionUncertain && !confirmedRetry)
        {
            draft.ConfirmResend();
            return;
        }

        draft.IsSending = true;
        try
        {
            await SubmitDraftAsync(draft);
        }
        finally
        {
            draft.IsSending = false;
        }
    }

    private async Task SubmitDraftAsync(ComposerViewModel draft)
    {
        if (!await draft.FlushEditorAsync()) return;

        if (!EmailAddressList.TryParse(draft.To, out var to, out var error) ||
            !EmailAddressList.TryParse(draft.Cc, out var cc, out error) ||
            !EmailAddressList.TryParse(draft.Bcc, out var bcc, out error))
        {
            draft.Error = error;
            return;
        }

        if (to.Count + cc.Count + bcc.Count == 0)
        {
            draft.Error = "Add at least one recipient.";
            return;
        }

        var account = draft.FromAccount == null ? null : FindAccount(draft.FromAccount.Id);
        if (account == null)
        {
            draft.Error = "Choose an account to send from.";
            return;
        }

        // The account's address is stored without a name; the name lives on the account
        var from = new EmailAddress(account.EmailAddress.Address, account.DisplayName);

        // What goes out is stored first, with the Message-Id it goes out under, so a draft whose
        // sending had no known outcome comes back marked as possibly sent, even after a restart
        var drafts = _draftService;
        if (drafts != null && !await SaveLocallyAsync(draft))
        {
            draft.Error = "Could not save the draft before sending. Check local storage and try again.";
            return;
        }

        var sentVersion = draft.ChangeVersion;
        var messageId = draft.SendMessageId ?? $"{Guid.NewGuid():N}@{account.EmailAddress.Address[(account.EmailAddress.Address.IndexOf('@') + 1)..]}";
        if (drafts != null && !await RunDraftStoreAsync(() => Task.Run(() => drafts.RecordSendAttemptAsync(draft.DraftId, messageId))))
        {
            draft.Error = "Could not save the draft before sending. Check local storage and try again.";
            return;
        }
        draft.SendMessageId = messageId;

        var message = new OutgoingMailMessage(
            from,
            to,
            cc,
            bcc,
            draft.Subject.Trim(),
            draft.BodyText,
            draft.InReplyTo,
            draft.References,
            draft.Attachments.Select(attachment => attachment.Data).ToList(),
            draft.BodyHtml,
            messageId);

        draft.Error = null;
        StatusText = "Sending...";

        MailSendResult result;
        try
        {
            // Once the server has it, the draft is done for, before the Sent copy is even tried
            result = await Task.Run(() => _sendService!.SendAsync(account.Id, message,
                accepted: drafts == null ? null : () => RunDraftStoreAsync(() => drafts.DiscardAsync(draft.DraftId))));
        }
        catch (SubmissionUncertainException ex)
        {
            draft.SubmissionUncertain = true;
            draft.Error = ex.Message;
            StatusText = "Sending status unknown";
            SaveEditsMadeWhileSending(draft);
            return;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Send error: {ex.GetType().Name}");
            draft.Error = "Sending failed. Check your account and connection.";
            StatusText = "Sending failed";
            draft.SendMessageId = null;
            if (drafts != null)
                await RunDraftStoreAsync(() => Task.Run(() => drafts.RecordSendAttemptAsync(draft.DraftId, null)));
            SaveEditsMadeWhileSending(draft);
            return;
        }

        RemoveComposer(draft);
        _ = RememberLastSentFromAsync(account.EmailAddress.Address);
        _ = DeleteStoredDraftAsync(draft);
        StatusText = result.SavedToSentFolder
            ? "Message sent"
            : "Message sent, but a copy could not be saved to Sent";

        // Typing went on while it was sending: that goes into a new draft rather than away
        if (draft.ChangeVersion != sentVersion)
        {
            var edited = draft.GetContent();
            var newId = Guid.NewGuid();
            await OpenComposerAsync(
                "New message",
                new ComposeDraft(edited.To, edited.Cc, edited.Subject, edited.Body, edited.InReplyTo, edited.References, edited.BodyHtml),
                edited.Bcc,
                edited.Attachments ?? [],
                edited.AccountId,
                sourceKey: null,
                newId,
                isStored: false);
            Composers.FirstOrDefault(composer => composer.DraftId == newId)?.MarkEdited();
            StatusText += ". Changes made while it was sending are in a new draft.";
        }

        // Pull the Sent copy into the local store, keeping the send result visible afterwards
        // The worker waits for a sync already in progress, then runs a fresh one
        if (_syncWorker != null)
        {
            _statusAfterNextSync = StatusText;
            await _syncWorker.SyncNowAsync();
        }
    }

    /// <summary>
    /// An autosave that came up during sending was skipped; save what was typed now that it is over.
    /// </summary>
    private void SaveEditsMadeWhileSending(ComposerViewModel draft)
    {
        if (draft.HasUnsavedChanges)
            ScheduleDraftSave(draft);
    }

    private async Task<MailMessage?> LoadSelectedMessageAsync()
    {
        var selected = SelectedMessage;
        if (selected == null || _messageRepository == null)
            return null;

        var messageRepository = _messageRepository;
        var message = await Task.Run(() => messageRepository.GetByIdAsync(selected.Id));
        if (message != null && message.Download != MessageDownload.Complete)
        {
            StatusText = "Download the original message before replying or forwarding.";
            return null;
        }
        return message;
    }

    private MailAccount? FindAccount(Guid accountId)
    {
        return _accounts.FirstOrDefault(account => account.Id == accountId);
    }
}
