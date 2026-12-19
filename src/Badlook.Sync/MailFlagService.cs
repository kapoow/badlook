using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// Local message flag changes (read/unread). Changes are saved locally and queued at once,
/// then pushed to the server; the queue entry is removed only after the server accepts it.
/// Anything left in the queue is retried by the next sync.
/// </summary>
public sealed class MailFlagService
{
    // A change the server keeps rejecting is dropped after this many tries; the next sync
    // then brings the server's state back, instead of retrying forever.
    private const int MaxAttempts = 20;

    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IPendingFlagChangeRepository _pendingChanges;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;

    public MailFlagService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailMessageRepository messageRepository,
        IPendingFlagChangeRepository pendingChanges,
        IMailServerConnector connector,
        ICredentialStore credentialStore)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _messageRepository = messageRepository;
        _pendingChanges = pendingChanges;
        _connector = connector;
        _credentialStore = credentialStore;
    }

    /// <summary>
    /// Saves the read state locally and queues it for the server. Fast; no network.
    /// </summary>
    public async Task SetReadStateAsync(Guid messageId, bool isRead, CancellationToken cancellationToken = default)
    {
        var message = await _messageRepository.GetByIdAsync(messageId, cancellationToken)
                      ?? throw new InvalidOperationException($"Message {messageId} not found.");

        await _messageRepository.SetReadStateAsync(messageId, isRead, cancellationToken);
        await _pendingChanges.QueueAsync(message, MessageFlagKind.Seen, isRead, cancellationToken);
    }

    /// <summary>
    /// Tries to push a queued change right away. Returns false if it stays queued
    /// (offline, server error); it is then retried by the next sync. Never throws.
    /// </summary>
    public async Task<bool> TryPushAsync(Guid messageId, MessageFlagKind flag, CancellationToken cancellationToken = default)
    {
        PendingFlagChange? change = null;

        try
        {
            change = await _pendingChanges.GetAsync(messageId, flag, cancellationToken);
            if (change == null)
                return true;

            var account = await _accountRepository.GetByIdAsync(change.AccountId, cancellationToken);
            var credentials = account == null ? null : await _credentialStore.GetAsync(account, cancellationToken);
            if (account == null || credentials == null)
            {
                Console.WriteLine($"Flag change for message {messageId} stays queued: no account or credentials");
                return false;
            }

            await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);
            return await PushAsync(change, connection, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Flag change for message {messageId} stays queued: {ex.GetType().Name}");
            if (change != null)
            {
                await TryRecordFailureAsync(change, ex.GetType().Name);
            }

            return false;
        }
    }

    /// <summary>
    /// Pushes every queued change for the account over an open connection.
    /// Returns how many changes are still queued afterwards.
    /// </summary>
    public async Task<int> PushPendingAsync(
        MailAccount account,
        IMailServerConnection connection,
        CancellationToken cancellationToken = default)
    {
        var changes = await _pendingChanges.ListByAccountAsync(account.Id, cancellationToken);
        if (changes.Count == 0)
            return 0;

        Console.WriteLine($"Pushing {changes.Count} queued flag change(s) for the account");

        var remaining = 0;
        foreach (var change in changes)
        {
            try
            {
                if (!await PushAsync(change, connection, cancellationToken))
                {
                    remaining++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"  Queued flag change for UID {change.ImapUid} failed: {ex.GetType().Name}");
                if (!await DropIfExhaustedAsync(change, ex.GetType().Name, cancellationToken))
                {
                    remaining++;
                }
            }
        }

        return remaining;
    }

    private async Task<bool> PushAsync(
        PendingFlagChange change,
        IMailServerConnection connection,
        CancellationToken cancellationToken)
    {
        var folder = await _folderRepository.GetByIdAsync(change.FolderId, cancellationToken);
        if (folder == null)
        {
            // The message's folder is gone locally; nothing left to push to
            await _pendingChanges.DeleteAsync(change, cancellationToken);
            return true;
        }

        switch (change.Flag)
        {
            case MessageFlagKind.Seen:
                await connection.SetReadStateAsync(folder.FullName, change.ImapUid, change.Value, cancellationToken);
                break;
            default:
                Console.WriteLine($"  Dropping queued change for unsupported flag {change.Flag}");
                await _pendingChanges.DeleteAsync(change, cancellationToken);
                return true;
        }

        await _pendingChanges.CompleteAsync(change, cancellationToken);
        return true;
    }

    private async Task<bool> DropIfExhaustedAsync(PendingFlagChange change, string error, CancellationToken cancellationToken)
    {
        if (change.Attempts + 1 >= MaxAttempts)
        {
            Console.WriteLine($"  Giving up on flag change for UID {change.ImapUid} after {MaxAttempts} attempts");
            await _pendingChanges.DeleteAsync(change, cancellationToken);

            // Sync skipped this message's server flags while the change was queued, and a
            // CONDSTORE changes-only sync would not send them again. Forget the modseq so the
            // next sync fetches the folder's full flag list and restores the server's state.
            var syncState = await _folderRepository.GetSyncStateAsync(change.FolderId, cancellationToken);
            if (syncState != null)
            {
                await _folderRepository.SetSyncStateAsync(change.FolderId, syncState with { HighestModSeq = null }, cancellationToken);
            }

            return true;
        }

        await _pendingChanges.RecordFailureAsync(change, error, cancellationToken);
        return false;
    }

    private async Task TryRecordFailureAsync(PendingFlagChange change, string error)
    {
        try
        {
            await _pendingChanges.RecordFailureAsync(change, error);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not record flag change failure: {ex.GetType().Name}");
        }
    }
}
