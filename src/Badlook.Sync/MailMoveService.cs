using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// Archive, delete and move. Each is applied locally at once (the message leaves the list) and queued;
/// the server move follows right away when possible and otherwise with the next sync. Until then the
/// message stays stored in its old folder, so sync doesn't bring it back.
/// </summary>
public sealed class MailMoveService
{
    // A move the server keeps rejecting is dropped after this many tries; the message then shows up again
    private const int MaxAttempts = 20;
    private const string ArchiveFolderName = "Archive";

    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IPendingMessageMoveRepository _pendingMoves;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;

    public MailMoveService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailMessageRepository messageRepository,
        IPendingMessageMoveRepository pendingMoves,
        IMailServerConnector connector,
        ICredentialStore credentialStore)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _messageRepository = messageRepository;
        _pendingMoves = pendingMoves;
        _connector = connector;
        _credentialStore = credentialStore;
    }

    /// <summary>
    /// Moves the message to the account's Archive folder, which is created on the server if there is none.
    /// </summary>
    public async Task ArchiveAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var message = await GetMessageAsync(messageId, cancellationToken);
        var archive = await _folderRepository.GetByRoleAsync(message.AccountId, MailFolderRole.Archive, cancellationToken);
        if (archive?.Id == message.FolderId)
            return;

        await _pendingMoves.QueueAsync(
            messageId,
            archive == null ? MessageMoveKind.ToRole : MessageMoveKind.ToFolder,
            archive?.Id,
            MailFolderRole.Archive,
            cancellationToken);
    }

    /// <summary>
    /// Moves the message to Trash, or deletes it for good when it already is in Trash.
    /// Throws <see cref="InvalidOperationException"/> if the account has no Trash folder.
    /// </summary>
    /// <returns>True if the message was deleted for good.</returns>
    public async Task<bool> DeleteAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var message = await GetMessageAsync(messageId, cancellationToken);
        var trash = await _folderRepository.GetByRoleAsync(message.AccountId, MailFolderRole.Trash, cancellationToken)
                    ?? throw new InvalidOperationException("This account has no Trash folder. Choose one in the account's folder settings.");

        if (trash.Id == message.FolderId)
        {
            await _pendingMoves.QueueAsync(messageId, MessageMoveKind.DeletePermanently, null, MailFolderRole.Unknown, cancellationToken);
            return true;
        }

        await _pendingMoves.QueueAsync(messageId, MessageMoveKind.ToFolder, trash.Id, MailFolderRole.Trash, cancellationToken);
        return false;
    }

    /// <summary>
    /// Moves the message to another folder of its account.
    /// </summary>
    public async Task MoveAsync(Guid messageId, Guid targetFolderId, CancellationToken cancellationToken = default)
    {
        var message = await GetMessageAsync(messageId, cancellationToken);
        var target = await _folderRepository.GetByIdAsync(targetFolderId, cancellationToken);
        if (target == null || target.AccountId != message.AccountId)
            throw new InvalidOperationException("Messages can only be moved to a folder of the same account.");

        if (target.Id == message.FolderId)
            return;

        await _pendingMoves.QueueAsync(messageId, MessageMoveKind.ToFolder, target.Id, target.Role, cancellationToken);
    }

    /// <summary>
    /// Brings a queued move to the server now. Returns false if it stays queued (offline). Never throws.
    /// </summary>
    public async Task<bool> TryPushAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        PendingMessageMove? move = null;
        try
        {
            move = await _pendingMoves.GetAsync(messageId, cancellationToken);
            if (move == null)
                return true;

            var account = await _accountRepository.GetByIdAsync(move.AccountId, cancellationToken);
            var credentials = account == null ? null : await _credentialStore.GetAsync(account, cancellationToken);
            if (account == null || credentials == null)
            {
                Console.WriteLine($"Move of message {messageId} stays queued: no account or password");
                return false;
            }

            await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);
            await PushAsync(account, move, connection, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Move of message {messageId} stays queued: {ex.GetType().Name}");
            if (move != null)
            {
                await TryRecordFailureAsync(move, ex.GetType().Name);
            }

            return false;
        }
    }

    /// <summary>
    /// Pushes the account's queued moves over an open connection (during sync, before folders are pulled).
    /// Returns how many are still queued.
    /// </summary>
    public async Task<int> PushPendingAsync(MailAccount account, IMailServerConnection connection, CancellationToken cancellationToken = default)
    {
        var moves = await _pendingMoves.ListByAccountAsync(account.Id, cancellationToken);
        var remaining = 0;

        foreach (var move in moves)
        {
            try
            {
                await PushAsync(account, move, connection, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"  Queued move of UID {move.ImapUid} failed: {ex.GetType().Name}");
                if (await TryRecordFailureAsync(move, ex.GetType().Name))
                {
                    remaining++;
                }
            }
        }

        return remaining;
    }

    private async Task PushAsync(MailAccount account, PendingMessageMove move, IMailServerConnection connection, CancellationToken cancellationToken)
    {
        var source = await _folderRepository.GetByIdAsync(move.FolderId, cancellationToken);
        if (source == null)
        {
            await _pendingMoves.DeleteAsync(move.MessageId, cancellationToken);
            return;
        }

        if (move.Kind == MessageMoveKind.DeletePermanently)
        {
            await connection.DeleteMessageAsync(source.FullName, move.ImapUid, cancellationToken);
            await _messageRepository.DeleteAsync(move.MessageId, cancellationToken);
            return;
        }

        var target = move.TargetFolderId is { } targetId
            ? await _folderRepository.GetByIdAsync(targetId, cancellationToken)
            : await GetOrCreateRoleFolderAsync(account, move.TargetRole, connection, cancellationToken);
        if (target == null)
            throw new InvalidOperationException("The folder to move to is gone.");

        var result = await connection.MoveAsync(source.FullName, move.ImapUid, target.FullName, cancellationToken);
        if (result.Found && result.NewUid is { } newUid)
        {
            // Keeps the stored content and attachments; no need to download it again
            await _pendingMoves.DeleteAsync(move.MessageId, cancellationToken);
            await _messageRepository.MoveAsync(move.MessageId, target.Id, newUid, cancellationToken);
        }
        else
        {
            // Moved elsewhere already, or the new UID is unknown: the next sync of the target picks it up
            await _messageRepository.DeleteAsync(move.MessageId, cancellationToken);
        }
    }

    private async Task<MailFolder?> GetOrCreateRoleFolderAsync(
        MailAccount account,
        MailFolderRole role,
        IMailServerConnection connection,
        CancellationToken cancellationToken)
    {
        if (await _folderRepository.GetByRoleAsync(account.Id, role, cancellationToken) is { } existing)
            return existing;

        if (role != MailFolderRole.Archive)
            return null;

        var created = await connection.CreateFolderAsync(ArchiveFolderName, role, cancellationToken);
        Console.WriteLine("Created folder for the account");

        // Stored like a synced folder; it is an Archive by what the server says or by its name
        var folders = (await _folderRepository.ListByAccountAsync(account.Id, cancellationToken)).ToList();
        var folder = folders.FirstOrDefault(other => other.FullName == created.FullName)
                     ?? new MailFolder(Guid.NewGuid(), account.Id, created.Name, created.FullName, MailFolderRole.Unknown, created.Role);
        folders.RemoveAll(other => other.Id == folder.Id);
        folders.Add(folder with { ServerRole = created.Role });

        foreach (var resolved in FolderRoles.Resolve(folders))
        {
            await _folderRepository.UpsertAsync(resolved, cancellationToken);
        }

        return await _folderRepository.GetByRoleAsync(account.Id, role, cancellationToken)
               ?? await _folderRepository.GetByFullNameAsync(account.Id, created.FullName, cancellationToken);
    }

    /// <summary>
    /// Returns true while the move stays queued; false once it was dropped after too many failures.
    /// </summary>
    private async Task<bool> TryRecordFailureAsync(PendingMessageMove move, string error)
    {
        try
        {
            if (move.Attempts + 1 >= MaxAttempts)
            {
                Console.WriteLine($"Giving up on moving message {move.MessageId}: request failed");
                await _pendingMoves.DeleteAsync(move.MessageId);
                return false;
            }

            await _pendingMoves.RecordFailureAsync(move.MessageId, error);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to record move failure: {ex.GetType().Name}");
            return true;
        }
    }

    private async Task<MailMessage> GetMessageAsync(Guid messageId, CancellationToken cancellationToken)
    {
        return await _messageRepository.GetByIdAsync(messageId, cancellationToken)
               ?? throw new InvalidOperationException("The message is no longer stored.");
    }
}
