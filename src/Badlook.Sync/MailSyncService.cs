using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

public readonly record struct PendingPushResult(int Waiting, int Paused)
{
    public const int AttemptLimit = 20;
}

public sealed record AccountSyncFailure(MailAccount Account, string Error);

/// <param name="NewInboxMessages">New messages downloaded into inboxes.</param>
/// <param name="HasChanges">Whether anything in the local store changed (messages, flags, folders).</param>
/// <param name="QueuedFlagChanges">Local flag changes still waiting for the server after this sync.</param>
public sealed record MailSyncResult(
    IReadOnlyList<AccountSyncFailure> Failures,
    int NewInboxMessages,
    bool HasChanges,
    int QueuedFlagChanges)
{
    /// <summary>Messages deferred by the per-folder download limit.</summary>
    public int RemainingMessages { get; init; }

    public int PausedChanges { get; init; }
    public IReadOnlyList<string> FolderFailures { get; init; } = [];
    public IReadOnlyList<SyncConflict> Conflicts { get; init; } = [];
    public bool Succeeded => Failures.Count == 0 && FolderFailures.Count == 0 && Conflicts.Count == 0 && PausedChanges == 0;
}

/// <summary>
/// Pulls folders and messages from each account's mail server into the local store.
/// </summary>
public sealed class MailSyncService
{
    private const int MaxMessagesPerFolder = 200; // Limit to avoid huge downloads

    // Batch the IMAP summaries, then persist each body before requesting the next.
    private const int DownloadBatchSize = 10;

    // Header-only fetches are small; one round trip covers a typical folder
    private const int ListHeaderBatchSize = 250;

    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;
    private readonly MailFlagService _flagService;
    private readonly MailDraftService? _draftService;
    private readonly MailAttachmentService? _attachmentService;
    private readonly MailMoveService? _moveService;

    public MailSyncService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailMessageRepository messageRepository,
        IMailServerConnector connector,
        ICredentialStore credentialStore,
        MailFlagService flagService,
        MailDraftService? draftService = null,
        MailAttachmentService? attachmentService = null,
        MailMoveService? moveService = null)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _messageRepository = messageRepository;
        _connector = connector;
        _credentialStore = credentialStore;
        _flagService = flagService;
        _draftService = draftService;
        _attachmentService = attachmentService;
        _moveService = moveService;
    }

    private sealed class SyncCounters
    {
        public bool RetryPaused;
        public int PausedChanges;
        public void Add(PendingPushResult result)
        {
            QueuedFlagChanges += result.Waiting;
            PausedChanges += result.Paused;
        }
        public bool IncludeHistory;
        public List<string> FolderFailures { get; } = [];
        public List<SyncConflict> Conflicts { get; } = [];
        public int RemainingMessages;
        public int NewInboxMessages;
        public int Changes;
        public int QueuedFlagChanges;
    }

    /// <summary>
    /// Syncs every account. A failing account is recorded in the result and does not stop the others.
    /// </summary>
    public async Task<MailSyncResult> SyncAllAccountsAsync(CancellationToken cancellationToken = default, bool includeHistory = false, bool retryPaused = false)
    {
        var accounts = await _accountRepository.ListAsync(cancellationToken);
        var failures = new List<AccountSyncFailure>();
        var counters = new SyncCounters { IncludeHistory = includeHistory, RetryPaused = retryPaused };

        foreach (var account in accounts)
        {
            try
            {
                await SyncAccountAsync(account, counters, cancellationToken);
            }
            catch (MailboxChangedException)
            {
                // Edited during the sync; the next one uses the new mailbox
                Console.WriteLine("Sync of the account stopped: it now uses another mailbox");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"✗ Sync failed for the account: {ex.GetType().Name}");
                failures.Add(new AccountSyncFailure(account, ex switch
                {
                    MailServerException server => server.Message,
                    MissingPasswordException => "No password saved. Add it under Settings > Accounts.",
                    CredentialStoreUnavailableException => "Unlock the system credential store and retry.",
                    _ => "Could not synchronize. Check your connection and local storage."
                }));
            }
        }

        return new MailSyncResult(failures, counters.NewInboxMessages, counters.Changes > 0, counters.QueuedFlagChanges)
        {
            PausedChanges = counters.PausedChanges,
            FolderFailures = counters.FolderFailures,
            Conflicts = counters.Conflicts,
            RemainingMessages = counters.RemainingMessages
        };
    }

    public Task SyncAccountAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        return SyncAccountAsync(account, new SyncCounters(), cancellationToken);
    }

    private sealed class MissingPasswordException : InvalidOperationException;

    private async Task SyncAccountAsync(MailAccount account, SyncCounters counters, CancellationToken cancellationToken)
    {
        var credentials = await _credentialStore.GetAsync(account, cancellationToken);
        if (credentials == null)
            throw new MissingPasswordException();

        await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);

        // Local changes go up first, so pulling server flags can't undo them
        counters.Add(await _flagService.PushPendingAsync(account, connection, cancellationToken, counters.RetryPaused));
        if (_draftService != null)
        {
            var drafts = await _draftService.PushPendingAsync(account, connection, cancellationToken);
            counters.Changes += drafts.Pushed;
            counters.QueuedFlagChanges += drafts.Remaining;
        }

        // After flag changes, which still address messages at their old place
        if (_moveService != null)
        {
            counters.Add(await _moveService.PushPendingAsync(account, connection, cancellationToken, counters.RetryPaused));
        }

        counters.Changes += await SyncFoldersAsync(account, connection, cancellationToken);
        await SyncAllFolderMessagesAsync(account, connection, counters, cancellationToken);
        counters.Conflicts.AddRange(await _messageRepository.ListConflictsAsync(account.Id, cancellationToken));
    }

    private async Task<int> SyncFoldersAsync(
        MailAccount account,
        IMailServerConnection connection,
        CancellationToken cancellationToken)
    {
        var remoteFolders = await connection.ListFoldersAsync(cancellationToken);
        var before = await _folderRepository.ListByAccountAsync(account.Id, cancellationToken);
        var remote = remoteFolders.GroupBy(folder => folder.FullName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        // A list without the inbox isn't a full one: then no folder counts as gone
        var complete = remoteFolders.Any(folder => folder.Role == MailFolderRole.Inbox || folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase));

        // Record what the server announces now; new folders start without a role. A folder the server no longer
        // has keeps its mail here but takes no role or moves until it comes back.
        var folders = before.Select(folder => remote.TryGetValue(folder.FullName, out var found)
                ? folder with { Name = found.Name, ServerRole = found.Role, IsMissing = false }
                : complete ? folder with { IsMissing = true } : folder)
            .ToList();
        var known = before.Select(folder => folder.FullName).ToHashSet(StringComparer.Ordinal);
        folders.AddRange(remote.Values.Where(folder => !known.Contains(folder.FullName)).Select(folder => new MailFolder(
            Guid.NewGuid(), account.Id, folder.Name, folder.FullName, MailFolderRole.Unknown, folder.Role)));

        // Roles are worked out again each time, so a server that starts announcing them is picked up.
        // All in one go, and not over a role the user chose meanwhile: then the next sync does it.
        var resolved = FolderRoles.Resolve(folders);
        if (!await _folderRepository.SaveChangesAsync(before, resolved, account, cancellationToken))
        {
            Console.WriteLine("Folders changed during the sync; their roles are updated next time");
            return 0;
        }

        var previous = before.ToDictionary(folder => folder.Id);
        return resolved.Count(folder => !previous.TryGetValue(folder.Id, out var old) || old != folder);
    }

    private async Task SyncAllFolderMessagesAsync(
        MailAccount account,
        IMailServerConnection connection,
        SyncCounters counters,
        CancellationToken cancellationToken)
    {
        var localFolders = await _folderRepository.ListByAccountAsync(account.Id, cancellationToken);

        // Read after the folders: if the account still uses this mailbox, they are this mailbox's
        // (an account pointed elsewhere loses its folders, and they can't be added back from here)
        if ((await _accountRepository.GetByIdAsync(account.Id, cancellationToken))?.MailboxId != account.MailboxId)
            throw new MailboxChangedException();

        // A folder the server no longer has can't be synced; its mail stays as it was
        foreach (var localFolder in localFolders.Where(folder => !folder.IsMissing))
        {
            try
            {
                await SyncFolderMessagesAsync(account, localFolder, connection, counters, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                counters.FolderFailures.Add(FailureLabel(localFolder));
                Console.WriteLine($"✗ Failed to sync folder: {ex.GetType().Name}");
            }
        }
    }

    private static string FailureLabel(MailFolder folder) =>
        folder.EffectiveRole == MailFolderRole.Unknown ? "other folders" : folder.EffectiveRole.ToString();

    private async Task SyncFolderMessagesAsync(
        MailAccount account,
        MailFolder localFolder,
        IMailServerConnection connection,
        SyncCounters counters,
        CancellationToken cancellationToken)
    {
        var syncState = await _folderRepository.GetSyncStateAsync(localFolder.Id, cancellationToken);
        var remote = await connection.GetFolderStateAsync(localFolder.FullName, syncState, cancellationToken);
        if (remote == null)
            return;

        // A new UIDVALIDITY means every UID we stored for this folder now points at nothing
        // (or at a different message), so the local copy has to be rebuilt.
        if (syncState?.UidValidity != remote.UidValidity)
        {
            await _messageRepository.ReconcileGenerationAsync(localFolder.Id, remote.UidValidity, cancellationToken);
            if (syncState != null)
                counters.Changes++;
        }

        var remoteUids = remote.Uids.ToHashSet();
        var existingUids = (await _messageRepository.GetUidsByFolderAsync(localFolder.Id, cancellationToken)).ToHashSet();

        var deletedUids = existingUids.Where(uid => !remoteUids.Contains(uid)).ToList();
        if (deletedUids.Count > 0)
        {
            Console.WriteLine($"  Removing {deletedUids.Count} message(s) deleted on the server");
            await _messageRepository.DeleteByUidsAsync(localFolder.Id, deletedUids, cancellationToken);
            counters.Changes += deletedUids.Count;
        }

        if (remote.Flags.Count > 0)
        {
            counters.Changes += await _messageRepository.UpdateFlagsAsync(localFolder.Id, remote.Flags, cancellationToken);
        }

        var failuresBefore = counters.FolderFailures.Count;
        var downloaded = await DownloadNewMessagesAsync(account, localFolder, connection, remote.UidValidity, remoteUids, existingUids, counters, cancellationToken);
        counters.Changes += downloaded;
        counters.Changes += await FetchMissingListHeadersAsync(localFolder, connection, remote.UidValidity, cancellationToken);
        if (localFolder.Role == MailFolderRole.Inbox)
        {
            counters.NewInboxMessages += downloaded;
        }

        // Saved after the flags are applied, so a failed sync re-fetches the same changes next time
        await _folderRepository.SetSyncStateAsync(
            localFolder.Id,
            new MailFolderSyncState(remote.UidValidity, remote.HighestModSeq),
            cancellationToken, counters.FolderFailures.Count == failuresBefore ? DateTimeOffset.UtcNow : null);
    }

    /// <summary>
    /// Messages cached before mailing-list headers were stored get them once, without downloading them again.
    /// A message the server no longer returns is marked as having none, so it isn't asked for every sync.
    /// </summary>
    private async Task<int> FetchMissingListHeadersAsync(
        MailFolder localFolder,
        IMailServerConnection connection,
        uint validity,
        CancellationToken cancellationToken)
    {
        var missing = await _messageRepository.GetUidsWithoutListHeadersAsync(localFolder.Id, cancellationToken);
        if (missing.Count == 0)
            return 0;

        Console.WriteLine($"  Fetching mailing-list headers for {missing.Count} message(s)...");
        var updated = 0;
        foreach (var batch in missing.Chunk(ListHeaderBatchSize))
        {
            var fetched = (await connection.FetchListHeadersAsync(localFolder.FullName, validity, batch, cancellationToken))
                .ToDictionary(headers => headers.Uid);
            // An empty header set is a reply. An omitted UID stays unknown until a later sync.
            var headers = batch.Where(fetched.ContainsKey).Select(uid => fetched[uid]).ToList();
            await _messageRepository.SetListHeadersAsync(localFolder.Id, headers, cancellationToken);
            updated += headers.Count;
        }

        return updated;
    }

    private async Task<int> DownloadNewMessagesAsync(
        MailAccount account,
        MailFolder localFolder,
        IMailServerConnection connection,
        uint validity,
        IReadOnlySet<uint> remoteUids,
        IReadOnlySet<uint> existingUids,
        SyncCounters counters,
        CancellationToken cancellationToken)
    {
        // Newest first (UIDs increase over time), so the cap keeps recent mail
        var newUids = remoteUids
            .Where(uid => !existingUids.Contains(uid))
            .OrderByDescending(uid => uid)
            .ToList();

        if (newUids.Count == 0)
            return 0;

        var uidsToSync = counters.IncludeHistory ? newUids : newUids.Take(MaxMessagesPerFolder).ToList();
        counters.RemainingMessages += newUids.Count - uidsToSync.Count;
        if (newUids.Count > uidsToSync.Count)
        {
            Console.WriteLine($"  Limiting sync to {MaxMessagesPerFolder} messages (folder has {newUids.Count} new messages)");
        }

        Console.WriteLine($"  Downloading {uidsToSync.Count} message(s)...");

        var downloaded = 0;
        foreach (var batch in uidsToSync.Chunk(DownloadBatchSize))
        {
            await foreach (var remoteMessage in connection.FetchMessagesAsync(localFolder.FullName, validity, batch, cancellationToken))
            {
                var message = RemoteMessageMapping.ToLocal(remoteMessage, account.Id, localFolder.Id) with { UidValidity = validity };
                await _messageRepository.AddAsync(message, cancellationToken);
                if (_attachmentService != null)
                {
                    await _attachmentService.StoreAsync(message.Id, remoteMessage.Attachments, cancellationToken);
                }
                downloaded++;
            }
        }

        if (downloaded != uidsToSync.Count)
            counters.FolderFailures.Add(FailureLabel(localFolder));
        return downloaded;
    }
}
