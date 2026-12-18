namespace Badlook.Core.Mail;

/// <summary>
/// An attachment of a stored message. The content is loaded separately, when opened or saved.
/// </summary>
/// <param name="Position">Order within the message, starting at 0.</param>
public sealed record MailAttachment(
    Guid Id,
    Guid MessageId,
    int Position,
    string FileName,
    string ContentType,
    long Size);

/// <summary>
/// An attachment with its content: downloaded with a message, or added to a draft.
/// </summary>
/// <param name="ContentType">MIME type, or empty to pick one from the file name when sending.</param>
public sealed record AttachmentData(
    Guid Id,
    string FileName,
    string ContentType,
    byte[] Content)
{
    public long Size => Content.LongLength;
}
