namespace Badlook.Core.Mail;

public interface IPendingFlagChangeRepository
{
    /// <summary>
    /// Queues the change, replacing any queued change for the same message and flag.
    /// </summary>
    Task QueueAsync(MailMessage message, MessageFlagKind flag, bool value, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the flag on the stored message and queues it for the server, both or neither.
    /// Throws <see cref="InvalidOperationException"/> if the message is gone.
    /// </summary>
    Task SetAndQueueAsync(Guid messageId, MessageFlagKind flag, bool value, CancellationToken cancellationToken = default);

    Task<PendingFlagChange?> GetAsync(Guid messageId, MessageFlagKind flag, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PendingFlagChange>> ListByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the change once the server has it. Does nothing if the queued value has
    /// changed in the meantime (the user toggled again), so that newer change is kept.
    /// </summary>
    Task CompleteAsync(PendingFlagChange change, CancellationToken cancellationToken = default);

    Task RecordFailureAsync(PendingFlagChange change, string error, CancellationToken cancellationToken = default);

    Task DeleteAsync(PendingFlagChange change, CancellationToken cancellationToken = default);
}
