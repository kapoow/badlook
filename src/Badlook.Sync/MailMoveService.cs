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
    private const string ArchiveFolderName = "Archive";

    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IPendingMessageMoveRepository _pendingMoves;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;

    // One move at a time (direct ones from the app and the sync's), each re-reading its queue entry first,
    // so two pushes of one move can't both act on it
    private readonly SemaphoreSlim _pushLock = new(1, 1);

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

    public Task<IReadOnlyList<PendingMessageMove>> ListPendingAsync(Guid accountId) =>
        _pendingMoves.ListByAccountAsync(accountId);

    /// <summary>Cancel a queued move or choose a new destination before the next push.</summary>
    public async Task<bool> ReviseAsync(PendingMessageMove expected, MailFolder? target, CancellationToken cancellationToken = default)
    {
        await _pushLock.WaitAsync(cancellationToken);
        try
        {
            return await _pendingMoves.ReviseAsync(expected, target, cancellationToken);
        }
        finally
        {
            _pushLock.Release();
        }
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
            MessageLocation.From(message),
            archive == null ? MessageMoveKind.ToRole : MessageMoveKind.ToFolder,
            archive?.Id,
            MailFolderRole.Archive,
            cancellationToken);
    }

    public async Task MoveToTrashAsync(MessageLocation source, CancellationToken cancellationToken = default)
    {
        var trash = await _folderRepository.GetByRoleAsync(source.AccountId, MailFolderRole.Trash, cancellationToken)
                    ?? throw new InvalidOperationException("This account has no Trash folder. Choose one in the account's folder settings.");
        await _pendingMoves.QueueAsync(source, MessageMoveKind.ToFolder, trash.Id, MailFolderRole.Trash, cancellationToken);
    }

    public Task DeletePermanentlyAsync(MessageLocation confirmed, CancellationToken cancellationToken = default) =>
        _pendingMoves.QueueAsync(confirmed, MessageMoveKind.DeletePermanently, null, MailFolderRole.Unknown, cancellationToken);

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

        await _pendingMoves.QueueAsync(MessageLocation.From(message), MessageMoveKind.ToFolder, target.Id, target.Role, cancellationToken);
    }

    /// <summary>
    /// Brings a queued move to the server now. Returns false if it stays queued (offline). Never throws.
    /// </summary>
    public Task<bool> TryPushAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        TryPushAsync(messageId, null, cancellationToken);

    public Task<bool> RetryAsync(PendingMessageMove expected, CancellationToken cancellationToken = default) =>
        TryPushAsync(expected.MessageId, expected, cancellationToken);

    private async Task<bool> TryPushAsync(Guid messageId, PendingMessageMove? expected, CancellationToken cancellationToken)
    {
        PendingMessageMove? move = null;
        try
        {
            move = await _pendingMoves.GetAsync(messageId, cancellationToken);
            if (move == null)
                return true;
            if (expected != null && move != expected)
                return false;

            var account = await _accountRepository.GetByIdAsync(move.AccountId, cancellationToken);
            var credentials = account == null ? null : await _credentialStore.GetAsync(account, cancellationToken);
            if (account == null || credentials == null)
            {
                Console.WriteLine($"Move of message {messageId} stays queued: no account or password");
                await TryRecordFailureAsync(move, "MissingLogin");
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
                await TryRecordFailureAsync(move, ex is MailServerException server ? server.Kind.ToString() : ex.GetType().Name);
            }

            return false;
        }
    }

    /// <summary>
    /// Pushes the account's queued moves over an open connection (during sync, before folders are pulled).
    /// Returns how many are still queued.
    /// </summary>
    public async Task<PendingPushResult> PushPendingAsync(MailAccount account, IMailServerConnection connection, CancellationToken cancellationToken = default, bool retryPaused = false)
    {
        var moves = await _pendingMoves.ListByAccountAsync(account.Id, cancellationToken);
        var remaining = 0;
        var paused = 0;

        foreach (var move in moves)
        {
            if (move.Attempts >= PendingPushResult.AttemptLimit && !retryPaused)
            {
                paused++;
                continue;
            }
            try
            {
                await PushAsync(account, move, connection, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"  Queued move of UID {move.ImapUid} failed: {ex.GetType().Name}");
                await TryRecordFailureAsync(move, ex is MailServerException server ? server.Kind.ToString() : ex.GetType().Name);
                remaining++;
            }
        }

        return new PendingPushResult(remaining, paused);
    }

    private async Task PushAsync(MailAccount account, PendingMessageMove queued, IMailServerConnection connection, CancellationToken cancellationToken)
    {
        await _pushLock.WaitAsync(cancellationToken);
        try
        {
            // Done by another push while this one waited
            if (await _pendingMoves.GetAsync(queued.MessageId, cancellationToken) == queued)
                await PushCurrentAsync(account, queued, connection, cancellationToken);
        }
        finally
        {
            _pushLock.Release();
        }
    }

    private async Task PushCurrentAsync(MailAccount account, PendingMessageMove move, IMailServerConnection connection, CancellationToken cancellationToken)
    {
        var source = await _folderRepository.GetByIdAsync(move.FolderId, cancellationToken);
        var chosenTarget = move.TargetFolderId is { } chosenId
            ? await _folderRepository.GetByIdAsync(chosenId, cancellationToken)
            : null;
        if (source == null || source.IsMissing || chosenTarget is { IsMissing: true })
        {
            // Nothing can happen on the server; the message shows again where it was, to move it elsewhere
            if (source != null)
                Console.WriteLine("Queued move cancelled: its folder is no longer on the server");
            await _pendingMoves.DeleteAsync(move.MessageId, cancellationToken);
            return;
        }

        if (move.Kind == MessageMoveKind.DeletePermanently)
        {
            if (source.AccountId != account.Id || source.EffectiveRole != MailFolderRole.Trash)
                throw new InvalidOperationException("Trash changed. Permanent deletion stopped.");
            await connection.DeleteMessageAsync(source.FullName, move.UidValidity, move.ImapUid, cancellationToken);
            await _messageRepository.DeleteAsync(move.MessageId, cancellationToken);
            return;
        }

        var target = move.TargetFolderId != null
            ? chosenTarget
            : await GetOrCreateRoleFolderAsync(account, move.TargetRole, connection, cancellationToken);
        if (target == null || target.AccountId != account.Id)
            throw new InvalidOperationException("The folder to move to is gone.");

        var result = await connection.MoveAsync(source.FullName, move.UidValidity, move.ImapUid, target.FullName, cancellationToken);
        await _messageRepository.CompleteMoveAsync(move.MessageId, target.Id,
            result.Found ? result.NewUid : null, result.TargetUidValidity, cancellationToken);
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

        // Stored like a synced folder; it is an Archive by what the server says or by its name.
        // Saved in one go; if a sync or a role choice got in between, worked out again from what is stored now.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = await _folderRepository.ListByAccountAsync(account.Id, cancellationToken);
            var folders = before.ToList();
            var folder = folders.FirstOrDefault(other => other.FullName == created.FullName)
                         ?? new MailFolder(Guid.NewGuid(), account.Id, created.Name, created.FullName, MailFolderRole.Unknown, created.Role);
            folders.RemoveAll(other => other.Id == folder.Id);
            folders.Add(folder with { ServerRole = created.Role, IsMissing = false });

            if (await _folderRepository.SaveChangesAsync(before, FolderRoles.Resolve(folders), account, cancellationToken))
                break;
        }

        return await _folderRepository.GetByRoleAsync(account.Id, role, cancellationToken)
               ?? await _folderRepository.GetByFullNameAsync(account.Id, created.FullName, cancellationToken);
    }

    private async Task TryRecordFailureAsync(PendingMessageMove move, string error)
    {
        try
        {
            await _pendingMoves.RecordFailureAsync(move, error);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to record move failure: {ex.GetType().Name}");
        }
    }

    private async Task<MailMessage> GetMessageAsync(Guid messageId, CancellationToken cancellationToken)
    {
        return await _messageRepository.GetByIdAsync(messageId, cancellationToken)
               ?? throw new InvalidOperationException("The message is no longer stored.");
    }
}
