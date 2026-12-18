namespace Badlook.Core.Mail;

public interface IMailAttachmentRepository
{
    Task<IReadOnlyList<MailAttachment>> ListByMessageAsync(Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The attachment's content, or null if the attachment is unknown.
    /// </summary>
    Task<byte[]?> GetContentAsync(Guid attachmentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the message's attachments, replacing any stored before.
    /// </summary>
    Task ReplaceForMessageAsync(Guid messageId, IReadOnlyList<AttachmentData> attachments, CancellationToken cancellationToken = default);
}
