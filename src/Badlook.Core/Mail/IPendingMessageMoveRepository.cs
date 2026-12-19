namespace Badlook.Core.Mail;

public interface IPendingMessageMoveRepository
{
    /// <summary>
    /// Queues one move only if the message is still at the expected location.
    /// </summary>
    Task QueueAsync(MessageLocation source, MessageMoveKind kind, Guid? targetFolderId, MailFolderRole targetRole, CancellationToken cancellationToken = default);

    Task<PendingMessageMove?> GetAsync(Guid messageId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PendingMessageMove>> ListByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task RecordFailureAsync(Guid messageId, string error, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid messageId, CancellationToken cancellationToken = default);
}
