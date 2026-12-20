using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using Badlook.Sync;

namespace Badlook.UI.ViewModels;

// Saving drafts: locally a moment after typing stops, then to the account's Drafts folder
public partial class MainWindowViewModel
{
    private static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1.5);

    // A draft with large attachments is uploaded whole on every save, so only after a longer pause
    private static readonly TimeSpan LargeDraftUploadDelay = TimeSpan.FromSeconds(30);
    private const long LargeDraftBytes = 1024 * 1024;

    private MailDraftService? _draftService;

    // Every change to stored drafts goes through here, so a late autosave can't
    // bring back a draft that was just sent or deleted
    private readonly SemaphoreSlim _draftStoreLock = new(1, 1);

    public ICommand EditDraftCommand { get; }

    /// <summary>
    /// Called by a composer on every edit; saves once typing pauses.
    /// </summary>
    public void ScheduleDraftSave(ComposerViewModel composer)
    {
        if (_draftService == null)
            return;

        _ = SaveAfterPauseAsync(composer, composer.ChangeVersion);
    }

    private async Task SaveAfterPauseAsync(ComposerViewModel composer, int version)
    {
        await Task.Delay(AutosaveDelay);

        // A newer edit has scheduled its own save; a sent or closed draft is handled elsewhere
        if (composer.ChangeVersion != version || composer.IsSending || !Composers.Contains(composer))
            return;

        if (!await SaveLocallyAsync(composer))
            return;

        if (composer.AttachmentBytes > LargeDraftBytes)
        {
            composer.SaveStatus = "Saved on this computer";
            await Task.Delay(LargeDraftUploadDelay);
            if (composer.ChangeVersion != version || composer.IsSending || !Composers.Contains(composer))
                return;
        }

        await UploadAsync(composer);
    }

    private async Task UploadAsync(ComposerViewModel composer)
    {
        var service = _draftService;
        if (service == null)
            return;

        // Without a sender there is no Drafts folder to save to yet
        if (composer.FromAccount is not { } account)
        {
            composer.SaveStatus = "Saved on this computer";
            return;
        }

        var uploaded = await Task.Run(() => service.TryPushAsync(composer.DraftId));
        composer.SaveStatus = uploaded
            ? $"Saved to Drafts {DateTime.Now:HH:mm}"
            : "Saved on this computer";

        await RefreshDraftsFolderAsync(account.Id);
    }

    private async Task<bool> SaveLocallyAsync(ComposerViewModel composer)
    {
        var service = _draftService;
        if (service == null)
            return false;

        await _draftStoreLock.WaitAsync();
        try
        {
            if (!composer.HasUnsavedChanges)
                return true;

            var version = composer.ChangeVersion;
            var content = composer.GetContent();
            await Task.Run(() => service.SaveAsync(content));
            composer.MarkSaved(version);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save draft: {ex.GetType().Name}");
            composer.SaveStatus = "Could not save draft";
            return false;
        }
        finally
        {
            _draftStoreLock.Release();
        }
    }

    /// <summary>
    /// Closes the composer and keeps the draft: in the Drafts folder, or locally until it can be uploaded.
    /// </summary>
    public async Task CloseDraftAsync(ComposerViewModel composer)
    {
        if (composer.IsSending)
            return;

        if (!await composer.FlushEditorAsync()) return;
        if (!composer.HasContent)
        {
            RemoveComposer(composer);
            return;
        }

        if (_draftService is not { } service || !await SaveLocallyAsync(composer) || composer.HasUnsavedChanges)
        {
            composer.Error = "Draft still open. Check local storage and try saving again.";
            return;
        }
        if (composer.IsSending || !Composers.Contains(composer)) return;
        if (!await RunDraftStoreAsync(() => service.CloseAsync(composer.DraftId)))
        {
            composer.Error = StatusText = "Draft saved locally, but could not be closed. Try again.";
            return;
        }
        if (composer.IsSending || composer.HasUnsavedChanges || !Composers.Contains(composer)) return;
        RemoveComposer(composer);
        StatusText = "Draft saved";
        _ = PushDraftAsync(composer.DraftId, composer.FromAccount?.Id);
    }

    /// <summary>
    /// Closes the composer and deletes the draft, here and on the server.
    /// </summary>
    public async Task DiscardDraftAsync(ComposerViewModel composer)
    {
        if (composer.IsSending)
            return;

        RemoveComposer(composer);
        if (await DeleteStoredDraftAsync(composer))
        {
            StatusText = "Draft deleted";
        }
    }

    /// <summary>
    /// Deletes the stored draft behind a composer (discarded or sent). Returns false if there was none.
    /// </summary>
    private async Task<bool> DeleteStoredDraftAsync(ComposerViewModel composer)
    {
        if (_draftService is not { } service)
            return false;

        var deleted = false;
        await RunDraftStoreAsync(async () =>
        {
            if (!composer.IsStored)
                return;

            await service.DiscardAsync(composer.DraftId);
            deleted = true;
        });

        if (deleted)
        {
            _ = PushDraftAsync(composer.DraftId, composer.FromAccount?.Id);
        }

        return deleted;
    }

    /// <summary>
    /// Opens the draft selected in a Drafts folder in a composer.
    /// </summary>
    private async Task EditSelectedDraftAsync()
    {
        var selected = SelectedMessage;
        var service = _draftService;
        if (selected is not { IsDraft: true } || service == null)
            return;

        // All of it or nothing: a draft opened without its attachments would lose them at the next save
        OpenedDraft? opened = null;
        var read = await RunDraftStoreAsync(async () =>
        {
            opened = selected.IsLocalDraft
                ? await Task.Run(() => service.ReopenAsync(selected.DraftId!.Value))
                : await Task.Run(() => service.OpenFromMessageAsync(selected.Id));
        });

        if (!read || opened == null)
        {
            StatusText = "This draft can't be opened right now";
            return;
        }

        if (Composers.FirstOrDefault(composer => composer.DraftId == opened.Draft.Id) is { } open)
            SetDraftMinimized(open, false);
        else
            await OpenStoredDraftAsync(opened.Draft, opened.Attachments, minimized: false);
    }

    /// <summary>
    /// Reopens the drafts that were open when Badlook last closed, minimized so they don't cover the mail.
    /// </summary>
    internal async Task RestoreOpenDraftsAsync(long remainingBytes = AttachmentFiles.DraftLimit)
    {
        if (_draftService is not { } service)
            return;

        IReadOnlyList<Draft> drafts;
        try
        {
            drafts = await Task.Run(() => service.ListOpenAsync());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to restore drafts: {ex.GetType().Name}");
            return;
        }

        // Never defer a draft that has no folder from which the user can reopen it.
        var deferred = false;
        foreach (var draft in drafts)
        {
            if (draft.AttachmentBytes > remainingBytes && Folders.Any(f =>
                f.AccountId == draft.AccountId && f.Role == MailFolderRole.Drafts && f.IsSelectable))
            {
                deferred = true;
                continue;
            }
            try
            {
                var opened = await Task.Run(() => service.ReopenAsync(draft.Id));
                if (opened != null)
                {
                    remainingBytes = Math.Max(0, remainingBytes - opened.Attachments.Sum(a => a.Size));
                    await OpenStoredDraftAsync(opened.Draft, opened.Attachments, minimized: true);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to restore a draft: {ex.GetType().Name}");
                StatusText = "Could not restore a draft. Try opening it from Drafts.";
            }
        }
        if (deferred)
            StatusText = "Some large drafts are available in Drafts. Open them there to continue editing.";
    }

    private async Task<IReadOnlyList<Draft>> ListDraftsWithoutComposerAsync(MailDraftService service, Guid accountId)
    {
        var closed = await Task.Run(() => service.ListLocalOnlyAsync(accountId));
        // A failed restore still has an open row. Keep it reachable for a retry without restarting.
        var open = await Task.Run(() => service.ListOpenAsync());
        var visible = Composers.Select(c => c.DraftId).ToHashSet();
        return closed.Concat(open.Where(d => d.AccountId == accountId))
            .Where(d => !visible.Contains(d.Id)).DistinctBy(d => d.Id).ToList();
    }

    private async Task OpenStoredDraftAsync(Draft draft, IReadOnlyList<AttachmentData> attachments, bool minimized)
    {
        await OpenComposerAsync(
            "Draft",
            new ComposeDraft(draft.To, draft.Cc, draft.Subject, draft.Body, draft.InReplyTo, draft.References, draft.BodyHtml),
            draft.Bcc,
            attachments,
            draft.AccountId,
            draft.SourceKey,
            draft.Id,
            isStored: true,
            minimized,
            draft.SendMessageId == null ? null : "This message may already have been sent. Check Sent before sending it again.");

        // Sending again asks first, and goes out under the same Message-Id
        if (draft.SendMessageId != null && Composers.FirstOrDefault(composer => composer.DraftId == draft.Id) is { } composer)
        {
            composer.SubmissionUncertain = true;
            composer.SendMessageId = draft.SendMessageId;
        }
    }

    /// <summary>
    /// Saves what is still unsaved in open drafts, locally. Called when the app exits.
    /// </summary>
    private async Task<bool> SaveOpenDraftsAsync()
    {
        foreach (var composer in Composers.ToList())
        {
            // The editor reports typing with a delay; get the last of it before deciding what to save
            if (!await composer.FlushEditorAsync())
            {
                StatusText = "Could not read a draft. Check the editor before closing Badlook.";
                return false;
            }
            if (composer.IsSending)
            {
                StatusText = "Wait for sending to finish before closing Badlook.";
                return false;
            }
            if (composer.HasUnsavedChanges && !await SaveLocallyAsync(composer))
            {
                StatusText = composer.Error = "Unsaved draft. Check the sender and local storage, then retry or discard.";
                return false;
            }
        }
        return !Composers.Any(c => c.HasUnsavedChanges || c.IsSending);
    }

    private async Task PushDraftAsync(Guid draftId, Guid? accountId)
    {
        if (_draftService is not { } service)
            return;

        await Task.Run(() => service.TryPushAsync(draftId));
        if (accountId is { } id)
        {
            await RefreshDraftsFolderAsync(id);
        }
    }

    private async Task<bool> RunDraftStoreAsync(Func<Task> action)
    {
        await _draftStoreLock.WaitAsync();
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Draft update failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            _draftStoreLock.Release();
        }
    }

    /// <summary>
    /// Reloads the message list if it is showing the account's Drafts folder.
    /// </summary>
    private async Task RefreshDraftsFolderAsync(Guid accountId)
    {
        if (SelectedFolder is { Kind: SidebarItemKind.Folder, Role: MailFolderRole.Drafts } folder && folder.AccountId == accountId)
        {
            await LoadMessagesAsync(folder, SelectedMessage?.Id, refresh: true);
        }
    }

    /// <summary>
    /// Drafts that so far only exist on this computer, shown in the Drafts folder in place of
    /// any older server copy.
    /// </summary>
    internal static List<MessageListItemViewModel> MergeLocalDrafts(
        IEnumerable<MessageListItemViewModel> serverItems,
        IReadOnlyList<Draft> localDrafts,
        Func<Draft, MessageListItemViewModel> toItem)
    {
        var sources = localDrafts
            .Where(d => d.ReplacesFolderId != null && d.ReplacesUid != null && d.ReplacesUidValidity != 0)
            .Select(d => (d.ReplacesFolderId!.Value, d.ReplacesUid!.Value, d.ReplacesUidValidity))
            .ToHashSet();
        var visible = localDrafts.Select(toItem)
            .Concat(serverItems.Where(item => !sources.Contains((item.FolderId, item.ImapUid, item.UidValidity))))
            .ToList();
        var competing = visible.Where(item => item.DraftId != null)
            .GroupBy(item => item.DraftId).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        return visible.Select(item => competing.Contains(item.DraftId)
            ? item with { PreviewText = "Multiple versions. " + item.PreviewText }
            : item).ToList();
    }
}
