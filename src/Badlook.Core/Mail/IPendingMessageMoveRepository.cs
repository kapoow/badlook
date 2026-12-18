namespace Badlook.Core.Mail;

public interface IPendingMessageMoveRepository
{
    /// <summary>
    /// Queues the move, replacing any queued move of the same message.
    /// </summary>
    Task QueueAsync(Guid messageId, MessageMoveKind kind, Guid? targetFolderId, MailFolderRole targetRole, CancellationToken cancellationToken = default);

    Task<PendingMessageMove?> GetAsync(Guid messageId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PendingMessageMove>> ListByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task RecordFailureAsync(Guid messageId, string error, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid messageId, CancellationToken cancellationToken = default);
}
