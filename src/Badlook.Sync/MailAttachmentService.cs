using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// Attachments of stored messages. Sync stores them with each downloaded message; for messages
/// synced before attachments were kept, they are fetched from the server the first time they're needed.
/// </summary>
public sealed class MailAttachmentService
{
    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailMessageRepository _messageRepository;
    private readonly IMailAttachmentRepository _attachmentRepository;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;

    public MailAttachmentService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailMessageRepository messageRepository,
        IMailAttachmentRepository attachmentRepository,
        IMailServerConnector connector,
        ICredentialStore credentialStore)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _messageRepository = messageRepository;
        _attachmentRepository = attachmentRepository;
        _connector = connector;
        _credentialStore = credentialStore;
    }

    /// <summary>
    /// The message's attachments, fetching them from the server if they aren't stored yet.
    /// Throws if they have to be fetched and that fails (offline).
    /// </summary>
    public async Task<IReadOnlyList<MailAttachment>> GetAttachmentsAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var stored = await _attachmentRepository.ListByMessageAsync(messageId, cancellationToken);
        if (stored.Count > 0)
            return stored;

        var message = await _messageRepository.GetByIdAsync(messageId, cancellationToken);
        if (message is not { HasAttachments: true })
            return [];

        await FetchFromServerAsync(message, cancellationToken);
        return await _attachmentRepository.ListByMessageAsync(messageId, cancellationToken);
    }

    /// <summary>
    /// The attachments stored for the message on this computer, without asking the server.
    /// </summary>
    public Task<IReadOnlyList<MailAttachment>> ListStoredAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        _attachmentRepository.ListByMessageAsync(messageId, cancellationToken);

    /// <summary>
    /// The message's attachments with their content, e.g. to forward them.
    /// </summary>
    public async Task<IReadOnlyList<AttachmentData>> GetAttachmentDataAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var attachments = await GetAttachmentsAsync(messageId, cancellationToken);
        var result = new List<AttachmentData>();
        foreach (var attachment in attachments)
        {
            var content = await _attachmentRepository.GetContentAsync(attachment.Id, cancellationToken);
            if (content != null)
            {
                result.Add(new AttachmentData(Guid.NewGuid(), attachment.FileName, attachment.ContentType, content));
            }
        }

        return result;
    }

    public async Task<byte[]> GetContentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        return await _attachmentRepository.GetContentAsync(attachmentId, cancellationToken)
               ?? throw new InvalidOperationException("The attachment is no longer stored.");
    }

    /// <summary>
    /// Stores attachments that came with a downloaded message.
    /// </summary>
    public Task StoreAsync(Guid messageId, IReadOnlyList<AttachmentData>? attachments, CancellationToken cancellationToken = default)
    {
        return attachments is { Count: > 0 }
            ? _attachmentRepository.ReplaceForMessageAsync(messageId, attachments, cancellationToken)
            : Task.CompletedTask;
    }

    public async Task<MailMessage?> DownloadDeferredAsync(Guid id, CancellationToken token = default)
    {
        var message = await _messageRepository.GetByIdAsync(id, token);
        if (message is not { Download: MessageDownload.Deferred })
            return null;

        var folder = await _folderRepository.GetByIdAsync(message.FolderId, token);
        var state = await _folderRepository.GetSyncStateAsync(message.FolderId, token);
        var account = await _accountRepository.GetByIdAsync(message.AccountId, token);
        if (folder == null || state == null || state.UidValidity != message.UidValidity || account == null)
            return null;

        var credentials = await _credentialStore.GetAsync(account, token);
        if (credentials == null)
            return null;

        await using var connection = await _connector.ConnectAsync(account, credentials, token);
        var remote = await connection.FetchMessagesAsync(folder.FullName, message.UidValidity, [message.ImapUid], token, manual: true)
            .SingleOrDefaultAsync(token);
        if (remote is not { Download: MessageDownload.Complete } || remote.Uid != message.ImapUid)
            return null;

        var local = RemoteMessageMapping.ToLocal(remote, message.AccountId, message.FolderId) with { Id = id, UidValidity = message.UidValidity };
        if (!await _messageRepository.CompleteDownloadAsync(local, remote.Attachments ?? [], token))
            return null;
        return await _messageRepository.GetByIdAsync(id, token);
    }

    private async Task FetchFromServerAsync(MailMessage message, CancellationToken cancellationToken)
    {
        var folder = await _folderRepository.GetByIdAsync(message.FolderId, cancellationToken);
        var account = await _accountRepository.GetByIdAsync(message.AccountId, cancellationToken);
        if (folder == null || account == null)
            return;

        var credentials = await _credentialStore.GetAsync(account, cancellationToken)
                          ?? throw new InvalidOperationException($"No credentials configured for {account.EmailAddress.Address}.");

        await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);
        var fetched = await connection.FetchMessagesAsync(folder.FullName, message.UidValidity, [message.ImapUid], cancellationToken).ToListAsync(cancellationToken);
        if (fetched.Count == 0)
            throw new InvalidOperationException("The message is no longer on the server.");

        await StoreAsync(message.Id, fetched[0].Attachments, cancellationToken);
    }
}
