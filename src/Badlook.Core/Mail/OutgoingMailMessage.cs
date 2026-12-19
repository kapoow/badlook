namespace Badlook.Core.Mail;

/// <summary>
/// A message to send, with optional attachments: plain text, or HTML with <see cref="BodyText"/> as its
/// plain-text version. Message ids in <see cref="InReplyTo"/> and
/// <see cref="References"/> are without angle brackets, like <see cref="MessageId"/>: a new one is made when it is null.
/// </summary>
public sealed record OutgoingMailMessage(
    EmailAddress From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    IReadOnlyList<EmailAddress> Bcc,
    string Subject,
    string BodyText,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    IReadOnlyList<AttachmentData>? Attachments = null,
    string? BodyHtml = null,
    string? MessageId = null
);
