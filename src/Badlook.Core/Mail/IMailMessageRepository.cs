namespace Badlook.Core.Mail;

public interface IMailMessageRepository
{
    Task<bool> CompleteDownloadAsync(MailMessage message, IReadOnlyList<AttachmentData> attachments,
        CancellationToken cancellationToken = default);

    Task<MailMessage?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The newest copy of Badlook draft <paramref name="draftId"/> stored for <paramref name="folderId"/>, or null.
    /// </summary>
    Task<MailMessage?> GetDraftCopyAsync(Guid folderId, Guid draftId, CancellationToken cancellationToken = default);

    Task<MailMessage?> GetByImapUidAsync(
        Guid accountId,
        Guid folderId,
        uint imapUid,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailMessage>> ListByFolderAsync(
        Guid accountId,
        Guid folderId,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailMessage>> ListUnifiedInboxAsync(
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailMessage>> SearchAsync(MailSearch query, int limit, SearchCursor? before = null,
        CancellationToken cancellationToken = default);

    Task AddAsync(MailMessage message, CancellationToken cancellationToken = default);

    Task UpsertAsync(MailMessage message, CancellationToken cancellationToken = default);

    Task UpsertRangeAsync(IEnumerable<MailMessage> messages, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<uint>> GetUidsByFolderAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task<int> GetUnreadCountByFolderAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task SetReadStateAsync(Guid id, bool isRead, CancellationToken cancellationToken = default);

    Task SetFlaggedStateAsync(Guid id, bool isFlagged, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies server flag states to messages in the folder and returns how many messages changed.
    /// UIDs not stored locally are ignored, and so are messages with a pending local flag change,
    /// which the server hasn't received yet.
    /// </summary>
    Task<int> UpdateFlagsAsync(
        Guid folderId,
        IReadOnlyCollection<MessageFlagState> flags,
        CancellationToken cancellationToken = default);

    Task DeleteByUidsAsync(
        Guid folderId,
        IReadOnlyCollection<uint> uids,
        CancellationToken cancellationToken = default);

    Task ReconcileGenerationAsync(Guid folderId, uint validity, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SyncConflict>> ListConflictsAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task DismissConflictAsync(long id, CancellationToken cancellationToken = default);

    Task DeleteByFolderAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the server moved the message: it keeps its id, content and attachments under its
    /// new folder and UID. If the UID is unknown or already cached, preserve outstanding flags as
    /// conflicts before removing the source. Complete the queued move in the same transaction.
    /// </summary>
    Task CompleteMoveAsync(Guid id, Guid folderId, uint? imapUid, uint uidValidity, CancellationToken cancellationToken = default);

    /// <summary>UIDs of the folder's messages whose mailing-list headers were never fetched.</summary>
    Task<IReadOnlyList<uint>> GetUidsWithoutListHeadersAsync(Guid folderId, CancellationToken cancellationToken = default);

    /// <summary>Stores mailing-list headers fetched for messages already in the folder.</summary>
    Task SetListHeadersAsync(
        Guid folderId,
        IReadOnlyCollection<MailingListHeaders> headers,
        CancellationToken cancellationToken = default);
}
