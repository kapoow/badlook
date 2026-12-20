using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <param name="Pushed">Drafts brought up to date on the server (uploaded or removed).</param>
/// <param name="Remaining">Drafts still waiting for the server.</param>
public sealed record DraftPushResult(int Pushed, int Remaining);

/// <summary>A draft opened for editing, with all of its attachments.</summary>
public sealed record OpenedDraft(Draft Draft, IReadOnlyList<AttachmentData> Attachments);

/// <summary>
/// Drafts: saved locally first, then copied to the account's Drafts folder, replacing the
/// previous copy. Server work that fails (offline) stays pending and is retried by the next sync.
/// </summary>
public sealed class MailDraftService
{
    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IDraftRepository _draftRepository;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;
    private readonly MailAttachmentService? _attachmentService;

    // One server update at a time, so two uploads of a draft can't leave the older one behind
    private readonly SemaphoreSlim _serverLock = new(1, 1);

    public MailDraftService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailMessageRepository messageRepository,
        IDraftRepository draftRepository,
        IMailServerConnector connector,
        ICredentialStore credentialStore,
        MailAttachmentService? attachmentService = null)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _messageRepository = messageRepository;
        _draftRepository = draftRepository;
        _connector = connector;
        _credentialStore = credentialStore;
        _attachmentService = attachmentService;
    }

    /// <summary>
    /// Saves the draft locally as a new revision (creating it if needed). Fast; no network.
    /// </summary>
    public Task SaveAsync(DraftContent content, CancellationToken cancellationToken = default)
    {
        return _draftRepository.SaveContentAsync(content, cancellationToken);
    }

    public Task<IReadOnlyList<AttachmentData>> ListAttachmentsAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        return _draftRepository.ListAttachmentsAsync(draftId, cancellationToken);
    }

    public Task<IReadOnlyList<Draft>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        return _draftRepository.ListOpenAsync(cancellationToken);
    }

    /// <summary>
    /// Closed drafts of the account that only exist locally so far (not yet uploaded).
    /// </summary>
    public Task<IReadOnlyList<Draft>> ListLocalOnlyAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        return _draftRepository.ListClosedByAccountAsync(accountId, cancellationToken);
    }

    /// <summary>Drafts that could lose content if this account is removed from this computer.</summary>
    public async Task<HashSet<Guid>> GetDraftsAtRiskAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var open = await _draftRepository.ListOpenAsync(cancellationToken);
        var closed = await _draftRepository.ListClosedByAccountAsync(accountId, cancellationToken);
        var ids = new HashSet<Guid>();
        foreach (var draft in open.Where(d => d.AccountId == accountId).Concat(closed))
        {
            if (!await ServerCopyHoldsAllAsync(draft, cancellationToken))
                ids.Add(draft.Id);
        }
        return ids;
    }

    /// <summary>
    /// Marks the draft open again (e.g. picked from the Drafts folder) and returns it with its attachments.
    /// It is marked open only once all of it has been read, so a failed read can't open part of it.
    /// </summary>
    public async Task<OpenedDraft?> ReopenAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var draft = await _draftRepository.GetAsync(id, cancellationToken);
        if (draft == null || draft.IsDeleted)
            return null;

        var attachments = await _draftRepository.ListAttachmentsAsync(id, cancellationToken);
        if ((await _draftRepository.GetAsync(id, cancellationToken))?.Revision != draft.Revision)
            throw new InvalidOperationException("The draft changed while it was being opened.");

        await _draftRepository.SetOpenAsync(id, true, cancellationToken);
        return new OpenedDraft(draft with { IsOpen = true }, attachments);
    }

    /// <summary>
    /// Continues a draft from its copy in a Drafts folder: Badlook's local draft when there is one,
    /// otherwise a new local draft. A draft written in another mail program is replaced on the
    /// server by this one once it is saved.
    /// </summary>
    public async Task<OpenedDraft?> OpenFromMessageAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var message = await _messageRepository.GetByIdAsync(messageId, cancellationToken);
        if (message == null || message.Download != MessageDownload.Complete)
            return null;

        var local = await _draftRepository.GetBySourceAsync(message.FolderId, message.ImapUid, message.UidValidity, cancellationToken);
        if (local != null)
            return await ReopenAsync(local.Id, cancellationToken);

        // A competing edit may share the header with an entirely different local working copy.
        var id = message.DraftId is { } tag && await _draftRepository.GetAsync(tag, cancellationToken) == null
            ? tag : Guid.NewGuid();
        var draft = new Draft(
            id,
            message.AccountId,
            EmailAddressList.Format(message.To),
            EmailAddressList.Format(message.Cc),
            EmailAddressList.Format(message.Bcc),
            message.Subject,
            MailComposer.GetPlainTextBody(message),
            message.InReplyTo,
            message.References ?? [],
            SourceKey: null,
            IsOpen: true,
            Revision: 0,
            UploadedRevision: 0,
            UploadedFolderId: message.FolderId,
            ReplacesFolderId: message.FolderId,
            ReplacesUid: message.ImapUid,
            IsDeleted: false,
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(message.BodyHtml) ? null : MailHtml.ExtractBody(message.BodyHtml),
            ReplacesUidValidity: message.UidValidity);

        // The server copy's attachments carry over; throws if they can't be fetched (offline)
        var attachments = message.HasAttachments && _attachmentService != null
            ? await _attachmentService.GetAttachmentDataAsync(message.Id, cancellationToken)
            : [];

        await _draftRepository.AddAsync(draft, attachments, cancellationToken);
        return new OpenedDraft(draft with { HasAttachments = attachments.Count > 0 }, attachments);
    }

    /// <summary>
    /// The composer was closed. A draft whose server copy holds all of it then only lives in the Drafts
    /// folder; otherwise it is kept locally (and uploaded, if it still needs that).
    /// </summary>
    public async Task CloseAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var draft = await _draftRepository.GetAsync(id, cancellationToken);
        if (draft == null || draft.IsDeleted)
            return;

        if (await ServerCopyHoldsAllAsync(draft, cancellationToken))
        {
            await _draftRepository.DeleteAsync(id, cancellationToken);
        }
        else
        {
            await _draftRepository.SetOpenAsync(id, false, cancellationToken);
        }
    }

    /// <summary>
    /// Whether the draft can be opened again from its server copy as it is now: the copy is stored here in
    /// full (not too large to fetch, not removed by another program) and shows the same recipients, subject
    /// and attachments. A server copy leaves out half-typed addresses, so a draft with those stays local.
    /// </summary>
    private async Task<bool> ServerCopyHoldsAllAsync(Draft draft, CancellationToken cancellationToken)
    {
        if (draft.NeedsUpload || draft.AccountId is not { } accountId || draft.ReplacesFolderId is not { } folderId
            || draft.ReplacesUid is not { } uid || draft.ReplacesUidValidity == 0 || draft.SendMessageId != null)
            return false;

        var state = await _folderRepository.GetSyncStateAsync(folderId, cancellationToken);
        if (state?.UidValidity != draft.ReplacesUidValidity)
            return false;

        var copy = await _messageRepository.GetByImapUidAsync(accountId, folderId, uid, cancellationToken);
        if (copy is not { Download: MessageDownload.Complete } || copy.UidValidity != draft.ReplacesUidValidity)
            return false;

        // Unedited fields came straight from this immutable message, even without a Badlook header.
        if (draft.Revision != 0)
        {
            if (draft.Subject != draft.Subject.Trim() || copy.Subject != draft.Subject)
                return false;

            foreach (var field in new[] { draft.To, draft.Cc, draft.Bcc })
            {
                if (!EmailAddressList.TryParse(field, out _, out _))
                    return false;
            }

            if (EmailAddressList.Format(copy.To) != EmailAddressList.Format(EmailAddressList.ParseValid(draft.To))
                || EmailAddressList.Format(copy.Cc) != EmailAddressList.Format(EmailAddressList.ParseValid(draft.Cc))
                || EmailAddressList.Format(copy.Bcc) != EmailAddressList.Format(EmailAddressList.ParseValid(draft.Bcc)))
                return false;
        }

        var local = await _draftRepository.ListAttachmentsAsync(draft.Id, cancellationToken);
        var stored = _attachmentService == null ? [] : await _attachmentService.ListStoredAsync(copy.Id, cancellationToken);
        return stored.Select(attachment => (attachment.FileName, attachment.Size))
            .SequenceEqual(local.Select(attachment => (attachment.FileName, attachment.Size)));
    }

    /// <summary>
    /// Records that the draft is about to be sent under <paramref name="messageId"/>, so it shows as possibly
    /// sent if Badlook stops before the outcome is known; null once it is known not to have been sent.
    /// </summary>
    public Task RecordSendAttemptAsync(Guid id, string? messageId, CancellationToken cancellationToken = default) =>
        _draftRepository.SetSendAttemptAsync(id, messageId, cancellationToken);

    /// <summary>
    /// Deletes the draft (discarded, or sent). Its server copy is removed by <see cref="TryPushAsync"/> or the next sync.
    /// A draft with an account is kept marked deleted until then even without a known copy: an upload may be
    /// under way, and its confirmed UID will be recorded on the deleted row.
    /// </summary>
    public async Task DiscardAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var draft = await _draftRepository.GetAsync(id, cancellationToken);
        if (draft == null)
            return;

        if (draft.HasServerCopy || draft.AccountId != null)
        {
            await _draftRepository.MarkDeletedAsync(id, cancellationToken);
        }
        else
        {
            await _draftRepository.DeleteAsync(id, cancellationToken);
        }
    }

    /// <summary>
    /// Brings the draft's server copy up to date now (upload, or removal of a deleted draft).
    /// Returns false if it stays pending (offline, no Drafts folder known yet). Never throws.
    /// </summary>
    public async Task<bool> TryPushAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _serverLock.WaitAsync(cancellationToken);
        try
        {
            await using var connections = new ConnectionCache(this, borrowed: null);
            var draft = await _draftRepository.GetAsync(id, cancellationToken);
            return draft == null || await PushAsync(draft, connections, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Draft {id} stays pending: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            _serverLock.Release();
        }
    }

    /// <summary>
    /// Pushes the account's pending drafts over an open connection (during sync).
    /// </summary>
    public async Task<DraftPushResult> PushPendingAsync(
        MailAccount account,
        IMailServerConnection connection,
        CancellationToken cancellationToken = default)
    {
        await _serverLock.WaitAsync(cancellationToken);
        try
        {
            await using var connections = new ConnectionCache(this, (account.Id, connection));
            var drafts = await _draftRepository.ListPendingByAccountAsync(account.Id, cancellationToken);
            var pushed = 0;
            var remaining = 0;

            foreach (var draft in drafts)
            {
                try
                {
                    if (await PushAsync(draft, connections, cancellationToken))
                    {
                        pushed++;
                    }
                    else
                    {
                        remaining++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.WriteLine($"  Draft {draft.Id} stays pending: {ex.GetType().Name}");
                    remaining++;
                }
            }

            return new DraftPushResult(pushed, remaining);
        }
        finally
        {
            _serverLock.Release();
        }
    }

    private async Task<bool> PushAsync(Draft draft, ConnectionCache connections, CancellationToken cancellationToken)
    {
        if (draft.IsDeleted)
        {
            if (draft.ReplacesFolderId is { } source && draft.ReplacesUid is { } uid)
                await RemoveFromServerAsync(source, draft, uid, connections, cancellationToken);

            await _draftRepository.DeleteAsync(draft.Id, cancellationToken);
            return true;
        }

        if (!draft.NeedsUpload)
            return true;

        var account = await _accountRepository.GetByIdAsync(draft.AccountId!.Value, cancellationToken);
        var folder = account == null
            ? null
            : await _folderRepository.GetByRoleAsync(account.Id, MailFolderRole.Drafts, cancellationToken);
        if (account == null || folder == null)
        {
            Console.WriteLine($"Draft {draft.Id} stays local: no Drafts folder known for its account yet");
            return false;
        }

        var connection = await connections.GetAsync(account, cancellationToken);
        if (connection == null)
            return false;

        var validity = await ExpectedValidityAsync(folder, draft, cancellationToken);

        if (draft.ReplacesFolderId is { } otherFolder && otherFolder != folder.Id && draft.ReplacesUid is { } oldUid)
            await RemoveFromServerAsync(otherFolder, draft, oldUid, connections, cancellationToken);

        // Text and attachments of one revision: a save in between bumps the revision, so read again then
        var attachments = await _draftRepository.ListAttachmentsAsync(draft.Id, cancellationToken);
        var reread = await _draftRepository.GetAsync(draft.Id, cancellationToken);
        if (reread == null || reread.Revision != draft.Revision || reread.AccountId != draft.AccountId || reread.IsDeleted)
            return reread == null || await PushAsync(reread, connections, cancellationToken);

        var result = await connection.SaveDraftAsync(
            folder.FullName, validity,
            ToOutgoingMessage(draft, account, attachments),
            draft.Id,
            draft.ReplacesFolderId == folder.Id ? draft.ReplacesUid : null,
            cancellationToken);

        // Record the confirmed predecessor before fetching the mirror, which can fail independently.
        await _draftRepository.MarkUploadedAsync(draft.Id, draft.Revision, folder.Id, result.Uid, validity, cancellationToken);
        await UpdateLocalCopyAsync(account, folder, validity, connection, result, cancellationToken);
        Console.WriteLine("Saved draft to the folder of the account");

        // A closed draft lives on in the Drafts folder once the server has all of it
        var current = await _draftRepository.GetAsync(draft.Id, cancellationToken);
        if (current is { IsOpen: false, IsDeleted: false } && await ServerCopyHoldsAllAsync(current, cancellationToken))
        {
            await _draftRepository.DeleteAsync(draft.Id, cancellationToken);
        }

        return true;
    }

    private async Task<uint> ExpectedValidityAsync(MailFolder folder, Draft draft, CancellationToken token)
    {
        var state = await _folderRepository.GetSyncStateAsync(folder.Id, token);
        if (state == null || state.UidValidity == 0 ||
            (draft.ReplacesFolderId == folder.Id && draft.ReplacesUid != null &&
             draft.ReplacesUidValidity != state.UidValidity))
            throw new InvalidOperationException("Draft folder identity is uncertain.");
        return state.UidValidity;
    }

    private async Task RemoveFromServerAsync(
        Guid folderId,
        Draft draft,
        uint uid,
        ConnectionCache connections,
        CancellationToken cancellationToken)
    {
        var folder = await _folderRepository.GetByIdAsync(folderId, cancellationToken);
        var account = folder == null ? null : await _accountRepository.GetByIdAsync(folder.AccountId, cancellationToken);
        if (folder == null || account == null)
            return; // Gone locally, so nothing left to clean up

        var connection = await connections.GetAsync(account, cancellationToken)
                         ?? throw new InvalidOperationException($"No credentials configured for {account.EmailAddress.Address}.");

        var validity = await ExpectedValidityAsync(folder, draft, cancellationToken);
        await connection.DeleteMessageAsync(folder.FullName, validity, uid, cancellationToken);
        await _messageRepository.DeleteByUidsAsync(folder.Id, [uid], cancellationToken);
    }

    /// <summary>
    /// Mirrors the server change in the local Drafts folder right away, instead of waiting for a sync.
    /// </summary>
    private async Task UpdateLocalCopyAsync(
        MailAccount account,
        MailFolder folder,
        uint validity,
        IMailServerConnection connection,
        DraftSaveResult result,
        CancellationToken cancellationToken)
    {
        await _messageRepository.DeleteByUidsAsync(folder.Id, result.RemovedUids, cancellationToken);

        await foreach (var remote in connection.FetchMessagesAsync(folder.FullName, validity, [result.Uid], cancellationToken))
        {
            var message = RemoteMessageMapping.ToLocal(remote, account.Id, folder.Id) with { UidValidity = validity };
            await _messageRepository.UpsertAsync(message, cancellationToken);
            if (_attachmentService != null)
            {
                await _attachmentService.StoreAsync(message.Id, remote.Attachments, cancellationToken);
            }
        }
    }

    private static OutgoingMailMessage ToOutgoingMessage(Draft draft, MailAccount account, IReadOnlyList<AttachmentData> attachments)
    {
        // Half-typed recipients are kept in the local draft but left out of the server copy
        return new OutgoingMailMessage(
            new EmailAddress(account.EmailAddress.Address, account.DisplayName),
            EmailAddressList.ParseValid(draft.To),
            EmailAddressList.ParseValid(draft.Cc),
            EmailAddressList.ParseValid(draft.Bcc),
            draft.Subject.Trim(),
            draft.Body,
            draft.InReplyTo,
            draft.References,
            attachments,
            draft.BodyHtml);
    }

    /// <summary>
    /// Connections opened while pushing, one per account; a borrowed one (from sync) is not closed here.
    /// </summary>
    private sealed class ConnectionCache(MailDraftService service, (Guid AccountId, IMailServerConnection Connection)? borrowed) : IAsyncDisposable
    {
        private readonly Dictionary<Guid, IMailServerConnection> _opened = [];

        public async Task<IMailServerConnection?> GetAsync(MailAccount account, CancellationToken cancellationToken)
        {
            if (borrowed is { } loan && loan.AccountId == account.Id)
                return loan.Connection;

            if (_opened.TryGetValue(account.Id, out var existing))
                return existing;

            var credentials = await service._credentialStore.GetAsync(account, cancellationToken);
            if (credentials == null)
            {
                Console.WriteLine("Drafts for the account stay local: no credentials configured");
                return null;
            }

            var connection = await service._connector.ConnectAsync(account, credentials, cancellationToken);
            _opened[account.Id] = connection;
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var connection in _opened.Values)
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    // Cleanup must neither undo a confirmed upload nor skip other owned connections.
                    Console.WriteLine($"Draft connection cleanup failed: {ex.GetType().Name}");
                }
            }

            _opened.Clear();
        }
    }
}
