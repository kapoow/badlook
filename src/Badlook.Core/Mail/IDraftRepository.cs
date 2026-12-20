namespace Badlook.Core.Mail;

public interface IDraftRepository
{
    Task<Draft?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<Draft?> GetBySourceAsync(Guid folderId, uint uid, uint validity, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Draft>> ListOpenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Closed drafts of the account that are still kept locally (not yet on the server).
    /// </summary>
    Task<IReadOnlyList<Draft>> ListClosedByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drafts of the account with work for the server: an upload or a removal.
    /// </summary>
    Task<IReadOnlyList<Draft>> ListPendingByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AttachmentData>> ListAttachmentsAsync(Guid draftId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the content as a new revision, creating an open draft if it doesn't exist yet.
    /// The draft's attachments become exactly those in the content.
    /// </summary>
    Task SaveContentAsync(DraftContent content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a complete draft, e.g. one continued from a server copy.
    /// </summary>
    Task AddAsync(Draft draft, IReadOnlyList<AttachmentData>? attachments = null, CancellationToken cancellationToken = default);

    Task SetOpenAsync(Guid id, bool isOpen, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the server has <paramref name="revision"/> in <paramref name="folderId"/>.
    /// A draft it replaced is gone from the server by then.
    /// </summary>
    Task MarkUploadedAsync(Guid id, int revision, Guid folderId, uint uid, uint validity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the draft is being sent under <paramref name="messageId"/>, or (null) that it wasn't sent.
    /// </summary>
    Task SetSendAttemptAsync(Guid id, string? messageId, CancellationToken cancellationToken = default);

    Task MarkDeletedAsync(Guid id, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
